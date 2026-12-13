#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The music-driven reel findings (customer end-to-end findings, October 2026): narration that is
/// never cut by the program fade or the end of the picture. Every ffmpeg call goes through a Moq
/// <see cref="IVideoToolRunner"/>; the filtergraph the encode would have run is captured and
/// asserted exactly.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class RunTimelineReelFeatureTests
{
    internal static readonly Guid ProjectId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    internal const string AnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";
    internal const int VoiceoverStepOrder = 3;

    // ==========================================================================================
    // Narration and the end of the program
    // ==========================================================================================

    [Fact]
    public void Narration_hold_is_what_the_last_line_plus_its_tail_needs_and_nothing_when_it_fits()
    {
        static ResolvedVoiceoverLine Line(double start, double dur) => new("vo", Guid.Empty, "k", "p", start, dur);

        RunTimelinePlanner.ComputeNarrationHoldSec([Line(8, 3)], 10).Should().Be(1.25);
        RunTimelinePlanner.ComputeNarrationHoldSec([Line(1, 2), Line(6, 3.75)], 10).Should().Be(0,
            "the last line ends exactly a tail before the picture does");
        RunTimelinePlanner.ComputeNarrationHoldSec([Line(1, 2)], 10).Should().Be(0);
        RunTimelinePlanner.ComputeNarrationHoldSec([], 10).Should().Be(0);
        RunTimelinePlanner.ComputeNarrationHoldSec([Line(7, 3)], 10, programOffsetSec: 2).Should().Be(2.25,
            "a cold open in front of the body moves every body-timed line");
    }

}

/// <summary>
/// "More than one insert video per compile" (InsertContents) and "insert content that fades to black
/// reads as a dead screen" (InsertContentDips).
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class RunTimelineInsertContentTests
{
    private static VideoInsertRegionTrack Track(string id, int source) => new(
        Id: id, ShotId: source == 0 ? "s0" : "s1", StartSec: 0.5, EndSec: 2.5,
        Keyframes:
        [
            new VideoInsertQuadKeyframe(0.5, 0.30, 0.20, 0.60, 0.22, 0.31, 0.70, 0.61, 0.72),
            new VideoInsertQuadKeyframe(2.5, 0.35, 0.20, 0.65, 0.22, 0.36, 0.70, 0.66, 0.72)
        ],
        Confidence: 0.9, MeanAreaRatio: 0.12, MeanAspectRatio: 0.6, MotionClass: "Slow", ColorName: "green",
        SourceIndex: source);

    private static ProjectWorkspaceFile File(Guid id, string name, string mime = "video/mp4") =>
        new(id, RunTimelineReelFeatureTests.ProjectId, name, null, "userFiles",
            $"projects/{RunTimelineReelFeatureTests.ProjectId}/userFiles/{id:N}-{name}", mime, 100, DateTime.UnixEpoch, null);

    [Fact]
    public void The_most_specific_assignment_wins_and_the_single_content_is_the_fallback()
    {
        Guid portrait = Guid.NewGuid(), landscape = Guid.NewGuid(), r3Special = Guid.NewGuid(), fallback = Guid.NewGuid();
        var config = new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1)
        {
            InsertContentProjectFileId = fallback,
            InsertContents =
            [
                new VideoInsertContentAssignment(landscape, SourceIndex: 1, Fit: InsertContentFit.Contain),
                new VideoInsertContentAssignment(r3Special, RegionId: "R3"),
                new VideoInsertContentAssignment(portrait, SourceIndex: 0)
            ]
        };

        ScreenInsertResolver.PickInsertContent(config, Track("r0", 0)).Should().Be((portrait, (InsertContentFit?)null));
        ScreenInsertResolver.PickInsertContent(config, Track("r1", 1)).Should().Be((landscape, (InsertContentFit?)InsertContentFit.Contain));
        ScreenInsertResolver.PickInsertContent(config, Track("r3", 1)).Should().Be((r3Special, (InsertContentFit?)null),
            "a region match outranks a source match");
        ScreenInsertResolver.PickInsertContent(config, Track("r4", 2)).Should().Be((fallback, (InsertContentFit?)null));
        ScreenInsertResolver.PickInsertContent(config with { InsertContentProjectFileId = null }, Track("r4", 2))
            .Should().BeNull("no entry and no fallback means no deterministic content");
    }

    [Fact]
    public async Task Each_clips_plate_gets_its_own_content()
    {
        Guid portrait = Guid.NewGuid(), landscape = Guid.NewGuid();
        VideoAnalysisArtifact artifact = RunTimelinePlanFixture.TwoSourceArtifact() with
        {
            InsertRegions = [Track("r0", 0), Track("r1", 1)],
            OfferedInsertRegionIds = ["r0", "r1"]
        };
        var fixture = new RunTimelinePlanFixture(artifact);
        fixture.ProjectFiles.AddRange([File(portrait, "phone-ui.mp4"), File(landscape, "laptop-ui.mp4")]);
        fixture.Config = c => c with
        {
            EnableInserts = true,
            InsertContentDips = InsertContentDipMode.Keep,
            InsertContents =
            [
                new VideoInsertContentAssignment(portrait, SourceIndex: 0),
                new VideoInsertContentAssignment(landscape, SourceIndex: 1)
            ],
            PrePaddingMs = 0,
            PostPaddingMs = 0
        };

        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s0", "s1"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        var applied = fixture.Edl!["inserts"]!["appliedInserts"]!.AsArray()
            .ToDictionary(a => a!["regionId"]!.GetValue<string>(), a => a!["contentProjectFileId"]!.GetValue<string>());
        applied["r0"].Should().Be(portrait.ToString());
        applied["r1"].Should().Be(landscape.ToString());
        fixture.FfmpegCalls.Should().NotContain(c => c.Any(a => a.StartsWith("blackdetect", StringComparison.Ordinal)),
            "Keep never even looks for dips");
    }

    [Fact]
    public async Task Content_with_no_dips_composites_exactly_as_before()
    {
        Guid ui = Guid.NewGuid();
        VideoAnalysisArtifact artifact = RunTimelinePlanFixture.SingleSourceArtifact(4.0) with
        {
            InsertRegions = [Track("r0", 0)],
            OfferedInsertRegionIds = ["r0"]
        };
        var fixture = new RunTimelinePlanFixture(artifact);
        fixture.ProjectFiles.Add(File(ui, "app-ui.mp4"));
        fixture.Config = c => c with { EnableInserts = true, InsertContentProjectFileId = ui, PrePaddingMs = 0, PostPaddingMs = 0 };

        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Edl!["inserts"]!["appliedInserts"]![0]!.AsObject().ContainsKey("contentDips").Should().BeFalse();
        fixture.FfmpegCalls.Should().ContainSingle(c => c.Any(a => a.StartsWith("blackdetect", StringComparison.Ordinal)));
    }

    [Fact]
    public void Dip_filters_cut_or_freeze_and_hold_a_dip_that_runs_to_the_end()
    {
        ScreenInsertResolver.BuildInsertDipFilter([(2.8, 3.6)], InsertContentDipMode.Cut, 30, 1, 10)
            .Should().Be("fps=30/1:start_time=0,tpad=stop=-1:stop_mode=clone,trim=end=10.066667,select='not(between(t,2.8,3.6))',setpts=N/FRAME_RATE/TB");
        ScreenInsertResolver.BuildInsertDipFilter([(0, 1), (9.2, 10)], InsertContentDipMode.Freeze, 60, 1, 10)
            .Should().Be("select='not(between(t,0,1)+between(t,9.2,10))',fps=fps=60/1:start_time=0,tpad=stop_mode=clone:stop_duration=0.8");
        ScreenInsertResolver.ParseBlackDetect("x black_start:1.5 black_end:2 black_duration:0.5\nnoise\nblack_start:3 black_end:3")
            .Should().Equal((1.5, 2.0));
    }
}

/// <summary>"Reorder is impossible": <see cref="RunTimelineStepConfig.KeepOrder"/> = AsListed plays spans in the editor's order.</summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class RunTimelineKeepOrderTests
{
    private static string Spans(params (string From, string To)[] spans) => JsonSerializer.Serialize(new
    {
        keep = spans.Select(s => new { fromId = s.From, toId = s.To, reason = "keep" }),
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private static string SpansWithOrder(string? order, params (string From, string To)[] spans) => JsonSerializer.Serialize(new
    {
        keep = spans.Select(s => new { fromId = s.From, toId = s.To, reason = "keep" }),
        editRationale = "test",
        suggestedTitle = "Test",
        order
    });

    [Fact]
    public async Task A_model_asking_for_order_as_listed_without_permission_gets_source_order_and_a_warning()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        var today = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));

        StepExecutionResult result = await fixture.RunAsync(SpansWithOrder("asListed", ("s2", "s2"), ("s0", "s0")));
        await today.RunAsync(RunTimelinePlanFixture.DecisionJson("s2", "s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Output!["segments"]!.ToJsonString().Should().Be(today.Output!["segments"]!.ToJsonString());
        fixture.Output!["outputDurationSec"]!.ToJsonString().Should().Be(today.Output!["outputDurationSec"]!.ToJsonString());
        fixture.Output!.ContainsKey("keepOrder").Should().BeFalse();
        fixture.Output!["warnings"]!.AsArray().Select(w => w!["code"]!.GetValue<string>()).Should().Contain("editor_order_not_allowed");
    }

    private static string SpansBySec(string? order, params (string From, string To)[] spans) => SpansWithOrder(order, spans);

    [Fact]
    public async Task A_list_out_of_order_only_because_two_spans_overlap_still_merges_when_the_author_allows_the_editors_order()
    {
        // s0 [0,2) s1 [2,5) s2 [5,9): "s1..s2" = [2,9) listed before "s0..s1" = [0,5): overlap only, never a reorder.
        var allowed = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        allowed.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, AllowEditorOrder = true };
        var today = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        today.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };

        await allowed.RunAsync(SpansBySec(null, ("s1", "s2"), ("s0", "s1")));
        await today.RunAsync(SpansBySec(null, ("s1", "s2"), ("s0", "s1")));

        allowed.Output!["segments"]!.ToJsonString().Should().Be(today.Output!["segments"]!.ToJsonString());
        allowed.Output!["outputDurationSec"]!.ToJsonString().Should().Be(today.Output!["outputDurationSec"]!.ToJsonString());
        allowed.Output!.ContainsKey("keepOrder").Should().BeFalse();
        allowed.Output!["spanNormalization"]!["merged"]!.GetValue<int>().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_later_span_that_contains_the_earlier_one_still_merges_when_the_author_allows_the_editors_order()
    {
        var allowed = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        allowed.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, AllowEditorOrder = true };
        var today = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        today.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };

        await allowed.RunAsync(SpansBySec(null, ("s1", "s1"), ("s0", "s2")));
        await today.RunAsync(SpansBySec(null, ("s1", "s1"), ("s0", "s2")));

        allowed.Output!["segments"]!.ToJsonString().Should().Be(today.Output!["segments"]!.ToJsonString());
        allowed.Output!["outputDurationSec"]!.ToJsonString().Should().Be(today.Output!["outputDurationSec"]!.ToJsonString());
        allowed.Output!.ContainsKey("keepOrder").Should().BeFalse();
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "source", false)]
    public async Task A_payoff_listed_first_with_an_overlapping_close_follows_the_permission_and_the_word(bool allow, string? order, bool keptAsListed)
    {
        // s0 [0,2) s1 [2,5) s2 [5,9) s3 [9,12): the payoff s3 first, the setup in order, and the close (s2..s3) overlaps the payoff.
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4, 3));
        fixture.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, AllowEditorOrder = allow };

        StepExecutionResult result = await fixture.RunAsync(SpansBySec(order, ("s3", "s3"), ("s0", "s0"), ("s1", "s1"), ("s2", "s3")));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Output!.ContainsKey("keepOrder").Should().Be(keptAsListed);
        if (keptAsListed)
            fixture.Output!["keepOrder"]!["overlapTrimmedSpans"]!.GetValue<int>().Should().BeGreaterThan(0);
        else
            fixture.Output!["spanNormalization"]!["reordered"]!.GetValue<int>().Should().BeGreaterThan(0);
    }

    // One source with a shot s7 [54.5, 60) and a phrase t130 [54.0, 54.3) that ends before the shot starts.
    private static VideoAnalysisArtifact InvertedPairArtifact()
    {
        var media = new VideoAnalysisMedia(70, 30, 1, 1920, 1080);
        var shots = new List<VideoAnalysisShot> { new("s6", 0, 54.5), new("s7", 54.5, 60), new("s8", 60, 70) };
        var segments = new List<VideoAnalysisSegment> { new("t130", null, 54.0, 54.3, "two"), new("t200", null, 40.0, 49.5, "far") };
        return new VideoAnalysisArtifact(
            Version: 2, Media: media, Shots: shots, SilenceSpans: [], Segments: segments, Words: [],
            OfferedIds: shots.Select(s => s.Id).Concat(segments.Select(s => s.Id)).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, RunTimelinePlanFixture.SourceKey(0), media)]);
    }

    [Fact]
    public async Task A_span_whose_end_id_is_seconds_before_its_start_id_fails_inverted_span_and_names_no_times()
    {
        var fixture = new RunTimelinePlanFixture(InvertedPairArtifact());

        StepExecutionResult result = await fixture.RunAsync(SpansWithOrder(null, ("s7", "t200")));

        result.Status.Should().Be(StepStatus.Failed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        JsonElement error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("INVERTED_SPAN");
        error.GetProperty("message").GetString().Should().Contain("'s7'").And.Contain("'t200'").And.NotMatchRegex("\\d+\\.\\d");
    }

    [Fact]
    public async Task A_room_made_decision_with_a_wild_inverted_span_fails_the_same_way_and_a_small_one_is_fitted()
    {
        string Room(string to) => JsonSerializer.Serialize(new
        {
            keep = new[] { new { fromId = "s6", toId = "s6", reason = "keep" }, new { fromId = "s7", toId = to, reason = "keep" } },
            editRationale = "test",
            suggestedTitle = "Test",
            room = new { turns = 2 }
        });
        var wild = new RunTimelinePlanFixture(InvertedPairArtifact());
        var small = new RunTimelinePlanFixture(InvertedPairArtifact());

        StepExecutionResult failed = await wild.RunAsync(Room("t200"));
        StepExecutionResult fitted = await small.RunAsync(Room("t130"));

        failed.Status.Should().Be(StepStatus.Failed);
        failed.Output.Should().Contain("INVERTED_SPAN");
        fitted.Status.Should().Be(StepStatus.Completed, because: fitted.ErrorDetails ?? fitted.Output);
    }

    [Fact]
    public async Task An_editor_list_in_source_order_without_the_word_is_unchanged_when_the_author_allows_the_editors_order()
    {
        var allowed = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        allowed.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, AllowEditorOrder = true };
        var today = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        today.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };

        await allowed.RunAsync(SpansWithOrder(null, ("s0", "s0"), ("s2", "s2")));
        await today.RunAsync(SpansWithOrder(null, ("s0", "s0"), ("s2", "s2")));

        allowed.Output!["segments"]!.ToJsonString().Should().Be(today.Output!["segments"]!.ToJsonString());
        allowed.Output!["outputDurationSec"]!.ToJsonString().Should().Be(today.Output!["outputDurationSec"]!.ToJsonString());
        allowed.Output!.ContainsKey("keepOrder").Should().BeFalse();
    }

    [Fact]
    public async Task The_explicit_word_source_sorts_the_list_and_names_the_reason()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        fixture.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, AllowEditorOrder = true };

        await fixture.RunAsync(SpansWithOrder("source", ("s2", "s2"), ("s0", "s0")));

        fixture.Output!.ContainsKey("keepOrder").Should().BeFalse();
        fixture.Output!["spanNormalization"]!["reordered"]!.GetValue<int>().Should().Be(2);
        fixture.Output!["spanNormalization"]!["reorderReason"]!.GetValue<string>().Should().Be("editor_order_source");
    }

    [Fact]
    public async Task Without_permission_the_list_is_sorted_and_the_reason_is_named()
    {
        var plain = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        var denied = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));

        await plain.RunAsync(SpansWithOrder(null, ("s2", "s2"), ("s0", "s0")));
        await denied.RunAsync(SpansWithOrder("asListed", ("s2", "s2"), ("s0", "s0")));

        plain.Output!["spanNormalization"]!["reorderReason"]!.GetValue<string>().Should().Be("source_order_default");
        denied.Output!["spanNormalization"]!["reorderReason"]!.GetValue<string>().Should().Be("editor_order_not_allowed");
    }

    [Fact]
    public async Task The_authors_keep_order_config_needs_no_editor_permission_and_raises_no_warning()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        fixture.Config = c => c with { KeepOrder = VideoKeepOrder.AsListed, PrePaddingMs = 0, PostPaddingMs = 0 };

        await fixture.RunAsync(SpansWithOrder("asListed", ("s2", "s2"), ("s0", "s0")));

        fixture.Output!["keepOrder"]!["mode"]!.GetValue<string>().Should().Be("AsListed");
        (fixture.Output!["warnings"]?.AsArray().Select(w => w!["code"]!.GetValue<string>()) ?? []).Should().NotContain("editor_order_not_allowed");
    }

    [Fact]
    public void Allow_editor_order_is_omitted_from_the_config_json_when_off()
    {
        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);
        JsonSerializer.Serialize(config).Should().NotContain("AllowEditorOrder");
        JsonSerializer.Serialize(config with { AllowEditorOrder = true }).Should().Contain("\"AllowEditorOrder\":true");
    }

    [Fact]
    public void The_edit_my_video_recipe_lets_the_editor_set_the_order_on_every_compile()
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(ReelBolt.Shared.Workflows.Apps.VideoAppTemplates.EditMyVideoKey)!;
        var compiles = template.Steps.Where(d => ReelBolt.Shared.Workflows.RunTimeline.RenderPlanStep.Is(d.StepType, d.PlanConfigJson)).ToList();
        compiles.Should().NotBeEmpty();
        foreach (var compile in compiles)
        {
            JsonDocument.Parse(compile.PlanConfigJson!).RootElement.GetProperty("allowEditorOrder").GetBoolean().Should().BeTrue();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("source")]
    public async Task An_absent_or_source_order_is_byte_identical_to_today(string? order)
    {
        var withWord = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        var today = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));

        await withWord.RunAsync(SpansWithOrder(order, ("s2", "s2"), ("s0", "s0")));
        await today.RunAsync(RunTimelinePlanFixture.DecisionJson("s2", "s0"));

        withWord.Output!["segments"]!.ToJsonString().Should().Be(today.Output!["segments"]!.ToJsonString());
        withWord.Output!["outputDurationSec"]!.ToJsonString().Should().Be(today.Output!["outputDurationSec"]!.ToJsonString());
        withWord.Output!.ContainsKey("keepOrder").Should().BeFalse();
        withWord.Output!["spanNormalization"]!["reordered"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task An_unknown_order_word_is_refused_like_other_closed_words()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));

        StepExecutionResult result = await fixture.RunAsync(SpansWithOrder("backwards", ("s2", "s2"), ("s0", "s0")));

        result.Status.Should().Be(StepStatus.Failed);
        (result.ErrorDetails ?? result.Output).Should().Contain("Decision order 'backwards'");
    }

    /// <summary>An interview with word timings: three six-word sentences (0.5-6.3, 6.8-12.6, 13.1-18.9), one word a second.</summary>
    private static VideoAnalysisArtifact SpokenArtifact()
    {
        List<VideoAnalysisWord> words = [];
        double[] starts = [0.5, 6.8, 13.1];
        for (int sentence = 0; sentence < starts.Length; sentence++)
        {
            for (int w = 0; w < 6; w++)
            {
                double t = starts[sentence] + w;
                words.Add(new VideoAnalysisWord($"w{sentence}-{w}", t, t + 0.8, w == 5 ? "end." : "word"));
            }
        }

        return RunTimelinePlanFixture.ShotsArtifact(6, 6, 6) with { Words = words };
    }

    [Fact]
    public async Task A_target_shorter_than_the_kept_spans_drops_nothing_and_snaps_only_within_reach()
    {
        var fixture = new RunTimelinePlanFixture(SpokenArtifact());
        fixture.Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, TargetDurationSec = 12 };

        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s0", "s2"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        // s0 ends 0.3 s before its sentence end (6.3): within reach, so it snaps; s2's two edges sit deep inside a sentence: reported, kept.
        fixture.Output!["sentenceCuts"]!["dropped"]!.GetValue<int>().Should().Be(0);
        fixture.Output!["sentenceCuts"]!["widened"]!.GetValue<int>().Should().Be(1);
        fixture.Output!["sentenceCuts"]!["unsnappedEdges"]!.GetValue<int>().Should().Be(2);
        fixture.Output!["segments"]!.GetValue<int>().Should().Be(2);
        fixture.Output!["warnings"]?.AsArray().Select(w => w!["code"]!.GetValue<string>()).Should().NotContain("cut_inside_sentence");
    }

    [Fact]
    public async Task As_listed_in_source_order_is_exactly_the_default_cut()
    {
        var listed = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        listed.Config = c => c with { KeepOrder = VideoKeepOrder.AsListed, PrePaddingMs = 0, PostPaddingMs = 0 };
        var plain = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));

        await listed.RunAsync(RunTimelinePlanFixture.DecisionJson("s0", "s2"));
        await plain.RunAsync(RunTimelinePlanFixture.DecisionJson("s0", "s2"));

        listed.Output!["segments"]!.ToJsonString().Should().Be(plain.Output!["segments"]!.ToJsonString());
        listed.Output!["outputDurationSec"]!.ToJsonString().Should().Be(plain.Output!["outputDurationSec"]!.ToJsonString());
        listed.Output!["keepOrder"]!["outOfSourceOrderSpans"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task Reordering_one_clip_with_stream_copy_is_a_config_error()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.ShotsArtifact(2, 3, 4));
        fixture.Config = c => c with
        {
            KeepOrder = VideoKeepOrder.AsListed,
            Mode = RunTimelineMode.StreamCopy,
            AllowKeyframeSnapping = true,
            PrePaddingMs = 0,
            PostPaddingMs = 0
        };

        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s2", "s0"));

        result.Status.Should().Be(StepStatus.Failed);
        result.Output.Should().Contain("REORDER_REQUIRES_REENCODE");
    }

    [Fact]
    public void Earlier_coverage_is_removed_and_a_span_split_by_it_keeps_both_pieces()
    {
        IReadOnlyList<string> ids = ["x"];
        (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, int trimmed) =
            RunTimelinePlanner.RemoveEarlierCoverage(
            [
                (4.0, 6.0, 0, ids),
                (0.0, 10.0, 0, ids),  // around the first: split into [0,4) and [6,10)
                (5.0, 5.5, 0, ids),   // entirely covered: gone
                (5.0, 7.0, 1, ids)    // another clip: untouched
            ]);

        trimmed.Should().Be(2);
        spans.Select(s => (s.Start, s.End, s.SourceIndex)).Should().Equal(
            (4.0, 6.0, 0), (0.0, 4.0, 0), (6.0, 10.0, 0), (5.0, 7.0, 1));
    }
}

/// <summary>
/// "Duplicate output registrations": a re-registered render of the same workflow step replaces the
/// earlier project-file rows it supersedes instead of piling up, while every render stays reachable
/// from its own run's outputs (only rows go, never the stored videos).
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class RunTimelineRegistrationTests
{
    [Fact]
    public async Task A_first_registration_reports_nothing_and_needs_no_database()
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.SingleSourceArtifact(10.0));
        StepExecutionResult result = await fixture.RunAsync(RunTimelinePlanFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        fixture.Output!.ContainsKey("registration").Should().BeFalse();
    }

    // ---- Remote media session (Compute:Mode=Fabric): the program lives on the runner's disk ----

    private const string LoudnormJson = """
        [Parsed_loudnorm_0 @ 0x1]
        {
            "input_i" : "-20.00",
            "input_tp" : "-6.00",
            "input_lra" : "5.00",
            "input_thresh" : "-30.00",
            "target_offset" : "0.10"
        }
        """;

    private static RunTimelinePlanFixture RemoteFixture(bool register, bool loudness, WorkflowEngineDbContext? db = null,
        WorkflowExecution? execution = null, WorkflowStep? step = null)
    {
        var fixture = new RunTimelinePlanFixture(RunTimelinePlanFixture.SingleSourceArtifact(10.0))
        {
            RemoteSession = true,
            Db = db,
            Execution = execution,
            Step = step
        };
        fixture.Config = c => c with
        {
            OutputFileName = "launch-cut.mp4",
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            RegisterProjectFile = register,
            LoudnessTarget = loudness ? ProgramLoudness.Social : ProgramLoudness.Off
        };
        // The loudnorm measuring passes print their JSON block on stderr.
        fixture.FfmpegHook = args => args.Any(a => a.Contains("print_format=json", StringComparison.Ordinal))
            ? new VideoToolResult(0, string.Empty, LoudnormJson, false)
            : null;
        return fixture;
    }

}

/// <summary>
/// One compile run against mocks: builds the context, runs the executor and captures the encode's
/// filtergraph, the EDL and the output summary. Hooks let a test answer specific ffmpeg calls
/// (blackdetect, audio extraction), serve project files and decide what each download writes.
/// </summary>
internal sealed class RunTimelinePlanFixture(VideoAnalysisArtifact artifact, bool sourcesHaveAudio = true)
{
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public string? Voiceover { get; set; }
    public Func<RunTimelineStepConfig, RunTimelineStepConfig> Config { get; set; } = c => c with { PrePaddingMs = 0, PostPaddingMs = 0 };
    public List<ProjectWorkspaceFile> ProjectFiles { get; } = [];
    public List<StepOutputHistoryEntry> ExtraHistory { get; } = [];

    /// <summary>Answers one ffmpeg call (return null to fall through to the default success).</summary>
    public Func<IReadOnlyList<string>, VideoToolResult?>? FfmpegHook { get; set; }

    /// <summary>Writes a downloaded key's bytes (return false to fall through to the default two bytes).</summary>
    public Func<string, string, bool>? DownloadHook { get; set; }

    /// <summary>Overrides the probe of one local path (return null to fall through).</summary>
    public Func<string, MediaProbeResult?>? ProbeHook { get; set; }

    /// <summary>When set, the compile resolves this run-timeline writer (and the anchors registry) from its scope, as on the new engine.</summary>
    public ReelBolt.Shared.Workflows.RunTimeline.IRunTimelineWriter? TimelineWriter { get; set; }

    /// <summary>The anchors registry the compile registers its in-memory anchors in while it commits (with <see cref="TimelineWriter"/>).</summary>

    /// <summary>Other steps of the run (a timeline render that uses the run timeline puts the run on the new engine).</summary>
    public List<WorkflowStep> OtherSteps { get; } = [];

    public WorkflowEngineDbContext? Db { get; init; }
    public WorkflowExecution? Execution { get; init; }
    public WorkflowStep? Step { get; set; }

    public JsonObject? Output { get; private set; }
    public JsonObject? Edl { get; private set; }
    public List<List<string>> FfmpegCalls { get; } = [];
    public List<string> RegisteredFileNames { get; } = [];
    public List<string> Progress { get; } = [];

    /// <summary>
    /// Runs the compile on a remote-kind media session (<see cref="RemoteKindMediaWorkspace"/>): MaterializeAsync
    /// answers the session-relative name and the program is published through the session, as on Fabric.
    /// </summary>
    public bool RemoteSession { get; init; }

    /// <summary>Every media-session publish of the remote session: (virtual path, final key).</summary>
    public List<(string VirtualPath, string Key)> Published { get; } = [];

    /// <summary>Every RegisterStoredObjectAsync call, in order.</summary>
    public List<(string Key, string FileName, string Mime, long Size, SummaryStatus Summary, FileIndexingStatus Indexing, string Category)> Registrations { get; } = [];

    public async Task<StepExecutionResult> RunAsync(string decisionJson)
    {
        var workspace = new Mock<IProjectFileWorkspace>();
        string artifactJson = JsonSerializer.Serialize(artifact, ConfigOptions);
        workspace
            .Setup(w => w.ListFilesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ProjectFiles.ToList());
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == RunTimelineReelFeatureTests.AnalysisKey)
                    File.WriteAllText(dest, artifactJson);
                else if (DownloadHook?.Invoke(key, dest) != true)
                    File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Callback<Guid, string, string, string, CancellationToken, string>((_, path, _, _, _, _) =>
            {
                if (path.EndsWith("edl.json", StringComparison.Ordinal))
                    Edl = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            })
            .ReturnsAsync("projects/p/agentFiles/video-analysis/e/step-4-edl.json");
        // A local session's publish of the registered render: the object store echoes the key it was asked for.
        workspace
            .Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.Is<string>(n => !n.Contains('/')), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), "outputFiles"))
            .ReturnsAsync((Guid projectId, string _, string fileName, string _, CancellationToken _, string category) =>
                $"projects/{projectId}/{category}/{fileName}");
        workspace
            .Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string localPath, string fileName, string mime, SummaryStatus _, FileIndexingStatus _,
                CancellationToken _, string category, string? _) =>
            {
                // The real upload reads a LOCAL file; a session-relative name is what broke remote renders.
                if (RemoteSession && !File.Exists(localPath))
                    throw new FileNotFoundException($"Local file '{localPath}' does not exist.", localPath);
                return Register(projectId, $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", fileName, mime, 1024, category);
            });
        workspace
            .Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus summary, FileIndexingStatus indexing,
                CancellationToken _, string category) =>
            {
                Registrations.Add((key, fileName, mime, size, summary, indexing, category));
                return Register(projectId, key, fileName, mime, size, category);
            });

        ProjectWorkspaceFile Register(Guid projectId, string key, string fileName, string mime, long size, string category)
        {
            RegisteredFileNames.Add(fileName);
            var file = new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category,
                key, mime, size, DateTime.UnixEpoch, null);
            if (Db is not null)
            {
                Db.ProjectFiles.Add(new ProjectFile
                {
                    Id = file.Id,
                    ProjectId = projectId,
                    OriginalFileName = fileName,
                    OriginalPath = fileName,
                    Category = category,
                    StorageKey = file.StorageKey,
                    StorageFileName = fileName,
                    StorageBucket = "b",
                    StoragePrefix = "p",
                    MimeType = mime,
                    SizeBytes = size,
                    UploadedAt = DateTime.UtcNow
                });
                Db.SaveChanges();
            }

            return file;
        }

        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();
        RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();

        var toolRunner = new Mock<IVideoToolRunner>();
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... drawtext perspective alphamerge xfade acrossfade colorbalance colorlevels hue eq ...", string.Empty, false));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>>()))
            .ReturnsAsync((IReadOnlyList<string> args, TimeSpan _, CancellationToken _, Action<string> _) => Answer(args));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string> args, TimeSpan _, CancellationToken _) => Answer(args));
        toolRunner
            .Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("filter=amix")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VideoToolResult(0, "... normalize ...", string.Empty, false));

        var mediaProbe = new Mock<IMediaProbe>();
        mediaProbe
            .Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IMediaWorkspace _, string path, CancellationToken _) =>
                ProbeHook?.Invoke(path)
                ?? (!sourcesHaveAudio && Path.GetFileName(path).StartsWith("source-", StringComparison.Ordinal)
                    ? new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", null, null)
                    : new MediaProbeResult(10, 30, 1, 1920, 1080, "h264", "aac", 48000)));

        IServiceScopeFactory scopeFactory = new Mock<IServiceScopeFactory>().Object;
        if (Db is not null)
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(Db);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            var factory = new Mock<IServiceScopeFactory>();
            factory.Setup(f => f.CreateScope()).Returns(scope.Object);
            scopeFactory = factory.Object;
        }

        if (TimelineWriter is not null)
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(ReelBolt.Shared.Workflows.RunTimeline.IRunTimelineWriter))).Returns(TimelineWriter);
            if (Db is not null) provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(Db);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            var factory = new Mock<IServiceScopeFactory>();
            factory.Setup(f => f.CreateScope()).Returns(scope.Object);
            scopeFactory = factory.Object;
        }

        IOptions<VideoEditingOptions> editingOptions = Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "video-compile-reel-feature-tests", Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });
        IMediaWorkspaceFactory? remoteFactory = RemoteSession
            ? new RemoteKindWorkspaceFactory(editingOptions.Value, toolRunner.Object, workspace.Object, Published)
            : null;
        var executor = new RunTimelinePlanner(
            toolRunner.Object, mediaProbe.Object, workspace.Object, scopeFactory, editingOptions,
            NullLogger<RunTimelinePlanner>.Instance, mediaWorkspaces: remoteFactory);

        RunTimelineStepConfig config = Config(new RunTimelineStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1));

        WorkflowStep step = Step ?? new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.VideoCompile };
        step.PlanConfigJson = JsonSerializer.Serialize(config, ConfigOptions);

        List<StepOutputHistoryEntry> history =
        [
            new(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: RunTimelineReelFeatureTests.AnalysisKey),
            new(2, "StoryEditor", decisionJson)
        ];
        if (Voiceover is not null)
            history.Add(new StepOutputHistoryEntry(RunTimelineReelFeatureTests.VoiceoverStepOrder, "Voiceover", Voiceover));
        history.AddRange(ExtraHistory);

        var context = new StepExecutionContext
        {
            Execution = Execution ?? new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = RunTimelineReelFeatureTests.ProjectId },
            Step = step,
            AllSteps = [step, .. OtherSteps],
            AccumulatedOutput = decisionJson,
            StepOutputHistory = history,
            CurrentStepIndex = history.Count,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        context.ProgressReporter = (label, _, _, _, _, _) =>
        {
            Progress.Add(label);
            return Task.CompletedTask;
        };

        StepExecutionResult result = await executor.PlanAsync(context);

        if (result.Status == StepStatus.Completed)
            Output = JsonNode.Parse(result.Output)!.AsObject();
        Edl = Output;
        return result;
    }

    private VideoToolResult Answer(IReadOnlyList<string> args)
    {
        FfmpegCalls.Add(args.ToList());
        VideoToolResult? hooked = FfmpegHook?.Invoke(args);
        if (hooked is not null)
            return hooked;

        return new VideoToolResult(0, string.Empty, string.Empty, false);
    }

    // ---- Artifacts / step outputs -------------------------------------------------------------

    public static VideoAnalysisArtifact SingleSourceArtifact(double durationSec, int width = 1920, int height = 1080) =>
        Artifact((0, new VideoAnalysisMedia(durationSec, 30, 1, width, height), "s0"));

    /// <summary>Clip 0: 4 s · clip 1: 3 s, both 1920x1080 — one whole-clip shot each.</summary>
    public static VideoAnalysisArtifact TwoSourceArtifact() => Artifact(
        (0, new VideoAnalysisMedia(4, 30, 1, 1920, 1080), "s0"),
        (1, new VideoAnalysisMedia(3, 30, 1, 1920, 1080), "s1"));

    public static VideoAnalysisArtifact Artifact(params (int Source, VideoAnalysisMedia Media, string ShotId)[] sources) => new(
        Version: 2,
        Media: sources[0].Media,
        Shots: sources.Select(s => new VideoAnalysisShot(s.ShotId, 0.0, s.Media.DurationSec, SourceIndex: s.Source)).ToList(),
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: sources.Select(s => s.ShotId).ToList(),
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: sources.Select(s => new VideoAnalysisSourceInfo(s.Source, SourceKey(s.Source), s.Media)).ToList());

    /// <summary>One source with consecutive shots of the given lengths (ids s0, s1, …).</summary>
    public static VideoAnalysisArtifact ShotsArtifact(params double[] shotLengths)
    {
        double total = shotLengths.Sum();
        var media = new VideoAnalysisMedia(total, 30, 1, 1920, 1080);
        var shots = new List<VideoAnalysisShot>();
        double t = 0;
        for (int i = 0; i < shotLengths.Length; i++)
        {
            shots.Add(new VideoAnalysisShot($"s{i}", t, t + shotLengths[i]));
            t += shotLengths[i];
        }

        return new VideoAnalysisArtifact(
            Version: 2, Media: media, Shots: shots, SilenceSpans: [], Segments: [], Words: [],
            OfferedIds: shots.Select(s => s.Id).ToList(),
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, SourceKey(0), media)]);
    }

    public static string SourceKey(int index) => $"projects/p/userFiles/clip-{index}.mp4";

    public static string DecisionJson(params string[] shotIds) => JsonSerializer.Serialize(new
    {
        keep = shotIds.Select(id => new { fromId = id, toId = id, reason = "keep" }),
        editRationale = "test",
        suggestedTitle = "Test"
    });

    public static string VoiceoverJson(params (string Id, double StartSec, double DurationSec, string? AnchorId, string Text)[] lines) =>
        JsonSerializer.Serialize(new
        {
            view = new
            {
                lines = lines.Select(l => new Dictionary<string, object?>
                {
                    ["id"] = l.Id,
                    ["startSec"] = l.StartSec,
                    ["status"] = "ok",
                    ["durationSec"] = l.DurationSec,
                    ["storageKey"] = $"projects/p/agentFiles/voiceover/lines/{l.Id}.wav",
                    ["text"] = l.Text,
                    ["anchorId"] = l.AnchorId
                }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value))
            }
        });
}

/// <summary>
/// A media session with REMOTE semantics over a real scratch directory standing in for the runner's
/// disk: <see cref="MaterializeAsync"/> answers the session-relative name (exactly what the Fabric
/// workspace answers), the tool runs "inside the session" (its relative argv is resolved against the
/// session directory, as the runner does) and the program is published through the session. A
/// session-relative name handed to a .NET local-file API therefore fails here as it does in production.
/// </summary>
internal sealed class RemoteKindMediaWorkspace(
    LocalMediaWorkspace session, List<(string VirtualPath, string Key)> published) : IMediaWorkspace
{
    public string RootPath => "session:/";

    public Task StageAsync(string storageKey, string virtualPath, CancellationToken ct) =>
        session.StageAsync(storageKey, virtualPath, ct);

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> argv, TimeSpan timeout, CancellationToken ct) =>
        RunAsync(argv, a => session.RunFfmpegAsync(a, timeout, ct));

    public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> argv, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
        RunAsync(argv, a => session.RunFfmpegAsync(a, timeout, ct, onStdOutLine));

    public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> argv, TimeSpan timeout, CancellationToken ct) =>
        RunAsync(argv, a => session.RunFfprobeAsync(a, timeout, ct));

    public Task<string> MaterializeAsync(string virtualPath, CancellationToken ct) => Task.FromResult(virtualPath);

    public Task WriteBytesAsync(string virtualPath, byte[] content, CancellationToken ct) => session.WriteBytesAsync(virtualPath, content, ct);

    public Task WriteTextAsync(string virtualPath, string content, System.Text.Encoding encoding, CancellationToken ct) =>
        session.WriteTextAsync(virtualPath, content, encoding, ct);

    public Task<byte[]> ReadAsync(string virtualPath, CancellationToken ct) => session.ReadAsync(virtualPath, ct);

    public Task<byte[]> ReadAsync(string virtualPath, int maxBytes, CancellationToken ct) => session.ReadAsync(virtualPath, maxBytes, ct);

    public Task<MediaWorkspaceStat> StatAsync(string virtualPath, CancellationToken ct) => session.StatAsync(virtualPath, ct);

    public async Task<string> PublishAsync(string virtualPath, string finalStorageKey, string contentType, CancellationToken ct)
    {
        if (!(await session.StatAsync(virtualPath, ct)).Exists)
            throw new FileNotFoundException($"Session file '{virtualPath}' does not exist.", virtualPath);
        published.Add((virtualPath, finalStorageKey));
        return finalStorageKey;
    }

    public Task<string> UploadArtifactAsync(string virtualPath, string finalStorageKey, string contentType, CancellationToken ct) =>
        session.UploadArtifactAsync(virtualPath, finalStorageKey, contentType, ct);

    /// <summary>
    /// Resolves the session-relative names of an argv against the session (the runner's job), then
    /// leaves a small file at the output so the session holds what a real encode would have written.
    /// </summary>
    private async Task<VideoToolResult> RunAsync(IReadOnlyList<string> argv, Func<IReadOnlyList<string>, Task<VideoToolResult>> run)
    {
        var resolved = new List<string>(argv.Count);
        for (int i = 0; i < argv.Count; i++)
        {
            string a = argv[i];
            bool isOutput = i == argv.Count - 1 && IsFileName(a);
            resolved.Add(IsFileName(a) && (isOutput || (await session.StatAsync(a, CancellationToken.None)).Exists)
                ? await session.MaterializeAsync(a, CancellationToken.None)
                : a);
        }

        VideoToolResult result = await run(resolved);
        string last = argv[^1];
        if (result.Succeeded && IsFileName(last) && !(await session.StatAsync(last, CancellationToken.None)).Exists)
            await session.WriteBytesAsync(last, [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70], CancellationToken.None);
        return result;
    }

    private static bool IsFileName(string a) =>
        a.Length > 0 && a[0] != '-' && !Path.IsPathRooted(a) && a.Contains('.', StringComparison.Ordinal)
        && a.IndexOfAny(['=', ':', ';', '[', ' ', ',']) < 0;
}

internal sealed class RemoteKindWorkspaceFactory(
    VideoEditingOptions options, IVideoToolRunner runner, IProjectFileWorkspace projectFiles,
    List<(string VirtualPath, string Key)> published) : ReelBolt.WorkflowEngine.Services.Compute.IMediaWorkspaceFactory
{
    public Task<ReelBolt.WorkflowEngine.Services.Compute.MediaWorkspaceOpenResult> OpenAsync(
        ReelBolt.WorkflowEngine.Services.Compute.MediaWorkspaceRequest request, CancellationToken cancellationToken = default)
    {
        VideoScratchSpace scratch = VideoScratchSpace.Create(options, request.ExecutionId, request.StepId);
        LocalMediaWorkspace session = LocalMediaWorkspace.Create(scratch, runner, projectFiles, request.ProjectId);
        return Task.FromResult(ReelBolt.WorkflowEngine.Services.Compute.MediaWorkspaceOpenResult.Opened(
            new ReelBolt.WorkflowEngine.Services.Compute.MediaWorkspaceLease(
                new RemoteKindMediaWorkspace(session, published), scratch,
                ReelBolt.WorkflowEngine.Services.Compute.ComputeDecision.Local(ReelBolt.WorkflowEngine.Services.Compute.ComputeDecisionReasons.LocalMode),
                job: null, request.ExecutionId, request.StepOrder, NullLogger.Instance)));
    }
}
