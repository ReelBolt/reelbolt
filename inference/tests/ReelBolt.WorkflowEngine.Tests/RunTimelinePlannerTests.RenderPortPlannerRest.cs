#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Tests.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly VideoAnalysisMusicBeat RenderPortBeatGrid =
        new(120, 0.5, 2.0, 0, 0, 60, DropSec: null, OutroSec: null, Confidence: 0.9, Tempo: "medium");

    private static List<(double Start, double End)> KeptSourceSpans(PlanToRenderRun run) =>
        [.. VideoClips(run).Select(c => (Math.Round(FrameSec(run, c.SourceIn), 3), Math.Round(FrameSec(run, c.SourceIn + c.RecordOut - c.RecordIn), 3)))];

    private static double ProgramSec(PlanToRenderRun run) =>
        FrameSec(run, VideoClips(run).Max(c => c.RecordOut) - VideoClips(run).Min(c => c.RecordIn));

    private static void AssertPlannedAndRendered(PlanToRenderRun run)
    {
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + " " + run.Diagnostics);
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
    }

    private static Task<PlanToRenderRun> RenderBeatSyncAsync(
        VideoBeatSync mode, VideoAnalysisMusicBeat? measured, Func<RunTimelineStepConfig, RunTimelineStepConfig>? configure = null,
        double[]? shotLengths = null, (string Id, double Start, double End)[]? words = null, bool music = true)
    {
        double at = 0;
        (string, double, double)[] shots = [.. (shotLengths ?? [2.5, 1.0, 3.0, 1.0, 3.5]).Select((len, i) => ($"s{i}", at, at += len))];
        VideoAnalysisArtifact artifact = BuildArtifact(shots: shots, words: words, offeredIds: [.. shots.Select(s => s.Item1)]);
        if (measured is not null) artifact = artifact with { Music = new VideoAnalysisMusicTrack(MusicProjectFileId, "music.mp3", measured) };
        artifact = WithMusicRegisteredAsProjectFile(artifact);
        string decision = BuildDecisionJson(("s0", "s0", "a"), ("s2", "s2", "b"), ("s4", "s4", "c"));
        Func<RunTimelineStepConfig, RunTimelineStepConfig> config = cfg =>
            (configure?.Invoke(cfg) ?? cfg) with { BeatSync = mode, EnableMusic = music, PrePaddingMs = 0, PostPaddingMs = 0 };
        StepExecutionContext context = CreateMusicContext(artifact, decision, out Mock<IProjectFileWorkspace> workspace, config);
        return RenderPortAsync(artifact, context, workspace);
    }

    [Fact]
    public async Task Render_port_cuts_land_on_the_bars_and_the_drop_of_the_measured_track()
    {
        // Given three kept shots and a measured track with a drop at 4 s
        VideoAnalysisMusicBeat withDrop = RenderPortBeatGrid with { DropSec = 4.0, OutroSec = 40 };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderBeatSyncAsync(VideoBeatSync.Bar, withDrop);

        // Then each kept span loses only its tail
        AssertPlannedAndRendered(run);
        KeptSourceSpans(run).Should().Equal((0.0, 2.0), (3.5, 5.5), (7.5, 9.5));
        ProgramSec(run).Should().BeApproximately(6.0, 1e-6);
    }

    [Fact]
    public async Task Render_port_without_music_nothing_moves()
    {
        // Given beat sync asked for with music off
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderBeatSyncAsync(VideoBeatSync.Beat, null, music: false);

        // Then the kept shots play whole
        AssertPlannedAndRendered(run);
        run.PlanOutput.GetProperty("beatSync").GetProperty("reason").GetString().Should().Be("music_not_enabled");
        KeptSourceSpans(run).Should().Equal((0.0, 2.5), (3.5, 6.5), (7.5, 11.0));
    }

    [Fact]
    public async Task Render_port_a_target_length_survives_cutting_to_the_beat()
    {
        // Given 9 s of kept shots asked for in 7 s on a beat grid
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderBeatSyncAsync(VideoBeatSync.Beat, RenderPortBeatGrid, cfg => cfg with { TargetDurationSec = 7 });

        // Then the film is 7 s and every span stays in its footage
        AssertPlannedAndRendered(run);
        KeptSourceSpans(run).Should().Equal((0.0, 1.5), (3.5, 5.5), (7.5, 11.0));
        ProgramSec(run).Should().BeApproximately(7.0, 1e-6);
    }

    [Fact]
    public async Task Render_port_a_cut_snapped_to_the_beat_stays_on_the_beat_through_speech_safe_cuts()
    {
        // Given a word across the snapped first cut at 2.5 s
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderBeatSyncAsync(
            VideoBeatSync.Beat, RenderPortBeatGrid, shotLengths: [2.7, 1.0, 3.0, 1.0, 3.5], words: [("w0", 2.3, 2.9)]);

        // Then the first clip still ends on the beat
        AssertPlannedAndRendered(run);
        KeptSourceSpans(run)[0].Should().Be((0.0, 2.5));
    }

    [Fact]
    public async Task Render_port_program_fades_reach_the_run_timeline_and_the_render()
    {
        // Given a plan with program fades on picture and sound
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, BuildDecisionJson(("s0", "s0", "keep")), cfg => cfg with
        {
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ProgramFadeInMs = 500,
            ProgramFadeOutMs = 1250,
            ProgramAudioFadeInMs = 300,
            ProgramAudioFadeOutMs = 750
        });

        // Then the timeline carries the fades and the plan keeps them
        AssertPlannedAndRendered(run);
        ProgramFades? fades = run.Document!.Settings.Program?.Fades;
        fades.Should().NotBeNull(run.Diagnostics);
        (fades!.VideoInMs, fades.VideoOutMs, fades.AudioInMs, fades.AudioOutMs).Should().Be((500d, 1250d, 300d, 750d));
        RunTimelineProgramPlan.IsMissing(run.Plan.Output).Should().BeFalse();
        run.FilterGraph.Should().Contain("fade=");
    }

    [Fact]
    public async Task Render_port_one_clip_per_resolved_span_with_the_blend_on_the_edge_of_the_two_clips()
    {
        // Given keeps s0 and s1 that coalesce, then s3 blended in
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 5.0), ("s1", 5.0, 10.0), ("s2", 10.0, 15.0), ("s3", 15.0, 20.0)], offeredIds: ["s0", "s1", "s2", "s3"]);
        string decision = JsonSerializer.Serialize(new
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

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await PlanAndRenderPortAsync(artifact, decision, cfg => cfg with { PrePaddingMs = 0, PostPaddingMs = 0, TransitionPolicy = VideoTransitionPolicy.Editor });

        // Then two clips, one blend, and the plan keeps both spans
        AssertPlannedAndRendered(run);
        Track video = run.Document!.Tracks.Single(t => t.Kind == TrackKind.Video);
        video.Items.OfType<MediaClip>().Should().HaveCount(2);
        video.Items.OfType<Transition>().Should().ContainSingle();
        IReadOnlyList<AnchorResolvedSpan>? kept = RunTimelineResolvedSpans.Read(run.Plan.Output);
        kept.Should().NotBeNull();
        kept!.Select(s => (s.Id, s.Kind, s.SourceStartSec, s.SourceEndSec)).Should().Equal(("rs0", "footage", 0.0, 10.0), ("rs1", "footage", 15.0, 20.0));
        kept[0].OriginIds.Should().Equal("s0", "s1");
    }

    private static Task<PlanToRenderRun> RenderPinnedPlanAsync(string assetKey, StepType planStepType)
    {
        VideoAnalysisArtifact artifact = BuildArtifact(shots: [("s0", 0.0, 10.0)], offeredIds: ["s0"]);
        artifact = WithSourceFile(artifact with { InsertRegions = [BuildInsertTrack()], OfferedInsertRegionIds = ["r0"] });
        StepExecutionContext context = CreateGraphicsContext(
            artifact, BuildDecisionJson(("s0", "s0", "keep")), BuildInsertsPlanJson("r0", assetKey), out Mock<IProjectFileWorkspace> workspace,
            cfg => cfg with { EnableGraphics = false, EnableInserts = true, PrePaddingMs = 0, PostPaddingMs = 0 });
        context.AllSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = planStepType });
        workspace.Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        MockAssetDownload(workspace, assetKey);
        return RenderWithStoredObjectsRegisteredAsync(artifact, context, workspace);
    }

    private static async Task<PlanToRenderRun> RenderWithStoredObjectsRegisteredAsync(
        VideoAnalysisArtifact artifact, StepExecutionContext context, Mock<IProjectFileWorkspace> workspace)
    {
        using PlanToRenderHarness harness = new();
        return await harness.RunAsync(artifact, context, workspace, scopes =>
        {
            RunTimelinePlanner planner = CreateExecutor(workspace, scopeFactory: scopes);
            RegisterStoredObjectsInTheRunDatabase(workspace, scopes);
            return planner;
        });
    }

    private static List<InsertClip> InsertClips(PlanToRenderRun run) => [.. run.Document!.Tracks.SelectMany(t => t.Items).OfType<InsertClip>()];

    [Fact]
    public async Task Render_port_a_PinInsert_plan_composites_an_earlier_runs_render_as_is()
    {
        // Given a PinInsert plan naming an earlier run's render
        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPinnedPlanAsync(PriorRenderKey("author-render.mp4"), StepType.PinInsert);

        // Then the pinned insert is applied and placed on the timeline
        AssertPlannedAndRendered(run);
        JsonElement inserts = run.PlanOutput.GetProperty("inserts");
        inserts.GetProperty("applied").GetBoolean().Should().BeTrue();
        inserts.GetProperty("appliedInserts")[0].GetProperty("contentOrigin").GetString().Should().Be("pinned");
        InsertClips(run).Should().ContainSingle(run.Diagnostics);
    }

    [Fact]
    public async Task Render_port_a_model_written_plan_naming_the_same_key_never_reads_the_other_run()
    {
        // Given an agent plan naming another run's render
        string key = PriorRenderKey("author-render.mp4");

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPinnedPlanAsync(key, StepType.Agent);

        // Then no insert on the timeline plays that object
        AssertPlannedAndRendered(run);
        run.FfmpegCalls.SelectMany(a => a).Should().NotContain(a => a.Contains("author-render", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("other-project")]
    [InlineData("traversal")]
    [InlineData("not-media")]
    public async Task Render_port_a_PinInsert_plan_key_outside_the_project_or_not_media_is_dropped(string variant)
    {
        // Given a PinInsert plan with a key it may not use
        string key = variant switch
        {
            "other-project" => $"projects/{Guid.NewGuid()}/outputFiles/{Guid.NewGuid():D}/x.mp4",
            "traversal" => $"projects/{ProjectId}/outputFiles/../../other/x.mp4",
            _ => PriorRenderKey("narration.mp3")
        };

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderPinnedPlanAsync(key, StepType.PinInsert);

        // Then the insert is dropped and nothing places it
        AssertPlannedAndRendered(run);
        run.PlanOutput.GetProperty("inserts").GetProperty("droppedInserts")[0].GetProperty("reason").GetString().Should().Be("invalid_asset_storage_key");
        InsertClips(run).Should().BeEmpty();
    }

    private static Task<PlanToRenderRun> RenderTalkingHeadAsync(SyntheticTalkingHead head, Func<RunTimelineStepConfig, RunTimelineStepConfig> configure)
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [.. head.Shots], segments: [.. head.Words],
            offeredIds: [.. head.Shots.Select(s => s.Id).Concat(head.Words.Select(w => w.Id))], durationSec: head.DurationSec);
        string decision = BuildDecisionJson([.. head.KeptRanges.Select(r => ($"s{r.FirstShot}", $"s{r.LastShot}", "keep"))]);
        return PlanAndRenderPortAsync(artifact, decision, cfg => configure(cfg with { PrePaddingMs = 0, PostPaddingMs = 0 }));
    }

    private static int RenderedCutsInsideWords(PlanToRenderRun run, SyntheticTalkingHead head) =>
        FootageEditQuality.CutsInsideWords(KeptSourceSpans(run), head.Words.Select(w => (w.Start, w.End)).ToList());

    [Fact]
    public async Task Render_port_the_plan_cuts_no_word_when_snapping_is_on_and_reports_it()
    {
        // Given the synthetic talking head, snapping on and off
        SyntheticTalkingHead head = new();

        // When each plan is rendered from its run timeline
        PlanToRenderRun on = await RenderTalkingHeadAsync(head, cfg => cfg with { SnapCutsToSpeech = true });
        PlanToRenderRun off = await RenderTalkingHeadAsync(head, cfg => cfg with { SnapCutsToSpeech = false });

        // Then only the snapped film has no cut inside a word
        AssertPlannedAndRendered(on);
        AssertPlannedAndRendered(off);
        RenderedCutsInsideWords(off, head).Should().BeGreaterThan(0);
        off.PlanOutput.TryGetProperty("speechSafeCuts", out _).Should().BeFalse();
        JsonElement node = on.PlanOutput.GetProperty("speechSafeCuts");
        node.GetProperty("cutsInsideWords").GetInt32().Should().Be(0);
        node.GetProperty("cutsInsideWordsBefore").GetInt32().Should().BeGreaterThan(0);
        node.GetProperty("adjustedBoundaries").GetInt32().Should().BeGreaterThan(0);
        RenderedCutsInsideWords(on, head).Should().Be(0);
    }

    [Fact]
    public async Task Render_port_a_word_timed_plan_fits_the_target_at_unit_ends_and_reports_it()
    {
        // Given the talking head asked for 60 percent of its kept length
        SyntheticTalkingHead head = new();
        double target = Math.Floor(head.KeptSpans.Sum(s => s.End - s.Start) * 0.6);

        // When the plan is rendered from its run timeline
        PlanToRenderRun run = await RenderTalkingHeadAsync(head, cfg => cfg with { SnapCutsToSpeech = true, TargetDurationSec = (int)target });

        // Then the fit is reported and no rendered cut is inside a word
        AssertPlannedAndRendered(run);
        JsonElement fitted = run.PlanOutput.GetProperty("length").GetProperty("fitted");
        JsonElement atUnits = fitted.GetProperty("atUnits");
        atUnits.GetProperty("overrunCapSec").GetDouble().Should().BeApproximately(UnitLengthFit.OverrunCapSec(target), 1e-3);
        atUnits.GetProperty("spans").EnumerateArray().Should().NotBeEmpty();
        atUnits.GetProperty("spans").EnumerateArray().Select(s => s.GetProperty("reason").GetString()).Should().OnlyContain(r => !string.IsNullOrEmpty(r));
        fitted.GetProperty("overrunSec").GetDouble().Should().BeLessThanOrEqualTo(UnitLengthFit.OverrunCapSec(target) + 1e-3);
        RenderedCutsInsideWords(run, head).Should().Be(0);
        run.PlanOutput.GetProperty("speechSafeCuts").TryGetProperty("edgesInsideSpeech", out _).Should().BeFalse();
        ProgramSec(run).Should().BeLessThanOrEqualTo(target + UnitLengthFit.OverrunCapSec(target) + 1e-3);
    }
}
