using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>
/// The internal timeline-render steps of the new engine (<see cref="NewEngine"/>) (docs/design/shared-project-engine.md, "Rendering and the gap to close" and build
/// phase 4): the same recipes whose film is a <see cref="StepType.TimelineRender"/> of the run timeline instead of the
/// compile's own render. They are <see cref="WorkflowTemplateDefinition.Hidden"/> and never listed or creatable by key; they have NO <c>SupersededBy</c>. Each keeps its VideoCompile step, now with <c>shadowTimeline</c> and <c>shadowOnly</c> on so
/// the compile's decisions are folded onto the run timeline without a second encode, and appends one TimelineRender step (<c>useRunTimeline</c>) whose
/// file is the film. The bases and
/// their pinned hashes are untouched.
/// </summary>
public static class TimelineRenderEditions
{
    /// <summary>The suffix of an edition's key.</summary>
    public const string Suffix = "-timeline";

    /// <summary>
    /// The key <see cref="NewEngine.Assess"/> gives a recipe with no matching edition whose film it makes from each compile's own config
    /// (docs/design/shared-project-engine.md, "Any recipe with a film step"): not a catalog edition, so <see cref="WorkflowTemplateCatalog.GetEditionByKey"/>
    /// never resolves it, and callers that treat a non-null edition key as "convertible" read it as they read any edition.
    /// </summary>
    public const string CustomFilmKey = "custom-film";

    /// <summary>"video-sound-effects" whose film is the run timeline's render.</summary>
    public const string SoundEffectsKey = WorkflowTemplateCatalog.SoundEffectsTemplateKey + Suffix;

    /// <summary>"video-subtitles" whose film is the run timeline's render.</summary>
    public const string SubtitlesKey = WorkflowTemplateCatalog.SubtitlesTemplateKey + Suffix;

    /// <summary>"lean-context-promo" whose film is a render of the run timeline (one film item: the composition render).</summary>
    public const string PromoKey = "lean-context-promo" + Suffix;

    /// <summary>"quick-win-promo" whose film is a render of the run timeline (one film item: the composition render).</summary>
    public const string QuickWinPromoKey = WorkflowTemplateCatalog.StarterTemplateKey + Suffix;

    /// <summary>"quick-win-promo-ds" whose film is a render of the run timeline (one film item: the composition render).</summary>
    public const string QuickWinPromoDsKey = WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey + Suffix;

    /// <summary>"quick-win-promo-plates" whose film is a render of the run timeline; the generated plates are inside the author's one film.</summary>
    public const string QuickWinPromoPlatesKey = "quick-win-promo-plates" + Suffix;

    /// <summary>"quick-win-promo-plates-ds" whose film is a render of the run timeline; the generated plates are inside the author's one film.</summary>
    public const string QuickWinPromoPlatesDsKey = WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey + Suffix;

    /// <summary>The keys of the editions.</summary>
    public static readonly IReadOnlyList<string> Keys =
        [SoundEffectsKey, SubtitlesKey, PromoKey, QuickWinPromoKey, QuickWinPromoDsKey, QuickWinPromoPlatesKey, QuickWinPromoPlatesDsKey, VideoAppTemplates.EditMyVideoTimelineKey, VideoAppTemplates.LanguagesTimelineKey, VideoAppTemplates.EffectsOnAClipTimelineKey];

    /// <summary>The render step's config: the run timeline, the plain delivery file; the format and the captions are bindable.</summary>
    internal const string DefaultRenderConfigJson = $$"""{"version":1,"{{RunTimelineConfigKeys.UseRunTimeline}}":true,"outputFileName":"film.mp4"}""";

    /// <summary>The subtitles edition also writes the SRT and VTT sidecars its base delivers.</summary>
    private const string SubtitlesRenderConfigJson = $$"""{"version":1,"{{RunTimelineConfigKeys.UseRunTimeline}}":true,"outputFileName":"film.mp4","captions":"Both"}""";

    /// <summary>The editions of the templates in <paramref name="served"/> (the catalog's served list so far).</summary>
    internal static IReadOnlyList<WorkflowTemplateDefinition> Build(IReadOnlyList<WorkflowTemplateDefinition> served) =>
    [
        Edition(served.First(t => t.Key == WorkflowTemplateCatalog.SoundEffectsTemplateKey), SoundEffectsKey, DefaultRenderConfigJson),
        Edition(served.First(t => t.Key == WorkflowTemplateCatalog.SubtitlesTemplateKey), SubtitlesKey, SubtitlesRenderConfigJson),
        Promo(served.First(t => t.Key == "lean-context-promo"), PromoKey),
        Promo(served.First(t => t.Key == WorkflowTemplateCatalog.StarterTemplateKey), QuickWinPromoKey),
        Promo(served.First(t => t.Key == WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey), QuickWinPromoDsKey),
        Promo(served.First(t => t.Key == "quick-win-promo-plates"), QuickWinPromoPlatesKey),
        Promo(served.First(t => t.Key == WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey), QuickWinPromoPlatesDsKey),
        .. VideoAppTemplates.BuildTimelineEditions(),
    ];

    /// <summary>
    /// The promo: its steps unchanged, then the render of the run timeline after the review. The promo's shadow (script, direction, voice and
    /// the one film item of the composition render) is written when the review ends the chain; the fold turns the film item into one clip.
    /// </summary>
    private static WorkflowTemplateDefinition Promo(WorkflowTemplateDefinition source, string key) =>
        Edition(source, key, DefaultRenderConfigJson, shadowCompiles: false);

    private static WorkflowTemplateDefinition Edition(WorkflowTemplateDefinition source, string key, string renderConfigJson, bool shadowCompiles = true) =>
        source with
        {
            Key = key,
            Name = source.Name + " (timeline render)",
            Description = source.Description + " Timeline edition: the film is a render of the run timeline. Not listed.",
            Hidden = true,
            SupersededBy = null,
            AutoCreateOnProject = false,
            Steps =
            [
                .. source.Steps.Select(step => shadowCompiles && step.StepType == StepType.VideoCompile ? WithShadow(step) : step),
                new(AgentType.VideoTransform, "Render the film from the run timeline", StepType.TimelineRender, TimelineRenderConfigJson: renderConfigJson)
            ]
        };

    private static WorkflowTemplateStepDefinition WithShadow(WorkflowTemplateStepDefinition step)
    {
        JsonObject config = JsonNode.Parse(step.VideoCompileConfigJson ?? "{}")!.AsObject();
        config["shadowTimeline"] = true;
        config["shadowOnly"] = true;
        return step with { VideoCompileConfigJson = config.ToJsonString() };
    }
}
