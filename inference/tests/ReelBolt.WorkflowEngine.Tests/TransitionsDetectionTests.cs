using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The transitions kind on real clips whose true frames are known by construction (ffmpeg lavfi).</summary>
public class TransitionsDetectionTests
{
    private static readonly string[] ThreeScenes = ["testsrc2", "mandelbrot", "smptebars"];

    [FfmpegToolsTheory]
    [InlineData(25, 1)]
    [InlineData(30, 1)]
    [InlineData(30000, 1001)]
    public async Task Hard_cuts_are_found_on_the_exact_frame_at_every_frame_rate(int num, int den)
    {
        using TransitionsClipHarness harness = new();
        string[] sources = ThreeScenes.Select(s => TransitionsClipHarness.Scene(s, num, den)).ToArray();
        string graph = string.Join(";", TransitionsClipHarness.Trim(0, 40), TransitionsClipHarness.Trim(1, 50), TransitionsClipHarness.Trim(2, 30), TransitionsClipHarness.Concat(3));

        TransitionsResult result = await harness.DetectAsync(sources, graph, num, den);

        result.FrameCount.Should().Be(120);
        result.Boundaries.Select(b => (b.Type, b.FirstFrame, b.LastFrame)).Should().Equal(
            (TransitionTypes.Cut, 39, 40),
            (TransitionTypes.Cut, 89, 90));
        result.Shots.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((0, 39), (40, 89), (90, 119));
        TransitionsClipHarness.Check(result.Boundaries[0], num, den, 0);
    }

    [FfmpegToolsFact]
    public async Task A_twelve_frame_dissolve_is_one_dissolve_with_its_exact_frames()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = [TransitionsClipHarness.Scene("testsrc2", 25, 1), TransitionsClipHarness.Scene("mandelbrot", 25, 1)];
        string graph = "[0:v]trim=end_frame=60,setpts=PTS-STARTPTS[a];[1:v]trim=end_frame=60,setpts=PTS-STARTPTS[b];[a][b]xfade=transition=fade:duration=0.48:offset=1.2[v]";

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1);

        TransitionBoundaryItem boundary = result.Boundaries.Should().ContainSingle().Subject;
        boundary.Type.Should().Be(TransitionTypes.Dissolve);
        (boundary.FirstFrame, boundary.LastFrame).Should().Be((30, 42));
        boundary.SplitsShot.Should().BeTrue();
        result.Shots.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((0, 30), (42, result.FrameCount - 1));
    }

    [FfmpegToolsFact]
    public async Task A_wipe_is_typed_as_a_wipe_and_not_as_a_dissolve()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = [TransitionsClipHarness.Scene("testsrc2", 25, 1), TransitionsClipHarness.Scene("mandelbrot", 25, 1)];
        string graph = "[0:v]trim=end_frame=60,setpts=PTS-STARTPTS[a];[1:v]trim=end_frame=60,setpts=PTS-STARTPTS[b];[a][b]xfade=transition=wipeleft:duration=0.48:offset=1.2[v]";

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1);

        TransitionBoundaryItem boundary = result.Boundaries.Should().ContainSingle().Subject;
        boundary.Type.Should().Be(TransitionTypes.Wipe);
        (boundary.FirstFrame, boundary.LastFrame).Should().Be((30, 42));
    }

    [FfmpegToolsFact]
    public async Task A_fade_to_black_and_back_is_one_dip_to_black()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = [TransitionsClipHarness.Scene("testsrc2", 25, 1), TransitionsClipHarness.Scene("rgbtestsrc", 25, 1)];
        string graph = string.Join(";",
            TransitionsClipHarness.Trim(0, 45, ",fade=t=out:s=30:n=10"),
            TransitionsClipHarness.Trim(1, 45, ",fade=t=in:s=0:n=10"),
            TransitionsClipHarness.Concat(2));

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1);

        TransitionBoundaryItem boundary = result.Boundaries.Should().ContainSingle().Subject;
        boundary.Type.Should().Be(TransitionTypes.DipToBlack);
        (boundary.FirstFrame, boundary.LastFrame).Should().Be((30, 55));
        result.Shots.Select(s => (s.StartFrame, s.EndFrame)).Should().Equal((0, 30), (55, 89));
    }

    [FfmpegToolsFact]
    public async Task A_two_frame_white_flash_inside_a_shot_is_one_flash_and_not_two_shots()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = [TransitionsClipHarness.Scene("testsrc2", 25, 1)];
        string graph = TransitionsClipHarness.Trim(0, 80, ",drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='between(n,40,41)'") + ";[s0]null[v]";

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1);

        TransitionBoundaryItem boundary = result.Boundaries.Should().ContainSingle().Subject;
        boundary.Type.Should().Be(TransitionTypes.Flash);
        (boundary.FirstFrame, boundary.LastFrame).Should().Be((39, 42));
        boundary.SplitsShot.Should().BeFalse();
        result.Shots.Should().ContainSingle().Which.Should().Match<TransitionShotItem>(s => s.StartFrame == 0 && s.EndFrame == 79);
    }

    [FfmpegToolsFact]
    public async Task A_fast_pan_is_not_a_cut()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = ["testsrc=s=1280x180:r=25"];
        string graph = TransitionsClipHarness.Trim(0, 40, ",crop=w=320:h=180:x='n*24':y=0") + ";[s0]null[v]";

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1);

        result.FrameCount.Should().Be(40);
        result.Boundaries.Should().BeEmpty();
        result.Shots.Should().ContainSingle();
    }

    [FfmpegToolsFact]
    public async Task A_stream_that_starts_at_two_and_a_half_seconds_shifts_every_time_and_not_the_frames()
    {
        using TransitionsClipHarness harness = new();
        string[] sources = [TransitionsClipHarness.Scene("testsrc2", 25, 1), TransitionsClipHarness.Scene("mandelbrot", 25, 1)];
        string graph = string.Join(";", TransitionsClipHarness.Trim(0, 50), TransitionsClipHarness.Trim(1, 50), TransitionsClipHarness.Concat(2));

        TransitionsResult result = await harness.DetectAsync(sources, graph, 25, 1, "mkv", "-output_ts_offset", "2.5");

        result.StartTimeSec.Should().BeApproximately(2.5, 0.001);
        TransitionBoundaryItem boundary = result.Boundaries.Should().ContainSingle().Subject;
        (boundary.FirstFrame, boundary.LastFrame).Should().Be((49, 50));
        boundary.EndSec.Should().BeApproximately(2.5 + 50 / 25.0, 0.001);
        result.Shots[1].StartSec.Should().BeApproximately(4.5, 0.001);
    }
}
