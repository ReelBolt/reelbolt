using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.Engine.Agentic;

/// <summary>
/// An in-memory host for one MCP session: lane-legal actions are kept in order, the same as the editor scratch host, but only the
/// kinds the staged change set can carry are accepted, so nothing is ever staged that the person could not review.
/// </summary>
public sealed class StagedTimelineHost : ITimelineHost
{
    internal static readonly IReadOnlySet<TimelineActionKind> Stageable = new HashSet<TimelineActionKind>
    {
        TimelineActionKind.RemoveSpan, TimelineActionKind.AddTitle, TimelineActionKind.PlaceSound, TimelineActionKind.SetLook,
        TimelineActionKind.AddNote, TimelineActionKind.ReviseItem, TimelineActionKind.RemoveItem, TimelineActionKind.KeepSpans,
        TimelineActionKind.PlaceMusic, TimelineActionKind.AddGraphicAsset, TimelineActionKind.AddMove,
        TimelineActionKind.AddRamp, TimelineActionKind.AddFlash, TimelineActionKind.FollowSubject,
        TimelineActionKind.ApplyRegionEffect, TimelineActionKind.PinScreen
    };

    private readonly EditorScratchTimelineHost _inner = new(Guid.NewGuid(), McpClientLabel.Fallback, AllLanes);

    /// <summary>The host of the open change set: the actions already staged on its row are replayed in as the first batch.</summary>
    public StagedTimelineHost(IReadOnlyList<TimelineAction>? staged = null)
    {
        if (staged is { Count: > 0 })
        {
            _inner.CommitAsync(staged, 0, CancellationToken.None).GetAwaiter().GetResult();
            _budget.Seed(staged.Sum(TimelineActionCap.Units));
        }
    }

    public Guid StepId => _inner.StepId;

    public string AgentName => _inner.AgentName;

    /// <summary>The connected assistant holds every lane of the bound timeline (S10: a host with no lanes writes nothing, so "every lane" is stated, not null).</summary>
    private static readonly IReadOnlySet<TimelineLane> AllLanes = new HashSet<TimelineLane>(Enum.GetValues<TimelineLane>());

    public IReadOnlySet<TimelineLane>? WritableLanes => AllLanes;

    /// <summary>The most actions one open change set may hold.</summary>
    public const int MaxActionsPerChangeSet = TimelineActionCap.MaxActionsPerChangeSet;

    private readonly TimelineActionBudget _budget = new(MaxActionsPerChangeSet);

    /// <summary>Takes from the per-change-set cap (200 units); false and nothing taken when it would be passed, so the write answers {ok:false} and stages nothing.</summary>
    public bool TryReserveAction(int count = 1) => _budget.TryTake(count);

    public Task<long> HeadRevisionAsync(CancellationToken ct) => _inner.HeadRevisionAsync(ct);

    public async Task<TimelineCommitResult> CommitAsync(IReadOnlyList<TimelineAction> actions, long baseRevision, CancellationToken ct)
    {
        TimelineAction? unsupported = actions.FirstOrDefault(a => !Stageable.Contains(a.Kind));
        if (unsupported is not null)
            return TimelineCommitResult.Refused(
                TimelineRefusalReason.ValidatorRefused, await _inner.HeadRevisionAsync(ct), [$"not_stageable_yet: {unsupported.Kind}"]);
        return await _inner.CommitAsync(actions, baseRevision, ct);
    }

    public Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(CancellationToken ct) => _inner.ListBatchesAsync(ct);
}
