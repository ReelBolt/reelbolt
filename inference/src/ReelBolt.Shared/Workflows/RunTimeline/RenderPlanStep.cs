using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The render plan step: the plan-mode <see cref="StepType.ResolveRunTimeline"/> (config keyed <c>shadowOnly</c>) that plans the film the
/// following <see cref="StepType.TimelineRender"/> renders. It is the one answer to "is this the step that plans the film", so pricing, caching,
/// anchors, review settings, censoring and replay agree; the cut-only <see cref="StepType.ResolveRunTimeline"/> (no <c>shadowOnly</c>) is not one.
/// </summary>
public static class RenderPlanStep
{
    private const string PlanMember = "shadowOnly";

    /// <summary>Whether this step is the render plan step.</summary>
    public static bool Is(WorkflowStep step) => Is(step.StepType, step.PlanConfigJson);

    /// <summary>The same check on the type and the config column of one step.</summary>
    public static bool Is(StepType stepType, string? planConfigJson) =>
        stepType == StepType.ResolveRunTimeline && HasPlanFlag(planConfigJson);

    /// <summary>Whether this step is the cut-only resolve step (a <see cref="StepType.ResolveRunTimeline"/> that does not plan).</summary>
    public static bool IsCutOnly(WorkflowStep step) =>
        step.StepType == StepType.ResolveRunTimeline && !Is(step);

    /// <summary>Legacy reader for stored steps: turns every stored plan-only compile among <paramref name="steps"/> into its render plan step in place (same id and order). Returns whether any changed.</summary>
    public static bool Retire(IEnumerable<WorkflowStep> steps)
    {
        bool changed = false;
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile && HasPlanFlag(s.PlanConfigJson)))
        {
            step.StepType = StepType.ResolveRunTimeline;
            changed = true;
        }

        return changed;
    }

    /// <summary>Turns every stored compile among <paramref name="steps"/> into its render plan step in place, planning the cut and encoding nothing, whether or not the stored config asked to plan. Returns whether any changed.</summary>
    public static bool RetireAll(IEnumerable<WorkflowStep> steps)
    {
        bool changed = false;
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            step.PlanConfigJson = WithPlanFlags(step.PlanConfigJson);
            step.StepType = StepType.ResolveRunTimeline;
            changed = true;
        }

        return changed;
    }

    private static string WithPlanFlags(string? json)
    {
        JsonObject config;
        try
        {
            config = string.IsNullOrWhiteSpace(json) ? [] : JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            config = [];
        }

        config[PlanMember] = true;
        config["shadowTimeline"] = true;
        return config.ToJsonString();
    }

    private static bool HasPlanFlag(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            return JsonNode.Parse(json) is JsonObject o
                && o.Any(p => string.Equals(p.Key, PlanMember, StringComparison.OrdinalIgnoreCase) && p.Value is JsonValue v && v.TryGetValue(out bool b) && b);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
