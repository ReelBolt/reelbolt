using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows;

/// <summary>Resolves which steps a scoped render renders.</summary>
public static class TimelineRenderScope
{
    /// <summary>
    /// The ids of the steps this render renders: <see cref="TimelineRenderStepConfig.ScopeStepIds"/> when set (stored data and converted runs), else the steps of
    /// <paramref name="steps"/> at <see cref="TimelineRenderStepConfig.ScopeStepOrders"/> (an authored template, whose step ids are only known once it is provisioned).
    /// Null when the render is not scoped.
    /// </summary>
    public static IReadOnlyList<Guid>? ResolveScope(this TimelineRenderStepConfig config, IEnumerable<WorkflowStep> steps)
    {
        if (config.ScopeStepIds is { Count: > 0 } ids)
            return ids;
        if (config.ScopeStepOrders is not { Count: > 0 } orders)
            return null;
        return [.. steps.Where(s => orders.Contains(s.StepOrder)).Select(s => s.Id)];
    }
}
