using System.Reflection;
using System.Text.Json.Nodes;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Workflows;

/// <summary>
/// The recipe's film steps as a patch edits them: <see cref="Collapse"/> leaves each render plan step without its cut-only resolve step and
/// its render, so a patch places its steps and settings around the plan step alone; <see cref="Expand"/> lays the resolve and render steps
/// out again (<see cref="TemplateRenders.ExpandSteps"/>), every reference moving with them.
/// </summary>
internal static class RecipeRenders
{
    private static readonly PropertyInfo[] Shared =
    [
        .. typeof(CreateWorkflowStepRequest).GetProperties()
            .Where(p => typeof(WorkflowStep).GetProperty(p.Name) is { CanWrite: true } w && w.PropertyType == p.PropertyType)
    ];

    /// <summary>The recipe as authored before its renders were laid out, and the render config its renders share (null when they differ).</summary>
    public static (List<CreateWorkflowStepRequest> Steps, string? RenderConfigJson, bool Trailing) Collapse(IReadOnlyList<CreateWorkflowStepRequest> steps)
    {
        List<CreateWorkflowStepRequest> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<string?> renders = [.. ordered.Where(IsRender).Select(s => s.TimelineRenderConfigJson).Distinct()];
        bool trailing = ordered.Count > 0 && IsRender(ordered[^1]) && !ordered.Any(IsPlan);
        for (int i = ordered.Count - 1; i >= 0; i--)
        {
            bool cutBeforePlan = IsCutOnly(ordered[i]) && i + 1 < ordered.Count && IsPlan(ordered[i + 1]);
            if (!IsRender(ordered[i]) && !cutBeforePlan)
                continue;
            if (IsRender(ordered[i]) && i > 0 && IsPlan(ordered[i - 1]) && EncodeStageOf(ordered[i]) is { } stage)
                ordered[i - 1] = ordered[i - 1] with { PlanConfigJson = WithEncodeStage(ordered[i - 1].PlanConfigJson!, stage) };
            int order = ordered[i].StepOrder;
            ordered.RemoveAt(i);
            for (int j = 0; j < ordered.Count; j++)
            {
                CreateWorkflowStepRequest shifted = RecipePatches.ShiftReferencesOf(ordered[j], order + 1, -1);
                ordered[j] = shifted.StepOrder > order ? shifted with { StepOrder = shifted.StepOrder - 1 } : shifted;
            }
        }

        return (ordered, renders.Count == 1 ? renders[0] : null, trailing);
    }

    /// <summary>The recipe with its renders laid out again; inserted steps run as <paramref name="renderAgentId"/>.</summary>
    public static List<CreateWorkflowStepRequest> Expand(
        IReadOnlyList<CreateWorkflowStepRequest> steps, string? renderConfigJson, bool trailing, Guid renderAgentId)
    {
        Dictionary<Guid, CreateWorkflowStepRequest> authored = [];
        List<WorkflowStep> rows = [];
        foreach (CreateWorkflowStepRequest request in steps.OrderBy(s => s.StepOrder))
        {
            WorkflowStep row = new() { Id = Guid.NewGuid() };
            foreach (PropertyInfo property in Shared)
                typeof(WorkflowStep).GetProperty(property.Name)!.SetValue(row, property.GetValue(request));
            row.StepType = Enum.TryParse(request.StepType, out StepType type) ? type : StepType.Agent;
            authored[row.Id] = request;
            rows.Add(row);
        }

        TemplateRenders.ExpandSteps(rows, renderConfigJson, trailing && !rows.Any(r => r.StepType == StepType.TimelineRender));
        foreach (WorkflowStep row in rows.Where(r => !authored.ContainsKey(r.Id)))
            row.AgentDefinitionId = renderAgentId;
        return
        [
            .. rows.OrderBy(r => r.StepOrder).Select(row =>
            {
                CreateWorkflowStepRequest request = authored.TryGetValue(row.Id, out CreateWorkflowStepRequest? original)
                    ? original with { }
                    : new CreateWorkflowStepRequest(renderAgentId, row.StepOrder, null, row.Label, row.StepType.ToString());
                foreach (PropertyInfo property in Shared)
                    property.SetValue(request, typeof(WorkflowStep).GetProperty(property.Name)!.GetValue(row));
                return request;
            }),
        ];
    }

    private static string? EncodeStageOf(CreateWorkflowStepRequest render) =>
        render.TimelineRenderConfigJson is { } json && JsonNode.Parse(json)?["encode"]?["stage"] is JsonValue stage && stage.TryGetValue(out string? text)
            ? text
            : null;

    private static string WithEncodeStage(string planConfigJson, string stage)
    {
        JsonObject config = JsonNode.Parse(planConfigJson)!.AsObject();
        config["encodeStage"] = stage;
        return config.ToJsonString();
    }

    private static bool IsRender(CreateWorkflowStepRequest step) => step.StepType == nameof(StepType.TimelineRender);

    private static bool IsPlan(CreateWorkflowStepRequest step) =>
        step.StepType == nameof(StepType.ResolveRunTimeline) && RenderPlanStep.Is(StepType.ResolveRunTimeline, step.PlanConfigJson);

    private static bool IsCutOnly(CreateWorkflowStepRequest step) =>
        step.StepType == nameof(StepType.ResolveRunTimeline) && !IsPlan(step);
}
