using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// The default fold until a real one (slice S04) is registered with Replace: answers every fold with the typed
/// <see cref="TimelineRefusalReason.FoldUnavailable"/> refusal and never throws, so the service resolves and a commit
/// is refused, not crashed.
/// </summary>
public sealed class RefusingTimelineFold : ITimelineFold
{
    public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches) =>
        new(baseDocument, [], [], TimelineRefusalReason.FoldUnavailable);
}
