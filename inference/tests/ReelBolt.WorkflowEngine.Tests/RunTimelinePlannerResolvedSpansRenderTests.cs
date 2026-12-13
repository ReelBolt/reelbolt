#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static VideoAnalysisArtifact ResolvedSpansArtifact() =>
        MultiSourceArtifact([("s0", 0.0, 5.0), ("s1", 5.0, 10.0), ("s2", 10.0, 15.0), ("s3", 15.0, 20.0)], 20);

    private static string ResolvedSpansDecision() => JsonSerializer.Serialize(new
    {
        keep = new object[]
        {
            new { fromId = "s0", toId = "s0", reason = "a" },
            new { fromId = "s1", toId = "s1", reason = "b", transition = "Fade", transitionSpeed = "Normal" },
            new { fromId = "s3", toId = "s3", reason = "c", transition = "Fade", transitionSpeed = "Normal" }
        },
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private static async Task<PlanToRenderRun> ResolvedSpansPlanAndRenderAsync()
    {
        VideoAnalysisArtifact artifact = ResolvedSpansArtifact();
        StepExecutionContext context = CreateContext(artifact, ResolvedSpansDecision(), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, TransitionPolicy = VideoTransitionPolicy.Editor });
        using PlanToRenderHarness harness = new() { ArgvProbe = new(20, 30, 1, MultiSourceFilmMedia.Width, MultiSourceFilmMedia.Height, "h264", "aac", 48000) };
        return await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(workspace, scopeFactory: scopes, configureToolRunner: AnswerWithTheRealFilterList);
            RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();
            return planner;
        });
    }

    private static TimelineFoldResult ResolvedSpansRefold(EditTimeline committed, string planOutput, bool keepSpans)
    {
        IReadOnlyList<AnchorResolvedSpan>? spans = RunTimelineResolvedSpans.Read(planOutput);
        FootageAnchors anchors = new(ResolvedSpansArtifact());
        FootageAnchorsPart.ApplyKept(anchors, null, null, RunTimelineProgramPlan.Read(planOutput), null, keepSpans ? spans : null);
        VideoEditDecisionOutput decision = JsonSerializer.Deserialize<VideoEditDecisionOutput>(ResolvedSpansDecision(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TranslatorAuthor author = new(Guid.NewGuid());
        TranslationResult cut = CutTranslator.Translate(author, decision, null, spans);
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, cut.Actions);
        EditTimeline seed = committed with { Tracks = [.. committed.Tracks.Select(t => t with { Items = [] })] };
        return new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
    }

    private static IEnumerable<(long, long, long)> ResolvedSpansClips(EditTimeline document) =>
        document.Tracks.Single(t => t.Kind == TrackKind.Video).Items.OfType<MediaClip>().OrderBy(c => c.RecordIn).Select(c => (c.SourceIn, c.RecordIn, c.RecordOut));

    [FfmpegToolsFact]
    public async Task Plan_to_render_lays_one_clip_per_resolved_span_with_the_blend_on_their_edge_and_a_refold_matches()
    {
        // Given s0 and s1 kept with a fade between, then s3
        // When the plan is rendered
        PlanToRenderRun run = await ResolvedSpansPlanAndRenderAsync();

        // Then two clips meet at one blend the render plays
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        Track video = run.Document!.Tracks.Single(t => t.Kind == TrackKind.Video);
        video.Items.OfType<MediaClip>().Should().HaveCount(2, "s0 and s1 coalesce into one span, then s3");
        video.Items.OfType<Transition>().Should().ContainSingle("the one blend");
        run.FfmpegCalls.Should().Contain(a => a.Any(x => x.Contains("xfade=")), "the render plays the blend as an xfade");

        IReadOnlyList<AnchorResolvedSpan>? kept = RunTimelineResolvedSpans.Read(run.Plan.Output);
        kept.Should().NotBeNull("the plan keeps its resolved spans in its output");
        kept!.Select(s => (s.Id, s.Kind, s.SourceStartSec, s.SourceEndSec)).Should().Equal(("rs0", "footage", 0.0, 10.0), ("rs1", "footage", 15.0, 20.0));
        kept[0].OriginIds.Should().Equal("s0", "s1");
        run.StoredAnchors!.ResolvedSpans.Should().BeEquivalentTo(kept, "the run's resolver hands the stored spans to later refolds");

        TimelineFoldResult refold = ResolvedSpansRefold(run.Document, run.Plan.Output, keepSpans: true);
        refold.Dropped.Should().BeEmpty();
        ResolvedSpansClips(refold.Document).Should().Equal(ResolvedSpansClips(run.Document));
        refold.Document.Tracks.Single(t => t.Kind == TrackKind.Video).Items.OfType<Transition>().Should().ContainSingle();
    }

    [FfmpegToolsFact]
    public async Task Plan_to_render_a_refold_without_the_kept_spans_cannot_place_the_cut_and_says_so()
    {
        // Given a rendered plan
        PlanToRenderRun run = await ResolvedSpansPlanAndRenderAsync();
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output);

        // When it is refolded without the kept spans
        TimelineFoldResult refold = ResolvedSpansRefold(run.Document!, run.Plan.Output, keepSpans: false);

        // Then every cut action is dropped as cut away
        refold.Dropped.Should().NotBeEmpty("the spans the cut is laid from are not handed over");
        refold.Dropped.Select(d => d.Reason).Should().OnlyContain(r => r == TimelineDropReason.AnchorCutAway);
    }
}
