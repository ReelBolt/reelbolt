namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>How a batch relates to earlier batches of the same step or member. Persisted by name, append-only.</summary>
public enum TimelineBatchMode
{
    /// <summary>A step dispatched again (Retry, review loop): its earlier batch for the same slot leaves the fold.</summary>
    Replace,

    /// <summary>A further turn of the same team member: earlier batches stay, the new one revises or removes its own items.</summary>
    Amend
}

/// <summary>
/// An atomic group of actions: all fold and validate, or none lands. It carries the revision it started from, the
/// revision it produced and the compiler revision, so a finished film is never re-materialized under new tables.
/// </summary>
/// <param name="Id">The batch record id.</param>
/// <param name="ExecutionId">The run (the run timeline is one row per execution).</param>
/// <param name="StepResultId">The step result row that owns the batch; supersede follows it.</param>
/// <param name="ContainerStepResultId">The container's row (ForEach, review loop, team) when the batch is a turn inside one.</param>
/// <param name="TurnIndex">The turn inside the container, or null outside one.</param>
/// <param name="LoopSlot">The review-loop slot a Replace batch occupies, or null.</param>
/// <param name="StationStep">Team session: the station step id, or null.</param>
/// <param name="StationUseIndex">Team session: the use index of the station run, or null.</param>
/// <param name="Mode">Replace or amend.</param>
/// <param name="BaseRevision">The revision of the document the batch compiled onto.</param>
/// <param name="ResultRevision">The revision it produced.</param>
/// <param name="CompilerRevision">The <see cref="TimelineCompilerRevision"/> it was compiled under.</param>
/// <param name="Sequence">Dispatch order in the run (not step order); the fold replays live batches by it.</param>
/// <param name="Actions">The ordered actions.</param>
/// <param name="AppliedKeys">The content keys of the actions that landed, as the commit answered them (null on a batch from before they were stored).</param>
/// <param name="Drops">What the commit dropped from this batch, with reasons (null likewise).</param>
/// <param name="WorkflowStepId">The workflow step that wrote it: a Replace matches on this plus the slot keys, not on the step-result id (a Retry or a review-loop pass writes a new row). Guid.Empty means unknown; the step-result id then stands in.</param>
public sealed record TimelineBatch(
    Guid Id,
    Guid ExecutionId,
    Guid StepResultId,
    Guid? ContainerStepResultId,
    int? TurnIndex,
    int? LoopSlot,
    Guid? StationStep,
    int? StationUseIndex,
    TimelineBatchMode Mode,
    long BaseRevision,
    long ResultRevision,
    int CompilerRevision,
    long Sequence,
    IReadOnlyList<TimelineAction> Actions,
    Guid WorkflowStepId = default,
    IReadOnlyList<string>? AppliedKeys = null,
    IReadOnlyList<TimelineActionDrop>? Drops = null)
{
    /// <summary>The lanes the batch writes.</summary>
    public IReadOnlySet<TimelineLane> Lanes => Actions.Select(a => a.Lane).ToHashSet();
}

/// <summary>
/// The compile tables' revision (the discipline of <c>DeterministicStepRevisions</c>). Bump it when a compile
/// function's output for the same action changes; it joins the step cache key for timeline steps.
/// </summary>
public static class TimelineCompilerRevision
{
    public const int Current = 3;
}
