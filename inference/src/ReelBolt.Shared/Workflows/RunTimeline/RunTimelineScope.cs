using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// Which batches of a run timeline one compile's render leaves out. A render scoped to a compile (<see cref="TimelineRenderStepConfig.ScopeStepIds"/>)
/// folds the batches of its own steps and of every step that is no compile's; the cut-only resolve steps and the compiles of the other pairs
/// are left out, so a second compile on one path renders its own film and not the first one's cuts as well.
/// </summary>
public static class RunTimelineScope
{
    /// <summary>The ids of the run's compile steps and cut-only resolve steps that are not in <paramref name="scope"/>.</summary>
    public static IReadOnlySet<Guid> LeftOut(IEnumerable<WorkflowStep> steps, IReadOnlyCollection<Guid> scope) =>
        steps.Where(s => (NewEngine.IsStoredCompile(s) || RenderPlanStep.IsCutOnly(s)) && !scope.Contains(s.Id)).Select(s => s.Id).ToHashSet();

    /// <summary>Whether the batch was written by a step in <paramref name="leftOut"/> (by its step id, else by every one of its actions' author).</summary>
    public static bool IsLeftOut(TimelineBatch batch, IReadOnlySet<Guid> leftOut) =>
        leftOut.Contains(batch.WorkflowStepId)
        || (batch.Actions.Count > 0 && batch.Actions.All(a => leftOut.Contains(a.AuthorStep)));
}
