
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
