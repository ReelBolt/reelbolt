#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static readonly Guid CutPlanningMusic = Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc");

    /// <summary>One cut-planning member set away from its default, with the run it needs.</summary>
    public sealed record CutPlanningCase(
        string Member, Func<RunTimelineStepConfig, RunTimelineStepConfig> Config, string[] Keeps, bool ShortMiddle = false,
        string? Order = null, bool Music = false, (int Order, string Name, string Output, StepType Type)? Extra = null,
        double MaxOverlapSec = 0, bool Graded = false)
    {
        public override string ToString() => Member;
    }

    private static (string, double, double)[] CutPlanningShots(bool shortMiddle) => shortMiddle
        ? [("s0", 0.0, 2.0), ("s1", 2.5, 2.8), ("s2", 3.3, 6.0)]
        : [("s0", 0.0, 2.0), ("s1", 2.5, 4.0), ("s2", 4.5, 6.0)];

    private static string CutPlanningDecision(string[] keeps, string? order)
    {
        JsonObject json = new()
        {
            ["keep"] = new JsonArray([.. keeps.Select(id => (JsonNode)new JsonObject { ["fromId"] = id, ["toId"] = id, ["reason"] = "keep", ["transition"] = "" })]),
            ["editRationale"] = "test",
            ["suggestedTitle"] = "Test"
        };
        if (order is not null) json["order"] = order;
        return json.ToJsonString();
    }

    private static async Task<(MultiSourceFilm Film, VideoAnalysisArtifact Artifact)> CutPlanningRunAsync(MultiSourceFilmMedia.Work work, CutPlanningCase c)
    {
        string source = MultiSourceFilmMedia.BlockFilm(work.File("source.mp4"), 3, 2.0);
        Dictionary<Guid, string> files = new() { [MultiSourceFilmFile] = source };
        VideoAnalysisArtifact artifact = MultiSourceArtifact(CutPlanningShots(c.ShortMiddle), 6);
        if (c.Music)
        {
            string music = work.File("music.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=10,volume=0.25,pan=stereo|c0=c0|c1=0.6*c0", "-c:a", "pcm_s16le", "-y", music]);
            files[CutPlanningMusic] = music;
            artifact = artifact with { Music = new VideoAnalysisMusicTrack(CutPlanningMusic, "music.wav", new VideoAnalysisMusicBeat(120, 0.5, 2.0, 0, 0, 10, null, null, 1, "medium")) };
        }

        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(work, artifact, CutPlanningDecision(c.Keeps, c.Order), files,
            cfg => c.Config(cfg with { PrePaddingMs = 0, PostPaddingMs = 0, RegisterProjectFile = false }),
            arrange: context =>
            {
                if (c.Extra is not { } extra) return;
                List<StepOutputHistoryEntry> history = (List<StepOutputHistoryEntry>)context.StepOutputHistory;
                history.Insert(history.Count - 1, new StepOutputHistoryEntry(extra.Order, extra.Name, extra.Output));
                context.AllSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = extra.Order, StepType = extra.Type });
            });
        return (film, artifact);
    }

    private static double CutPlanningOutputEnd(AnchorResolvedSpan s) =>
        s.OutputEndSec > 0 ? s.OutputEndSec : s.OutputStartSec + (s.SourceEndSec - s.SourceStartSec) / (s.Speed > 0 ? s.Speed : 1);

    private static void CutPlanningStretchesMatch(PlanToRenderRun run, double maxOverlapSec)
    {
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(run.Plan.Output) ?? [];
        spans.Should().NotBeEmpty("the plan keeps its resolved spans");
        MediaClip[] clips = [.. run.Document!.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>()).OrderBy(c => c.RecordIn)];
        clips.Should().HaveCount(spans.Count, "one footage clip per kept stretch");
        for (int i = 0; i < spans.Count; i++)
        {
            long startFrame = (long)Math.Round(spans[i].SourceStartSec * 30);
            long endFrame = (long)Math.Round(spans[i].SourceEndSec * 30);
            (clips[i].SourceIn + (clips[i].RecordOut - clips[i].RecordIn)).Should().Be(endFrame, $"stretch {i} ends where the plan's does");
            clips[i].SourceIn.Should().BeInRange(startFrame - (long)Math.Ceiling(maxOverlapSec * 30), startFrame + 1, $"stretch {i} starts where the plan's does");
        }
    }

    private static void CutPlanningFilmMatches(MultiSourceFilm film, bool graded)
    {
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(film.Run.Plan.Output) ?? [];
        double expected = spans.Max(CutPlanningOutputEnd);
        double length = MultiSourceFilmMedia.VideoLength(film.Path!);
        length.Should().BeApproximately(expected, 0.05 + 1.0 / 30, "the picture is as long as the plan's spans");
        List<string> seen = [];
        foreach (double t in new[] { 0.25, 1.25, 1.9, 2.1, 2.75, 3.5, 4.5, 5.5 })
        {
            if (t > length - 0.1) continue;
            AnchorResolvedSpan? span = spans.FirstOrDefault(s => t >= s.OutputStartSec + 0.35 && t <= CutPlanningOutputEnd(s) - 0.35);
            if (span is null) continue;
            double sourceTime = span.SourceStartSec + (t - span.OutputStartSec) * (span.Speed > 0 ? span.Speed : 1);
            if (Math.Abs(sourceTime - Math.Round(sourceTime / 2) * 2) < 0.1) continue;
            int block = (int)Math.Floor(sourceTime / 2);
            (int R, int G, int B) mean = MultiSourceFilmMedia.FrameMean(film.Path!, t);
            seen.Add($"t {t:0.00} source {sourceTime:0.00} block {block} mean {mean}");
            if (graded)
                MultiSourceFilmMedia.NearestBlock(3, mean, tolerance: 4).Should().NotBe(block, $"the grade changes the picture: {string.Join("; ", seen)}");
            else
                MultiSourceFilmMedia.NearestBlock(3, mean).Should().Be(block, string.Join("; ", seen));
            MultiSourceFilmMedia.Level(film.Path!, Math.Max(0, t - 0.04), t + 0.04).Should().BeGreaterThan(-60, $"the sound plays at {t:0.00}");
        }

        seen.Should().NotBeEmpty("at least one sample sits inside a kept stretch");
    }

    private async Task CutPlanningRunAndCheckAsync(CutPlanningCase c)
    {
        using MultiSourceFilmMedia.Work work = new();
        (MultiSourceFilm film, _) = await CutPlanningRunAsync(work, c);
        MultiSourceAssertRendered(film);
        CutPlanningStretchesMatch(film.Run, c.MaxOverlapSec);
        CutPlanningFilmMatches(film, c.Graded);
    }

    public static IEnumerable<object[]> CutPlanningLengthTargeting() =>
    [
        [new CutPlanningCase("TargetDurationSec", c => c with { TargetDurationSec = 4 }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("TargetDurationMode", c => c with { TargetDurationSec = 4, TargetDurationMode = TargetDurationMode.WholeShots }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("KeepWholeSources", c => c with { KeepWholeSources = true }, ["s0"])],
        [new CutPlanningCase("MinSegmentMs", c => c with { MinSegmentMs = 1000 }, ["s0", "s1", "s2"], ShortMiddle: true)],
        [new CutPlanningCase("MaxSegments", c => c with { MaxSegments = 2 }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("SnapCutsToSpeech", c => c with { SnapCutsToSpeech = false }, ["s0", "s1", "s2"])],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningLengthTargeting))]
    public Task Plan_to_render_a_length_targeting_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningOrdering() =>
    [
        [new CutPlanningCase("KeepOrder", c => c with { KeepOrder = VideoKeepOrder.AsListed }, ["s2", "s1", "s0"], Order: VideoDecisionOrder.AsListed)],
        [new CutPlanningCase("AllowEditorOrder", c => c with { AllowEditorOrder = true }, ["s2", "s1", "s0"], Order: VideoDecisionOrder.AsListed)],
        [new CutPlanningCase("ReorderPermitted", c => c with { AllowEditorOrder = true }, ["s2", "s0", "s1"])],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningOrdering))]
    public Task Plan_to_render_an_ordering_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningBeatSync() =>
    [
        [new CutPlanningCase("BeatSync", c => c with { BeatSync = VideoBeatSync.Beat, EnableMusic = true, MusicTrackProjectFileId = CutPlanningMusic }, ["s0", "s1", "s2"], Music: true)],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningBeatSync))]
    public Task Plan_to_render_a_beat_sync_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningTakes() =>
    [
        [new CutPlanningCase("TakeSelection", c => c with { TakeSelection = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 5) }, ["s0", "s1", "s2"],
            Extra: (5, "DailiesRoom", """{"selected":[{"shotId":"s0","takeId":"t0"}],"planRationale":"x"}""", StepType.DailiesRoom))],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningTakes))]
    public Task Plan_to_render_a_take_selection_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningSnapping() =>
    [
        [new CutPlanningCase("AllowKeyframeSnapping", c => c with { AllowKeyframeSnapping = true }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("SectionBreakGapMs", c => c with { SectionBreakGapMs = 1000, TransitionPolicy = VideoTransitionPolicy.Auto }, ["s0", "s2"], MaxOverlapSec: 1.2)],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningSnapping))]
    public Task Plan_to_render_a_snapping_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningSeams() =>
    [
        [new CutPlanningCase("MaxSeamBridgeMs", c => c with { MaxSeamBridgeMs = 1000 }, ["s0", "s1", "s2"])],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningSeams))]
    public Task Plan_to_render_a_seam_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningPaddings() =>
    [
        [new CutPlanningCase("PrePaddingMs", c => c with { PrePaddingMs = 250 }, ["s0", "s1", "s2"], MaxOverlapSec: 0.25)],
        [new CutPlanningCase("PostPaddingMs", c => c with { PostPaddingMs = 300 }, ["s0", "s1", "s2"], MaxOverlapSec: 0.3)],
        [new CutPlanningCase("Expect", c => c with { Expect = new RunTimelineExpectation(MinRetainedRatio: 0.1) }, ["s0", "s1", "s2"])],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningPaddings))]
    public Task Plan_to_render_a_padding_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningAnalysisWiring() =>
    [
        [new CutPlanningCase("Version", c => c with { Version = 1 }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("Decision", c => c with { Decision = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2) }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("AnalysisStepOrder", c => c with { AnalysisStepOrder = 1 }, ["s0", "s1", "s2"])],
        [new CutPlanningCase("Mode", c => c with { Mode = RunTimelineMode.StreamCopy, AllowKeyframeSnapping = true }, ["s0", "s1", "s2"])],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningAnalysisWiring))]
    public Task Plan_to_render_an_analysis_wiring_setting_lays_the_plans_stretches_and_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    public static IEnumerable<object[]> CutPlanningGrade() =>
    [
        [new CutPlanningCase("EnableColorGrade", c => c with { EnableColorGrade = true, ColorGradePlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4) }, ["s0", "s1", "s2"],
            Extra: (4, "Colorist", """{"look":"Filmic","strength":"Strong","shadowTone":"Lifted","highlightTone":"Softened","reason":"test","planRationale":"test"}""", StepType.ColorGradeRoom),
            Graded: true)],
    ];

    [X264Theory]
    [MemberData(nameof(CutPlanningGrade))]
    public Task Plan_to_render_a_colour_grade_plan_grades_the_film(CutPlanningCase c) => CutPlanningRunAndCheckAsync(c);

    [X264Fact]
    public async Task Plan_to_render_without_the_plans_resolved_spans_a_fold_lays_other_stretches()
    {
        // Given a plan capped at two segments
        using MultiSourceFilmMedia.Work work = new();
        CutPlanningCase c = new("MaxSegments", cfg => cfg with { MaxSegments = 2 }, ["s0", "s1", "s2"]);
        (MultiSourceFilm film, VideoAnalysisArtifact artifact) = await CutPlanningRunAsync(work, c);
        MultiSourceAssertRendered(film);
        MediaClip[] withSpans = [.. film.Run.Document!.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>())];

        // When the decision's keeps are folded without the spans
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        FootageAnchors anchors = new(artifact);
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0,
            [.. c.Keeps.Select(id => new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, [id, id], new Dictionary<string, string>(), "", "test", "agent", target.StepId))]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        MediaClip[] without = [.. fold.Document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items.OfType<MediaClip>())];

        // Then the program length differs
        withSpans.Sum(x => x.RecordOut - x.RecordIn).Should().NotBe(without.Sum(x => x.RecordOut - x.RecordIn),
            "the plan's kept spans are what sets the program's length");
    }
}
