using System;
using System.Collections.Generic;
using System.Linq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The promo timeline edition renders the run timeline the promo's shadow folds to: a recorded run's one film item must fold into
/// a document with the composition render placed as one clip on the main video track, and the document must pass the same
/// validation the render step runs before it builds any ffmpeg argument.
/// </summary>
public class TimelineRenderPromoEditionTests
{
    private static readonly Guid FilmResult = Guid.NewGuid();

    private sealed class FilmAnchors(string id, AnchorAsset asset) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;

        public AnchorSpan? Resolve(string anchor) => null;

        public AnchorAsset? SourceAsset(int sourceIndex) => null;

        public AnchorAsset? Asset(string anchor) => anchor == id ? asset : null;

        public IReadOnlyList<AnchorAsset> KnownAssets => [asset];
    }

    [Theory]
    [InlineData(TimelineRenderEditions.PromoKey, "lean-context-promo")]
    [InlineData(TimelineRenderEditions.QuickWinPromoKey, "quick-win-promo")]
    [InlineData(TimelineRenderEditions.QuickWinPromoDsKey, "quick-win-promo-ds")]
    [InlineData(TimelineRenderEditions.QuickWinPromoPlatesKey, "quick-win-promo-plates")]
    [InlineData(TimelineRenderEditions.QuickWinPromoPlatesDsKey, "quick-win-promo-plates-ds")]
    public void The_film_item_of_a_recorded_promo_run_folds_to_one_clip_the_render_step_would_accept(string editionKey, string baseKey)
    {
        // The edition is the base's own steps plus one render of the run timeline, with no compile of its own to encode.
        WorkflowTemplateDefinition edition = WorkflowTemplateCatalog.GetEditionByKey(editionKey)!;
        WorkflowTemplateDefinition source = WorkflowTemplateCatalog.GetByKey(baseKey)!;
        Assert.Equal(source.Steps.Count + 1, edition.Steps.Count);
        Assert.Equal(StepType.TimelineRender, edition.Steps[^1].StepType);
        Assert.DoesNotContain(edition.Steps, s => s.StepType == StepType.VideoCompile);
        // The one film is the author's render: the film window of the review starts at the author, after any generated plates.
        int authorOrder = edition.Steps.ToList().FindIndex(s => s.AgentType == AgentType.AuthorAgent) + 1;
        int review = edition.Steps.ToList().FindIndex(s => s.StepType == StepType.ReviewLoop);
        Assert.Equal(authorOrder, edition.Steps[review].LoopTargetStepOrder);
        Assert.All(edition.Steps.Select((s, i) => (s, order: i + 1)).Where(x => x.s.StepType == StepType.VideoGenerate), x => Assert.True(x.order < authorOrder));
        Assert.Single(edition.Steps, s => s.AgentType == AgentType.AuthorAgent);
        Assert.Empty(System.Text.Json.JsonSerializer.Deserialize<TimelineRenderStepConfig>(edition.Steps[^1].TimelineRenderConfigJson!, ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.ConfigJsonOptions)!.Validate());

        Guid project = Guid.NewGuid();
        Guid author = Guid.NewGuid();
        string render = FilmResult.ToString("D");
        AnchorAsset film = new(new AssetRef(AssetRefKind.StepResult, null, FilmResult), 11.5);
        EditTimeline seed = new(
            Guid.NewGuid(), project, "Run timeline",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), [], []);
        TimelineAction placeFilm = new(
            TimelineActionKind.PlaceFilm, TimelineLane.Composition, [render, "sc1", "sc2"],
            new Dictionary<string, string> { ["span"] = "all" }, "", "the single composition render", "Author", author);
        TimelineBatch batch = new(
            Guid.NewGuid(), seed.Id, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, [placeFilm]);

        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), new FilmAnchors(render, film)).Fold(seed, [batch]);

        Assert.Empty(folded.Dropped);
        Track main = Assert.Single(folded.Document.Tracks, t => t.Name == TimelineFold.VideoTrack);
        MediaClip clip = Assert.IsType<MediaClip>(Assert.Single(main.Items));
        Assert.Equal(AssetRefKind.StepResult, clip.AssetRef.Kind);
        Assert.Equal(FilmResult, clip.AssetRef.StepResultId);
        Assert.Equal(0, clip.RecordIn);
        Assert.Equal(345, clip.RecordOut);

        ValidationResult v = EditTimelineValidator.Validate(folded.Document, new EditTimelineValidationContext(
            project,
            new Dictionary<AssetRef, long> { [film.Ref] = 345 },
            new Dictionary<Guid, Guid>(),
            new Dictionary<Guid, Guid> { [FilmResult] = project }));
        Assert.Empty(v.Violations);

        // A film rendered in another project is refused by the same validation the render step runs.
        ValidationResult foreign = EditTimelineValidator.Validate(folded.Document, new EditTimelineValidationContext(
            project,
            new Dictionary<AssetRef, long> { [film.Ref] = 345 },
            new Dictionary<Guid, Guid>(),
            new Dictionary<Guid, Guid> { [FilmResult] = Guid.NewGuid() }));
        Assert.NotEmpty(foreign.Violations);
    }
}
