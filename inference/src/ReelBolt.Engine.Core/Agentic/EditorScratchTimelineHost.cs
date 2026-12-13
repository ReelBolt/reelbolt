namespace ReelBolt.Shared.Workflows.RunTimeline.Tools;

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
