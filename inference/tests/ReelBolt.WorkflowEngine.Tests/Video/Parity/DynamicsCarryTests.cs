#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The compile's resolved dynamics (a speed, a one-frame strobe, the safe-area pad) into the run timeline. The carried data is
/// the compile's own: a <see cref="VideoCompileStepExecutor.ResolvedSpan"/> built the way the compile builds it, the anchors
/// it writes, and the cut family's keep-spans action. The fold lays the compile's speed as the clip's playback rate, each
/// strobe as a one-frame flash generator at the span's own program frame, and the safe-area pad as the clip's uniform scale.
/// </summary>
public class DynamicsCarryTests
{
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000051");
    private const int Fps = 30;

    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(2, Fps, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media, [new("s1", 0, 2)], [], [], [], ["s1"],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
    }

    private static FootageAnchors AnchorsWith(IReadOnlyList<AnchorResolvedSpan> spans)
    {
        FootageAnchors anchors = new(Artifact());
        anchors.SetResolvedSpans(spans);
        return anchors;
    }

    private static VideoCompileStepExecutor.ResolvedSpan Span(double speed = 1.0, IReadOnlyList<(int Frame, string Color)>? flashes = null) =>
        new(0, 2, 0, 2, 0, 2 * Fps, 0, ["s1"], speed, flashes);

    private static IReadOnlyList<AnchorResolvedSpan> Carried(
        VideoCompileStepExecutor.ResolvedSpan span, Func<VideoCompileStepExecutor.ResolvedSpan, double?>? pad = null) =>
        VideoCompileStepExecutor.BuildResolvedSpans([span], OutputTimeline.Build([span], []), pad);

    private static TimelineAction Keep(AnchorResolvedSpan span) =>
        new(TimelineActionKind.KeepSpans, TimelineActionKinds.DefaultLane(TimelineActionKind.KeepSpans) ?? TimelineLane.Notes,
            [span.Id, span.Id], new Dictionary<string, string>(), "", "test", "agent", ShadowTimelineTests.Author.Step);

    private static MediaClip CutClip(TimelineFoldResult folded) =>
        folded.Document.Tracks.Single(t => t.Name == "V1").Items.OfType<MediaClip>().Single();

    [Fact]
    public void A_dynamics_speed_becomes_the_clips_playback_rate_and_its_output_length()
    {
        VideoCompileStepExecutor.ResolvedSpan span = Span(speed: 2.0);
        AnchorResolvedSpan carried = Carried(span).Single();
        carried.Speed.Should().Be(2.0);

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        MediaClip clip = CutClip(folded);
        clip.PlaybackRate.Should().Be(2.0);
        clip.RecordIn.Should().Be(0);
        clip.RecordOut.Should().Be(Fps, "two source seconds at twice the speed play one program second");
    }

    [Fact]
    public void With_no_dynamics_speed_the_clip_plays_at_source_rate()
    {
        AnchorResolvedSpan carried = Carried(Span()).Single();
        MediaClip clip = CutClip(ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried)));
        clip.PlaybackRate.Should().Be(1.0);
        clip.RecordOut.Should().Be(2 * Fps);
    }

    [Fact]
    public void Each_dynamics_strobe_is_a_one_frame_flash_generator_at_the_spans_own_frame()
    {
        VideoCompileStepExecutor.ResolvedSpan span = Span(flashes: [(5, "white"), (17, "black")]);
        AnchorResolvedSpan carried = Carried(span).Single();
        carried.Flashes.Should().BeEquivalentTo([new AnchorSpanFlash(5, AnchorSpanFlash.White), new AnchorSpanFlash(17, AnchorSpanFlash.Black)]);

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        List<GeneratorClip> flashes = [.. folded.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>()];
        flashes.Should().HaveCount(2);
        flashes.Select(f => (f.GeneratorType, f.RecordIn, f.RecordOut)).Should().Equal(("flash", 5L, 6L), ("flash", 17L, 18L));
        flashes.Select(f => f.GeneratorConfig!["color"]).Should().Equal("#FFFFFF", "#000000");
        flashes.Select(f => f.Intent!.Text).Should().Equal("white", "black");
        flashes.Should().OnlyContain(f => f.Opacity == null, "a strobe fills the frame for its one frame");
    }

    [Fact]
    public void A_strobe_after_a_speed_sits_on_the_program_frame_it_flashes()
    {
        VideoCompileStepExecutor.ResolvedSpan span = Span(speed: 2.0, flashes: [(3, "white")]);
        AnchorResolvedSpan carried = Carried(span).Single();

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        folded.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Single().RecordIn.Should().Be(3,
            "the dynamics planner lays the flash on the span's own output frames, which are the program frames");
    }

    [Fact]
    public void A_safe_padded_span_carries_the_compiles_uniform_pad_scale_and_nothing_else()
    {
        AnchorResolvedSpan carried = Carried(Span(), _ => 0.8).Single();
        carried.SafePadScale.Should().Be(0.8);

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        MediaClip clip = CutClip(folded);
        clip.Transform.Should().NotBeNull();
        clip.Transform!.Scale!.Value.Should().Be(0.8);
        clip.Transform.PositionX.Should().BeNull();
        clip.Transform.PositionY.Should().BeNull();
        clip.Transform.Rotation.Should().BeNull();
        clip.Transform.Opacity.Should().BeNull();
    }

    [Fact]
    public void A_span_without_a_safe_pad_keeps_the_plain_fit()
    {
        AnchorResolvedSpan carried = Carried(Span(), _ => null).Single();
        CutClip(ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried))).Transform.Should().BeNull();
    }

    [Fact]
    public void A_dynamics_whip_becomes_the_clips_own_whip_value_without_moving_the_cut()
    {
        VideoCompileStepExecutor.ResolvedSpan span = Span() with { WhipOutFrames = 5, WhipInFrames = 5, WhipWord = "WhipLeft" };
        AnchorResolvedSpan carried = Carried(span).Single();
        carried.Whips.Should().BeEquivalentTo([
            new AnchorSpanWhip(AnchorSpanWhip.SideOut, 5, 0.1, 0.5, 14, AnchorSpanWhip.EasingLinear),
            new AnchorSpanWhip(AnchorSpanWhip.SideIn, 5, -0.5, -0.1, 14, AnchorSpanWhip.EasingLinear)]);

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        MediaClip clip = CutClip(folded);
        clip.Whips.Should().BeEquivalentTo([
            new ClipWhip(ClipWhip.SideOut, 5, 0.1, 0.5, 14, ClipWhip.EasingLinear),
            new ClipWhip(ClipWhip.SideIn, 5, -0.5, -0.1, 14, ClipWhip.EasingLinear)]);
        clip.RecordIn.Should().Be(0);
        clip.RecordOut.Should().Be(2 * Fps, "the whip is duration-neutral: the span keeps its length and the cut does not move");
    }

    [Fact]
    public void A_whip_right_slides_the_other_way_and_a_span_without_a_whip_holds_none()
    {
        VideoCompileStepExecutor.ResolvedSpan right = Span() with { WhipOutFrames = 4, WhipWord = "WhipRight" };
        Carried(right).Single().Whips.Should().BeEquivalentTo([
            new AnchorSpanWhip(AnchorSpanWhip.SideOut, 4, -0.125, -0.5, 14, AnchorSpanWhip.EasingLinear)]);
        Carried(Span()).Single().Whips.Should().BeNull();
        CutClip(ShadowTimelineTests.Fold(AnchorsWith([Carried(Span()).Single()]), Keep(Carried(Span()).Single()))).Whips.Should().BeNull();
    }

    [Fact]
    public void The_carried_whips_survive_the_output_round_trip()
    {
        AnchorResolvedSpan carried = Carried(Span() with { WhipInFrames = 6, WhipWord = "WhipLeft" }).Single();
        JsonObject output = new();
        RunTimelineResolvedSpans.Write(output, [carried]);

        IReadOnlyList<AnchorResolvedSpan>? read = RunTimelineResolvedSpans.Read(output.ToJsonString());

        read.Should().NotBeNull();
        read!.Single().Whips.Should().BeEquivalentTo([
            new AnchorSpanWhip(AnchorSpanWhip.SideIn, 6, -0.5, -0.5 / 6, 14, AnchorSpanWhip.EasingLinear)]);
    }

    [Fact]
    public void A_stored_whip_with_an_unknown_side_is_refused_whole()
    {
        string badSide = "[{\"id\":\"rs0\",\"kind\":\"footage\",\"sourceIndex\":0,\"sourceStartSec\":0,\"sourceEndSec\":2,\"outputStartSec\":0,\"speed\":1,\"originIds\":[],\"whips\":[{\"side\":\"top\",\"frames\":5,\"fromOffset\":0.1,\"toOffset\":0.5,\"blurSigma\":14,\"easing\":\"linear\"}]}]";
        string badEasing = "[{\"id\":\"rs0\",\"kind\":\"footage\",\"sourceIndex\":0,\"sourceStartSec\":0,\"sourceEndSec\":2,\"outputStartSec\":0,\"speed\":1,\"originIds\":[],\"whips\":[{\"side\":\"out\",\"frames\":5,\"fromOffset\":0.1,\"toOffset\":0.5,\"blurSigma\":14,\"easing\":\"easeIn\"}]}]";
        RunTimelineResolvedSpans.Read($"{{\"resolvedSpans\":{badSide}}}").Should().BeNull();
        RunTimelineResolvedSpans.Read($"{{\"resolvedSpans\":{badEasing}}}").Should().BeNull();
    }

    [Fact]
    public void The_whip_filters_are_the_compiles_own_scroll_and_sideways_blur_on_the_whips_frames()
    {
        MediaClip clip = new(Guid.NewGuid(), "whip", 0, 2 * Fps, new AssetRef(AssetRefKind.ProjectFile, SourceFile));
        MediaClip withWhips = new(clip.Id, clip.Name, 0, 2 * Fps, clip.AssetRef,
            Whips:
            [
                new ClipWhip(ClipWhip.SideOut, 5, 0.1, 0.5, 14, ClipWhip.EasingLinear),
                new ClipWhip(ClipWhip.SideIn, 5, -0.5, -0.1, 14, ClipWhip.EasingLinear)
            ]);
        RegionFilterGraphBuilder.WhipFilters(withWhips, 0, Fps).Should().Be(
            "scroll=horizontal=0.1:hpos=0.1:enable='gte(n,55)*lt(n,60)',gblur=sigma=14:sigmaV=0:steps=2:enable='gte(n,55)*lt(n,60)'," +
            "scroll=horizontal=0.1:hpos=0.5:enable='gte(n,0)*lt(n,5)',gblur=sigma=14:sigmaV=0:steps=2:enable='gte(n,0)*lt(n,5)'");
        RegionFilterGraphBuilder.WhipFilters(clip, 0, Fps).Should().BeEmpty();
    }

    [Fact]
    public void The_safe_pad_scale_is_the_safe_box_fit_over_the_canvas_fit()
    {
        VideoAnalysisMedia source = new(2, Fps, 1, 640, 360, "h264", "aac");
        double? scale = ReelPlannerAccess.SafePadScale(source, 360, 640, 0.1);
        scale.Should().NotBeNull();
        scale!.Value.Should().BeApproximately(0.8, 1e-9,
            "a 360x640 safe box against a 360x640 canvas, both fitted by the same source aspect, is the margin's own 1-2m");
    }

    [Fact]
    public void The_carried_flashes_and_pad_survive_the_output_round_trip()
    {
        AnchorResolvedSpan carried = Carried(Span(flashes: [(2, "black")]), _ => 0.75).Single();
        JsonObject output = new();
        RunTimelineResolvedSpans.Write(output, [carried]);

        IReadOnlyList<AnchorResolvedSpan>? read = RunTimelineResolvedSpans.Read(output.ToJsonString());

        read.Should().NotBeNull();
        read!.Single().Flashes.Should().BeEquivalentTo([new AnchorSpanFlash(2, AnchorSpanFlash.Black)]);
        read.Single().SafePadScale.Should().Be(0.75);
    }

    [Fact]
    public void A_stored_flash_with_an_unknown_colour_or_a_pad_scale_out_of_range_is_refused_whole()
    {
        string badColour = "[{\"id\":\"rs0\",\"kind\":\"footage\",\"sourceIndex\":0,\"sourceStartSec\":0,\"sourceEndSec\":2,\"outputStartSec\":0,\"speed\":1,\"originIds\":[],\"flashes\":[{\"frame\":1,\"color\":\"red\"}]}]";
        string badPad = "[{\"id\":\"rs0\",\"kind\":\"footage\",\"sourceIndex\":0,\"sourceStartSec\":0,\"sourceEndSec\":2,\"outputStartSec\":0,\"speed\":1,\"originIds\":[],\"safePadScale\":1.5}]";
        RunTimelineResolvedSpans.Read($"{{\"resolvedSpans\":{badColour}}}").Should().BeNull();
        RunTimelineResolvedSpans.Read($"{{\"resolvedSpans\":{badPad}}}").Should().BeNull();
    }

    [Fact]
    public async Task With_the_shadow_off_a_compile_writes_no_carried_dynamics_members()
    {
        VideoAnalysisArtifact artifact = Artifact();
        ReelCompileFixture fixture = new(artifact) { TimelineWriter = new VideoCompileMediaOverlayShadowTests.FoldingWriter(new ShadowAnchorsRegistry()) };

        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s1"));

        result.Status.Should().Be(ReelBolt.Shared.Data.Models.StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        result.Output.Should().NotContain("resolvedSpans").And.NotContain("safePadScale").And.NotContain("whips");
    }

    [Fact]
    public void A_strobe_off_the_spans_own_frames_is_left_out_rather_than_moved()
    {
        VideoCompileStepExecutor.ResolvedSpan span = Span() with
        {
            Flashes = [(2 * Fps, "white")]
        };
        AnchorResolvedSpan carried = Carried(span).Single();

        TimelineFoldResult folded = ShadowTimelineTests.Fold(AnchorsWith([carried]), Keep(carried));

        folded.Dropped.Should().BeEmpty();
        folded.Document.Tracks.SelectMany(t => t.Items).OfType<GeneratorClip>().Should().BeEmpty();
    }
}

internal static class ReelPlannerAccess
{
    internal static double? SafePadScale(VideoAnalysisMedia source, int canvasWidth, int canvasHeight, double margin) =>
        ReframePlanner.SafePadScale(source, canvasWidth, canvasHeight, margin);
}
