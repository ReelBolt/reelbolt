namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

/// <summary>
/// The run host. It buffers the step's actions and commits them once, as one batch, at the step's end (<see cref="FlushAsync"/>),
/// so a step costs one revision however many tools it calls. It remembers the revision the agent last saw; on a stale head it
/// retries only when the batches that landed since touched other lanes than the step's own. A first dispatch of a step is a
/// Replace (it supersedes the same step's earlier live batch of the slot); a team turn is an Amend.
/// </summary>
public sealed class RunTimelineHost(
    IRunTimelineStore store,
    IRunTimelineWriter writer,
    Guid executionId,
    Guid stepResultId,
    Guid workflowStepId,
    string agentName,
    IReadOnlySet<TimelineLane>? writableLanes,
    Guid? containerStepResultId = null,
    int? turnIndex = null,
    int? loopSlot = null,
    Guid? stationStep = null,
    int? stationUseIndex = null,
    IReadOnlySet<TimelineLane>? readableLanes = null,
    IReadOnlySet<string>? offeredIds = null,
    ITimelineTextModerator? moderator = null,
    IRunTimelinePreview? preview = null) : ITimelineHost
{
    private readonly TimelineActionBudget _budget = new();
    private readonly object _gate = new();
    private readonly List<TimelineAction> _pending = [];
    private int _heldForPending;
    private bool _flushed;
    private long? _lastSeen;

    public Guid StepId => workflowStepId;

    public string AgentName => agentName;

    public IReadOnlySet<TimelineLane>? WritableLanes => writableLanes;

    public IReadOnlySet<TimelineLane>? ReadableLanes => readableLanes;

    public IReadOnlySet<string>? OfferedIds => offeredIds;

    public ITimelineTextModerator? Moderator => moderator;

    // Always Replace: the slot (workflow step, loop slot, station, turn) already tells a re-dispatch of the same turn, which must
    // supersede its earlier batch, from another turn of the same member, which stays.
    private static TimelineBatchMode Mode => TimelineBatchMode.Replace;

    public bool TryReserveAction(int count = 1)
    {
        if (!_budget.TryTake(count))
            return false;
        Interlocked.Add(ref _heldForPending, count);
        return true;
    }

    public void RefundAction(int count = 1)
    {
        _budget.Refund(count);
        Interlocked.Add(ref _heldForPending, -Math.Max(count, 0));
    }

    public void ResetPending()
    {
        lock (_gate)
            _pending.Clear();
        _budget.Refund(Interlocked.Exchange(ref _heldForPending, 0));
    }

    public async Task<long> HeadRevisionAsync(CancellationToken ct)
    {
        long head = (await store.GetHeadAsync(executionId, ct))?.Revision ?? 0;
        lock (_gate)
            _lastSeen ??= head;
        return head;
    }

    public async Task<TimelineCommitResult> CommitAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct)
    {
        List<TimelineAction> candidate;
        long seen;
        lock (_gate)
        {
            seen = _lastSeen ?? baseRevision;
            if (actions.Count == 0)
                return TimelineCommitResult.Refused(TimelineRefusalReason.EmptyBatch, seen);
            if (_pending.Count + actions.Count > TimelineCommitRequest.MaxActionsPerBatch)
                return TimelineCommitResult.Refused(TimelineRefusalReason.TooManyActions, seen);
            if (writableLanes is null || actions.Any(a => !writableLanes.Contains(a.Lane)))
                return TimelineCommitResult.Refused(TimelineRefusalReason.LaneNotWritable, seen);
            candidate = [.. _pending, .. actions];
        }

        IReadOnlyList<TimelineActionDrop> dropped = [];
        if (preview is not null)
        {
            // Fold and validate the buffer plus this action against the head now, so a refusal comes back on this call.
            TimelineCommitResult probe = await preview.PreviewAsync(Request(candidate, seen), ct);
            if (!probe.Ok)
                return probe;
            dropped = probe.Dropped;
        }

        lock (_gate)
        {
            if (_pending.Count + actions.Count > TimelineCommitRequest.MaxActionsPerBatch)
                return TimelineCommitResult.Refused(TimelineRefusalReason.TooManyActions, seen);
            _pending.AddRange(actions);
            IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(_pending);
            return new TimelineCommitResult(true, [.. keys.Skip(_pending.Count - actions.Count)], dropped, seen);
        }
    }

    public async Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(CancellationToken ct)
    {
        List<TimelineBatch> batches = [.. await store.ListBatchesAsync(executionId, includeSuperseded: false, ct)];
        lock (_gate)
        {
            // What the step reads it has seen: a batch in a lane it can read moves its last-seen revision up, so its
            // end-of-step commit is not refused for a change it already took into account.
            long? read = batches.Where(b => readableLanes is null || b.Lanes.Overlaps(readableLanes)).Select(b => (long?)b.ResultRevision).Max();
            if (read is { } r && r > (_lastSeen ?? 0))
                _lastSeen = r;
            if (_pending.Count > 0)
            {
                long seen = _lastSeen ?? 0;
                batches.Add(new TimelineBatch(
                    Guid.Empty, executionId, stepResultId, containerStepResultId, turnIndex, loopSlot, stationStep, stationUseIndex,
                    Mode, seen, seen + 1, TimelineCompilerRevision.Current, long.MaxValue, [.. _pending], workflowStepId));
            }
        }

        return batches;
    }

    public async Task<TimelineCommitResult?> FlushAsync(CancellationToken ct)
    {
        List<TimelineAction> actions;
        long seen;
        lock (_gate)
        {
            // One flush per host per dispatch: a second one is a no-op and can never supersede the first batch.
            if (_flushed || _pending.Count == 0)
            {
                _pending.Clear();
                return null;
            }

            _flushed = true;
            actions = [.. _pending];
            seen = _lastSeen ?? 0;
        }

        TimelineCommitResult result;
        try
        {
            result = await CommitOnceAsync(actions, seen, ct);
            if (!result.Ok && result.Refusal == TimelineRefusalReason.StaleBase)
            {
                // Retry only when what landed since the agent last looked wrote other lanes than this step's own.
                HashSet<TimelineLane> mine = [.. actions.Select(a => a.Lane)];
                IReadOnlyList<TimelineBatch> since = [.. (await store.ListBatchesAsync(executionId, includeSuperseded: false, ct)).Where(b => b.ResultRevision > seen)];
                if (since.All(b => !b.Lanes.Overlaps(mine)))
                {
                    long head = (await store.GetHeadAsync(executionId, ct))?.Revision ?? seen;
                    result = await CommitOnceAsync(actions, head, ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // A store error never escapes the step's end: the buffer is dropped, the budget given back, the answer typed.
            result = TimelineCommitResult.Refused(TimelineRefusalReason.StoredDataUnreadable, seen, ["store_unavailable"]);
        }

        lock (_gate)
        {
            _pending.Clear();
            if (result.Ok)
                _lastSeen = result.Revision;
        }

        // What was reserved per call (an id list takes one per id), not the action count, goes back.
        if (!result.Ok)
            _budget.Refund(Interlocked.Exchange(ref _heldForPending, 0));
        return result;
    }

    private TimelineCommitRequest Request(IReadOnlyList<TimelineAction> actions, long baseRevision) =>
        new(executionId, stepResultId, containerStepResultId, turnIndex, loopSlot, stationStep, stationUseIndex,
            Mode, baseRevision, actions, writableLanes, workflowStepId);

    private Task<TimelineCommitResult> CommitOnceAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct) =>
        writer.CommitAsync(Request(actions, baseRevision), ct);
}
