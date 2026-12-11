using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// Lays out how a shipped template makes its film: each authored render plan step (<see cref="StepType.ResolveRunTimeline"/>) gets its
/// cut-only resolve step right before it and a <see cref="StepType.TimelineRender"/> right after it, every step reference moves with the
/// inserted steps, and a render whose plan step can run after another plan step on one path names its own steps by order
/// (<see cref="TimelineRenderStepConfig.ScopeStepOrders"/>). A template that makes its film without a plan step (the promos) ends in one render.
/// </summary>
public static class TemplateRenders
{
    /// <summary>The render step's config: the run timeline, the plain delivery file; the format and the captions are bindable.</summary>
    public const string DefaultRenderConfigJson = $$"""{"version":1,"{{RunTimelineConfigKeys.UseRunTimeline}}":true,"outputFileName":"film.mp4"}""";

    /// <summary>The subtitles template also writes the SRT and VTT sidecars.</summary>
    public const string SubtitlesRenderConfigJson = $$"""{"version":1,"{{RunTimelineConfigKeys.UseRunTimeline}}":true,"outputFileName":"film.mp4","captions":"Both"}""";

    /// <summary>The label of an inserted render step.</summary>
    public const string RenderLabel = "Render the film from the run timeline";

    private static readonly HashSet<string> TrailingRenderKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "lean-context-promo",
        WorkflowTemplateCatalog.StarterTemplateKey,
        WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey,
        "quick-win-promo-plates",
        WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey,
    };

    private static readonly Dictionary<string, string> RenderConfigByKey = new(StringComparer.OrdinalIgnoreCase)
    {
        [WorkflowTemplateCatalog.SoundEffectsTemplateKey] = DefaultRenderConfigJson,
        [WorkflowTemplateCatalog.SubtitlesTemplateKey] = SubtitlesRenderConfigJson,
    };

    private static readonly PropertyInfo[] Shared =
    [
        .. typeof(WorkflowTemplateStepDefinition).GetProperties()
            .Where(p => typeof(WorkflowStep).GetProperty(p.Name) is { CanWrite: true } w && w.PropertyType == p.PropertyType)
    ];

    /// <summary>The template with its renders laid out and its version moved on by one; the same instance when it has no plan step and is no promo.</summary>
    public static WorkflowTemplateDefinition Expand(WorkflowTemplateDefinition template)
    {
        string baseKey = ReceiptEditions.BaseKeyOf(template.Key) ?? template.Key;
        bool trailing = TrailingRenderKeys.Contains(baseKey) && template.Steps.All(s => s.StepType != StepType.TimelineRender);
        if (!template.Steps.Any(IsAuthoredPlan) && !trailing)
            return template;

        Dictionary<Guid, WorkflowTemplateStepDefinition> authored = [];
        List<WorkflowStep> steps = [];
        for (int i = 0; i < template.Steps.Count; i++)
        {
            WorkflowStep step = ToStep(template.Steps[i], i + 1);
            authored[step.Id] = template.Steps[i];
            steps.Add(step);
        }

        ExpandSteps(steps, RenderConfigByKey.GetValueOrDefault(baseKey), trailing);
        return template with
        {
            Version = template.Version + 1,
            Steps = [.. steps.OrderBy(s => s.StepOrder).Select(s => ToDefinition(s, authored))]
        };
    }

    /// <summary>
    /// Lays out the renders of <paramref name="steps"/> in place: every <see cref="StepType.ResolveRunTimeline"/> that has no cut-only resolve
    /// step before it becomes a render plan step with its cut-only resolve step before it and a render after it (the render named
    /// <paramref name="renderConfigJson"/>, else one carrying the plan step's encode settings); a <paramref name="trailing"/> render ends the
    /// steps. Inserted steps carry no agent. Every reference moves with the inserted steps.
    /// </summary>
    public static void ExpandSteps(List<WorkflowStep> steps, string? renderConfigJson, bool trailing)
    {
        bool At(int order, Func<WorkflowStep, bool> test) => steps.Any(p => p.StepOrder == order && test(p));
        List<WorkflowStep> authoredPlans = [.. steps.Where(s => s.StepType == StepType.ResolveRunTimeline
            && !(RenderPlanStep.IsCutOnly(s) && At(s.StepOrder + 1, RenderPlanStep.Is))
            && !(RenderPlanStep.Is(s) && At(s.StepOrder - 1, RenderPlanStep.IsCutOnly)))];
        if (authoredPlans.Count == 0 && !trailing)
            return;

        foreach (WorkflowStep plan in authoredPlans)
            plan.PlanConfigJson = WithPlanFlags(plan.PlanConfigJson);

        bool scoped = NewEngine.CompilesShareAPath(steps);
        IReadOnlyDictionary<Guid, Guid> resolveOf = NewEngine.AddResolveSteps(steps, authoredPlans);
        Dictionary<Guid, Guid> renderOf = [];
        foreach (WorkflowStep plan in authoredPlans.OrderByDescending(s => s.StepOrder).ToList())
        {
            WorkflowStep? next = steps.FirstOrDefault(s => s.StepOrder == plan.StepOrder + 1);
            if (next is { StepType: StepType.TimelineRender })
            {
                renderOf[plan.Id] = next.Id;
                continue;
            }

            WorkflowStep render = new()
            {
                Id = Guid.NewGuid(),
                Label = RenderLabel,
                StepType = StepType.TimelineRender,
                TimelineRenderConfigJson = renderConfigJson ?? NewEngine.RenderConfigFor(plan.PlanConfigJson),
            };
            StepRenumbering.InsertAfter(steps, plan.StepOrder, render);
            renderOf[plan.Id] = render.Id;
        }

        foreach (WorkflowStep plan in authoredPlans)
            plan.PlanConfigJson = WithoutEncodeStage(plan.PlanConfigJson!);

        if (trailing)
        {
            steps.Add(new WorkflowStep
            {
                Id = Guid.NewGuid(),
                StepOrder = steps.Max(s => s.StepOrder) + 1,
                Label = RenderLabel,
                StepType = StepType.TimelineRender,
                TimelineRenderConfigJson = DefaultRenderConfigJson,
            });
        }

        if (scoped)
        {
            foreach ((Guid plan, Guid render) in renderOf)
            {
                WorkflowStep renderStep = steps.Single(s => s.Id == render);
                JsonObject config = JsonNode.Parse(renderStep.TimelineRenderConfigJson ?? "{}")!.AsObject();
                config["scopeStepOrders"] = new JsonArray(OrderOf(steps, resolveOf[plan]), OrderOf(steps, plan));
                renderStep.TimelineRenderConfigJson = config.ToJsonString();
            }
        }
    }

    private static bool IsAuthoredPlan(WorkflowTemplateStepDefinition step) => step.StepType == StepType.ResolveRunTimeline;

    private static int OrderOf(List<WorkflowStep> steps, Guid id) => steps.Single(s => s.Id == id).StepOrder;

    private static string WithoutEncodeStage(string json)
    {
        JsonObject config = JsonNode.Parse(json)!.AsObject();
        return config.Remove("encodeStage") ? config.ToJsonString() : json;
    }

    private static string WithPlanFlags(string? json)
    {
        JsonObject config = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json)!.AsObject();
        config["shadowTimeline"] = true;
        config["shadowOnly"] = true;
        return config.ToJsonString();
    }

    private static WorkflowStep ToStep(WorkflowTemplateStepDefinition definition, int order)
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = order };
        foreach (PropertyInfo property in Shared)
            typeof(WorkflowStep).GetProperty(property.Name)!.SetValue(step, property.GetValue(definition));
        step.SelectedPriorStepOrdersJson = definition.SelectedPriorStepOrders is { } prior ? JsonSerializer.Serialize(prior) : null;
        return step;
    }

    private static WorkflowTemplateStepDefinition ToDefinition(WorkflowStep step, Dictionary<Guid, WorkflowTemplateStepDefinition> authored)
    {
        WorkflowTemplateStepDefinition definition = authored.TryGetValue(step.Id, out WorkflowTemplateStepDefinition? original)
            ? original with { }
            : new WorkflowTemplateStepDefinition(AgentType.VideoTransform, step.Label, step.StepType);
        foreach (PropertyInfo property in Shared)
            property.SetValue(definition, typeof(WorkflowStep).GetProperty(property.Name)!.GetValue(step));
        List<int>? prior = step.SelectedPriorStepOrdersJson is { } json ? JsonSerializer.Deserialize<List<int>>(json) : null;
        return definition with
        {
            SelectedPriorStepOrders = original?.SelectedPriorStepOrders is { } kept && prior is not null && kept.SequenceEqual(prior) ? kept : prior
        };
    }
}
