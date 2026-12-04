using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>The outcome of folding live batches onto a document.</summary>
public sealed record TimelineFoldResult(
    EditTimeline Document,
    IReadOnlyList<string> Applied,
    IReadOnlyList<TimelineActionDrop> Dropped,
    TimelineRefusalReason? Refusal = null);

/// <summary>
/// fold(compile, live batches in dispatch order). Pure and deterministic; the structural primitives (slice S02)
/// implement it. Validation and commit are the writer's job, not the fold's.
/// </summary>
public interface ITimelineFold
{
    /// <summary>Compiles <paramref name="batches"/> in order onto <paramref name="baseDocument"/>.</summary>
    /// <summary>True when this fold can replay a batch committed under <paramref name="compilerRevision"/> (a supersede refold replays each batch under its own revision).</summary>
    bool Supports(int compilerRevision) => compilerRevision == TimelineCompilerRevision.Current;

    TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches);
}
