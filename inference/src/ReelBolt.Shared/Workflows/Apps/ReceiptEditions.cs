using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// The opt-in receipt editions (docs/design/shared-project-engine.md, build phases, phase 1): the same recipes with their agents
/// reading by receipt and tool instead of from a concatenated view, kept for measuring what that changes. They are
/// <see cref="WorkflowTemplateDefinition.Hidden"/> (never in the gallery or a list) and have NO <c>SupersededBy</c>, so creating
/// from their key creates exactly them. Each differs from its base only in the members this class sets: the key, name,
/// description, and either the view mode of every VideoAnalyze step (<c>viewMode: Receipt</c>) or the context mode of the later
/// agents (<c>SelectedPriorStepsReceipts</c> in place of <c>SelectedPriorSteps</c>, the same step lists). The base templates and
/// their pinned hashes are untouched.
/// </summary>
public static class ReceiptEditions
{
    /// <summary>The suffix of an edition's key.</summary>
    public const string Suffix = "-receipt";

    /// <summary>"edit-my-video" with every VideoAnalyze step in Receipt view mode.</summary>
    public const string EditMyVideoKey = VideoAppTemplates.EditMyVideoKey + Suffix;

    /// <summary>"video-sound-effects" with every VideoAnalyze step in Receipt view mode.</summary>
    public const string SoundEffectsKey = WorkflowTemplateCatalog.SoundEffectsTemplateKey + Suffix;

    /// <summary>"lean-context-promo" with its later agents on the receipts context mode.</summary>
    public const string LeanContextPromoKey = "lean-context-promo" + Suffix;

    /// <summary>The keys of the editions, in order.</summary>
    public static readonly IReadOnlyList<string> Keys = [EditMyVideoKey, SoundEffectsKey, LeanContextPromoKey];

    /// <summary>The editions of the templates in <paramref name="served"/> (the catalog's served list so far).</summary>
    /// <summary>The key of the template a receipt edition is made from, or null when <paramref name="key"/> is no receipt edition.</summary>
    public static string? BaseKeyOf(string key) =>
        Keys.Contains(key, StringComparer.OrdinalIgnoreCase) ? key[..^Suffix.Length] : null;

    internal static IReadOnlyList<WorkflowTemplateDefinition> Build(IReadOnlyList<WorkflowTemplateDefinition> served) =>
    [
        Footage(served.First(t => t.Key == VideoAppTemplates.EditMyVideoKey), EditMyVideoKey),
        Footage(served.First(t => t.Key == WorkflowTemplateCatalog.SoundEffectsTemplateKey), SoundEffectsKey),
        Promo(served.First(t => t.Key == "lean-context-promo"), LeanContextPromoKey),
    ];

    private static WorkflowTemplateDefinition Edition(WorkflowTemplateDefinition source, string key, IReadOnlyList<WorkflowTemplateStepDefinition> steps, string how) =>
        source with
        {
            Key = key,
            Name = source.Name + " (receipts)",
            Description = source.Description + " Measurement edition: " + how + " Not listed.",
            Hidden = true,
            SupersededBy = null,
            AutoCreateOnProject = false,
            Steps = steps
        };

    private static WorkflowTemplateDefinition Footage(WorkflowTemplateDefinition source, string key) =>
        Edition(source, key, [.. source.Steps.Select(step => step.StepType == StepType.VideoAnalyze ? WithReceiptView(step) : step)],
            "every video analysis hands the agents a receipt and they read it with tools.");

    private static WorkflowTemplateStepDefinition WithReceiptView(WorkflowTemplateStepDefinition step)
    {
        JsonObject config = JsonNode.Parse(step.VideoAnalyzeConfigJson ?? "{}")!.AsObject();
        config["viewMode"] = nameof(VideoViewMode.Receipt);
        return step with { VideoAnalyzeConfigJson = config.ToJsonString() };
    }

    private static WorkflowTemplateDefinition Promo(WorkflowTemplateDefinition source, string key) =>
        Edition(source, key,
            [.. source.Steps.Select(step => step.AgentInputContextMode == AgentInputContextMode.SelectedPriorSteps
                ? step with { AgentInputContextMode = AgentInputContextMode.SelectedPriorStepsReceipts }
                : step)],
            "the later agents get receipts of the same earlier steps and read them with a tool.");
}
