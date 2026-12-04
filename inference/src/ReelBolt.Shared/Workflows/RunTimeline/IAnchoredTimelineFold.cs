using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// A fold that can take the run's anchors per call (the artifact differs per run), leaving <see cref="ITimelineFold"/>
/// unchanged. The run timeline service resolves the anchors once per commit or refold and uses this when the fold offers it.
/// </summary>
public interface IAnchoredTimelineFold : ITimelineFold
{
    /// <summary>Folds <paramref name="batches"/> onto <paramref name="baseDocument"/> with <paramref name="anchors"/> resolving ids.</summary>
    TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches, ITimelineAnchors anchors);
}
