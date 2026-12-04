
namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

/// <summary>
/// Where the timeline tools write and read: the run (the engine's log and writer, see <see cref="RunTimelineHost"/>) or the
/// editor (a scratch timeline, see <see cref="EditorScratchTimelineHost"/>; the change-set binding comes later). The tools
/// never know which one they hold.
/// </summary>
public interface ITimelineHost
{
    /// <summary>The workflow step the calls belong to; stamped as the author of every action.</summary>
    Guid StepId { get; }

    /// <summary>The display name of the agent making the calls.</summary>
    string AgentName { get; }

    /// <summary>The lanes the step declares it writes; null means every lane.</summary>
    IReadOnlySet<TimelineLane>? WritableLanes { get; }

    /// <summary>The lanes the step may read (its declared reads, writes and the implicit cut); null means every lane.</summary>
    IReadOnlySet<TimelineLane>? ReadableLanes => null;

    /// <summary>The ids the step was offered (anchors, tracks, assets); null means any id of the strict shape.</summary>
    IReadOnlySet<string>? OfferedIds => null;

    /// <summary>Screens free text before it is stored; null means no screening.</summary>
    ITimelineTextModerator? Moderator => null;

    /// <summary>Takes <paramref name="count"/> actions from the per-step cap; false (and nothing taken) when the cap would be passed.</summary>
    bool TryReserveAction(int count = 1);

    /// <summary>Gives back actions taken by <see cref="TryReserveAction"/> when the write was refused.</summary>
    void RefundAction(int count = 1) { }

    /// <summary>The head revision, 0 when there is no timeline yet.</summary>
    Task<long> HeadRevisionAsync(CancellationToken ct);

    /// <summary>Accepts the actions as one batch. A run host buffers them until <see cref="FlushAsync"/>; refusal is a typed answer, never a throw.</summary>
    Task<TimelineCommitResult> CommitAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct);

    /// <summary>The live batches in dispatch order, plus the buffered ones of this step.</summary>
    Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(CancellationToken ct);

    /// <summary>Drops what the step buffered and gives its cap back: a retry of the same step starts from nothing, never on top of the attempt before it.</summary>
    void ResetPending() { }

    /// <summary>Commits what the step buffered as one batch (the step's end). Null when nothing was buffered.</summary>
    Task<TimelineCommitResult?> FlushAsync(CancellationToken ct) => Task.FromResult<TimelineCommitResult?>(null);
}

/// <summary>The verdict of a text screen.</summary>
public enum TimelineTextVerdict
{
    Allow,
    Refuse
}

/// <summary>The moderation hook of the write tools: shown text is screened before it is stored. A throw holds the write.</summary>
public interface ITimelineTextModerator
{
    Task<TimelineTextVerdict> CheckAsync(string text, CancellationToken ct);
}

/// <summary>The per-step action cap shared by both hosts.</summary>
public sealed class TimelineActionBudget(int max = TimelineCommitRequest.MaxActionsPerBatch)
{
    private int _used;

    /// <summary>Counts units already spent (a replayed staged set) without refusing; anything over the cap leaves no room.</summary>
    public void Seed(int units) => Interlocked.Add(ref _used, Math.Max(0, units));

    public bool TryTake(int count = 1)
    {
        if (count < 1 || Interlocked.Add(ref _used, count) <= max)
            return count >= 1;
        Interlocked.Add(ref _used, -count);
        return false;
    }

    public void Refund(int count) => Interlocked.Add(ref _used, -Math.Max(count, 0));
}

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

/// <summary>An in-memory timeline for the editor surface: accepts lane-legal actions, keeps them in order, validates nothing structural.</summary>
public sealed class EditorScratchTimelineHost(
    Guid stepId,
    string agentName,
    IReadOnlySet<TimelineLane>? writableLanes = null,
    IReadOnlySet<TimelineLane>? readableLanes = null,
    IReadOnlySet<string>? offeredIds = null,
    ITimelineTextModerator? moderator = null) : ITimelineHost
{
    private readonly object _gate = new();
    private readonly List<TimelineBatch> _batches = [];
    private readonly TimelineActionBudget _budget = new();
    private long _revision;

    public Guid StepId => stepId;

    public string AgentName => agentName;

    public IReadOnlySet<TimelineLane>? WritableLanes => writableLanes;

    public IReadOnlySet<TimelineLane>? ReadableLanes => readableLanes;

    public IReadOnlySet<string>? OfferedIds => offeredIds;

    public ITimelineTextModerator? Moderator => moderator;

    public bool TryReserveAction(int count = 1) => _budget.TryTake(count);

    public void RefundAction(int count = 1) => _budget.Refund(count);

    public Task<long> HeadRevisionAsync(CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_revision);
    }

    public Task<TimelineCommitResult> CommitAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (actions.Count == 0)
                return Task.FromResult(TimelineCommitResult.Refused(TimelineRefusalReason.EmptyBatch, _revision));
            if (baseRevision != _revision)
                return Task.FromResult(TimelineCommitResult.Refused(TimelineRefusalReason.StaleBase, _revision));
            if (writableLanes is null || actions.Any(a => !writableLanes.Contains(a.Lane)))
                return Task.FromResult(TimelineCommitResult.Refused(TimelineRefusalReason.LaneNotWritable, _revision));

            long next = _revision + 1;
            TimelineBatch batch = new(
                Guid.NewGuid(), Guid.Empty, stepId, null, null, null, null, null, TimelineBatchMode.Amend, _revision, next,
                TimelineCompilerRevision.Current, next, actions, stepId);
            _batches.Add(batch);
            _revision = next;
            return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(actions, TimelineItemKeys.SaltFor(batch)), [], next, BatchId: batch.Id));
        }
    }

    public Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<TimelineBatch>>([.. _batches]);
    }
}

/// <summary>
/// Carries "the step now running declares lanes, and writes to this host" to the agent it runs, like
/// the engine's step-output ambient: nothing entered means no tool is added and the tool list is the same
/// instance, so a step without lanes is byte-identical to before.
/// </summary>
public static class TimelineStepAmbient
{
    private static readonly AsyncLocal<ITimelineHost?> CurrentHost = new();

    /// <summary>The host of the running step, or null.</summary>
    public static ITimelineHost? Host => CurrentHost.Value;

    /// <summary>Makes <paramref name="host"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(ITimelineHost host)
    {
        ITimelineHost? previous = CurrentHost.Value;
        CurrentHost.Value = host;
        return new Restore(previous);
    }

    /// <summary>
    /// Hides the running step's host until the returned scope is disposed: code run inside it (a room's seats, a solo fallback) has
    /// no timeline tools, whatever the step declares. The caller keeps the host and enters it again for the one run that may write.
    /// </summary>
    public static IDisposable Suspend()
    {
        ITimelineHost? previous = CurrentHost.Value;
        CurrentHost.Value = null;
        return new Restore(previous);
    }

    private sealed class Restore(ITimelineHost? previous) : IDisposable
    {
        public void Dispose() => CurrentHost.Value = previous;
    }
}
