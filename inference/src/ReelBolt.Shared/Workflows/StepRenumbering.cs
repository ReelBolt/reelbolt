using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows;

/// <summary>
/// The one place that inserts steps into a recipe's own copy of its steps and rewrites every reference to a step by its order, so a
/// reference keeps pointing at the same logical step: a Conditional's branch orders (the token <c>"end"</c> stays), a ReviewLoop's loop
/// target, the prior-step selection, and the step orders inside every step config and the input mapping.
/// <para>
/// What counts as a step order is an explicit list, not a naming guess: <see cref="OrderMembers"/> (a number under that member name, at any
/// depth of a config) and <see cref="OrderListMembers"/> (an array of numbers under that member name). A test walks every config type and fails
/// when a member that holds a step order is missing from the lists, so a new one cannot be missed. <c>ParallelAgentIdsJson</c> holds agent ids,
/// not orders, and is left alone.
/// </para>
/// A config with nothing to move comes back as the same string, byte for byte.
/// </summary>
public static class StepRenumbering
{
    /// <summary>The config members (matched without regard to case) whose number is the order of a step.</summary>
    public static readonly IReadOnlySet<string> OrderMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "stepOrder",
        "sourceStepOrder",
        "analysisStepOrder",
        "captionTranslationStepOrder",
        "pickupVoiceoverStepOrder",
        "voiceoverStepOrder",
        "narrationWriterStepOrder",
        "pickupPlannerStepOrder",
        "scriptwriterStepOrder",
        "leadStepOrder",
        "reviewerStepOrder",
        "parseStepOrder",
        "effectiveLead", // TeamStepConfig.EffectiveLead: the lead step, derived from leadStepOrder or the first member
    };

    /// <summary>The config members (matched without regard to case) whose array of numbers holds the orders of steps.</summary>
    public static readonly IReadOnlySet<string> OrderListMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "adviserStepOrders",
        "memberStepOrders",
        "designFallbackStepOrders",
        "productFallbackStepOrders",
        "scopeStepOrders",
    };

    /// <summary>The config members (matched without regard to case) whose object keys are the orders of steps (a station's use count by step order).</summary>
    public static readonly IReadOnlySet<string> OrderKeyedMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "stationUses",
    };

    /// <summary>The <see cref="WorkflowStep"/> text columns that hold no step order (agent ids); every other <c>*Json</c> column is walked.</summary>
    public static readonly IReadOnlySet<string> ColumnsWithoutOrders = new HashSet<string>(StringComparer.Ordinal) { nameof(WorkflowStep.ParallelAgentIdsJson) };

    private static readonly (string Name, Func<WorkflowStep, string?> Get, Action<WorkflowStep, string?> Set)[] JsonColumns =
    [
        (nameof(WorkflowStep.EdgeConditionJson), s => s.EdgeConditionJson, (s, v) => s.EdgeConditionJson = v),
        (nameof(WorkflowStep.InputMappingJson), s => s.InputMappingJson, (s, v) => s.InputMappingJson = v),
        (nameof(WorkflowStep.ExtractConfigJson), s => s.ExtractConfigJson, (s, v) => s.ExtractConfigJson = v),
        (nameof(WorkflowStep.VideoAnalyzeConfigJson), s => s.VideoAnalyzeConfigJson, (s, v) => s.VideoAnalyzeConfigJson = v),
        (nameof(WorkflowStep.PlanConfigJson), s => s.PlanConfigJson, (s, v) => s.PlanConfigJson = v),
        (nameof(WorkflowStep.VideoGenerateConfigJson), s => s.VideoGenerateConfigJson, (s, v) => s.VideoGenerateConfigJson = v),
        (nameof(WorkflowStep.EditRoomConfigJson), s => s.EditRoomConfigJson, (s, v) => s.EditRoomConfigJson = v),
        (nameof(WorkflowStep.GraphicsRoomConfigJson), s => s.GraphicsRoomConfigJson, (s, v) => s.GraphicsRoomConfigJson = v),
        (nameof(WorkflowStep.ColorGradeRoomConfigJson), s => s.ColorGradeRoomConfigJson, (s, v) => s.ColorGradeRoomConfigJson = v),
        (nameof(WorkflowStep.ConditionalConfigJson), s => s.ConditionalConfigJson, (s, v) => s.ConditionalConfigJson = v),
        (nameof(WorkflowStep.ReviewLoopConfigJson), s => s.ReviewLoopConfigJson, (s, v) => s.ReviewLoopConfigJson = v),
        (nameof(WorkflowStep.VoiceoverConfigJson), s => s.VoiceoverConfigJson, (s, v) => s.VoiceoverConfigJson = v),
        (nameof(WorkflowStep.ThumbnailGenerateConfigJson), s => s.ThumbnailGenerateConfigJson, (s, v) => s.ThumbnailGenerateConfigJson = v),
        (nameof(WorkflowStep.TimelineRenderConfigJson), s => s.TimelineRenderConfigJson, (s, v) => s.TimelineRenderConfigJson = v),
        (nameof(WorkflowStep.DailiesRoomConfigJson), s => s.DailiesRoomConfigJson, (s, v) => s.DailiesRoomConfigJson = v),
        (nameof(WorkflowStep.DesignSystemConfigJson), s => s.DesignSystemConfigJson, (s, v) => s.DesignSystemConfigJson = v),
        (nameof(WorkflowStep.ExtractFrameConfigJson), s => s.ExtractFrameConfigJson, (s, v) => s.ExtractFrameConfigJson = v),
        (nameof(WorkflowStep.AudioGenerateConfigJson), s => s.AudioGenerateConfigJson, (s, v) => s.AudioGenerateConfigJson = v),
        (nameof(WorkflowStep.PinInsertConfigJson), s => s.PinInsertConfigJson, (s, v) => s.PinInsertConfigJson = v),
        (nameof(WorkflowStep.AudioCleanupConfigJson), s => s.AudioCleanupConfigJson, (s, v) => s.AudioCleanupConfigJson = v),
        (nameof(WorkflowStep.VideoEnhanceConfigJson), s => s.VideoEnhanceConfigJson, (s, v) => s.VideoEnhanceConfigJson = v),
        (nameof(WorkflowStep.ImageGenerateConfigJson), s => s.ImageGenerateConfigJson, (s, v) => s.ImageGenerateConfigJson = v),
        (nameof(WorkflowStep.TeamConfigJson), s => s.TeamConfigJson, (s, v) => s.TeamConfigJson = v),
        (nameof(WorkflowStep.ContinueCompositionJson), s => s.ContinueCompositionJson, (s, v) => s.ContinueCompositionJson = v),
    ];

    /// <summary>The names of the <see cref="WorkflowStep"/> text columns this walks (for the drift test).</summary>
    public static IReadOnlyList<string> WalkedColumns => [.. JsonColumns.Select(c => c.Name), nameof(WorkflowStep.SelectedPriorStepOrdersJson)];

    /// <summary>
    /// Puts <paramref name="inserted"/> directly after the step whose order is <paramref name="afterOrder"/>: it takes the next order, every step
    /// at or after that order moves one later, and every reference to a moved step moves with it (references to steps before it do not change).
    /// <paramref name="steps"/> is the run's own copy and is changed in place; the list keeps its step order.
    /// </summary>
    public static void InsertAfter(IList<WorkflowStep> steps, int afterOrder, WorkflowStep inserted)
    {
        int at = afterOrder + 1;
        int index = -1;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].StepOrder == afterOrder)
                index = i;
        }

        if (index < 0)
            throw new InvalidOperationException($"No step has order {afterOrder}, so nothing can be inserted after it.");

        foreach (WorkflowStep step in steps)
        {
            ShiftReferences(step, at, 1);
            if (step.StepOrder >= at)
                step.StepOrder++;
        }

        inserted.StepOrder = at;
        steps.Insert(index + 1, inserted);
    }

    /// <summary>
    /// Moves every reference of <paramref name="step"/> to a step at or after <paramref name="at"/> by <paramref name="by"/>. A branch or loop
    /// target that names <paramref name="blockEntryOrder"/> itself, when given, stays there: it names the entry of a block that keeps that
    /// order, so the inserted step is what the branch enters.
    /// </summary>
    public static void ShiftReferences(WorkflowStep step, int at, int by, int? blockEntryOrder = null)
    {
        step.LoopTargetStepOrder = ShiftOrder(step.LoopTargetStepOrder, at, by, blockEntryOrder);
        step.TrueBranchStepOrder = ShiftText(step.TrueBranchStepOrder, at, by, blockEntryOrder);
        step.FalseBranchStepOrder = ShiftText(step.FalseBranchStepOrder, at, by, blockEntryOrder);
        step.SelectedPriorStepOrdersJson = ShiftJson(step.SelectedPriorStepOrdersJson, at, by, orderArray: true);
        foreach ((_, Func<WorkflowStep, string?> get, Action<WorkflowStep, string?> set) in JsonColumns)
        {
            string? before = get(step);
            string? after = ShiftJson(before, at, by);
            if (!ReferenceEquals(before, after))
                set(step, after);
        }
    }

    private static int? ShiftOrder(int? order, int at, int by, int? blockEntryOrder) =>
        order is null || order == blockEntryOrder ? order : order >= at ? order + by : order;

    private static string? ShiftText(string? text, int at, int by, int? blockEntryOrder) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int order) && order != blockEntryOrder && order >= at
            ? (order + by).ToString(CultureInfo.InvariantCulture)
            : text;

    /// <summary>
    /// <paramref name="json"/> with every step order at or after <paramref name="at"/> moved by <paramref name="by"/>: a number under a member of
    /// <see cref="OrderMembers"/>, the numbers of an array under a member of <see cref="OrderListMembers"/>, or, when <paramref name="orderArray"/>, the numbers of a top-level array
    /// (the prior-step selection). The same string instance when nothing moved or the text is not JSON.
    /// </summary>
    public static string? ShiftJson(string? json, int at, int by, bool orderArray = false)
    {
        if (string.IsNullOrWhiteSpace(json))
            return json;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }

        if (root is null)
            return json;
        bool changed = root is JsonArray top && orderArray ? ShiftNumbers(top, at, by) : ShiftNode(root, at, by);
        return changed ? root.ToJsonString() : json;
    }

    private static bool ShiftNumbers(JsonArray array, int at, int by)
    {
        bool changed = false;
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonValue v && v.TryGetValue(out int n) && n >= at)
            {
                array[i] = n + by;
                changed = true;
            }
        }

        return changed;
    }

    private static bool ShiftNode(JsonNode node, int at, int by)
    {
        bool changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).ToList())
                {
                    JsonNode? child = obj[key];
                    if (OrderMembers.Contains(key) && child is JsonValue v && v.TryGetValue(out int n))
                    {
                        if (n >= at)
                        {
                            obj[key] = n + by;
                            changed = true;
                        }
                    }
                    else if (OrderListMembers.Contains(key) && child is JsonArray list)
                    {
                        changed |= ShiftNumbers(list, at, by);
                    }
                    else if (OrderKeyedMembers.Contains(key) && child is JsonObject keyed)
                    {
                        foreach ((string orderKey, JsonNode? value) in keyed.ToList())
                        {
                            if (int.TryParse(orderKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out int order) && order >= at)
                            {
                                keyed.Remove(orderKey);
                                keyed[(order + by).ToString(CultureInfo.InvariantCulture)] = value;
                                changed = true;
                            }
                        }
                    }
                    else if (child is not null)
                    {
                        changed |= ShiftNode(child, at, by);
                    }
                }

                break;
            case JsonArray arr:
                foreach (JsonNode? item in arr)
                {
                    if (item is not null)
                        changed |= ShiftNode(item, at, by);
                }

                break;
        }

        return changed;
    }
}
