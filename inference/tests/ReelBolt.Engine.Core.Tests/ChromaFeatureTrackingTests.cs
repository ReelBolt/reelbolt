using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Tracking;
using Xunit;

namespace ReelBolt.Engine.Core.Tests;

/// <summary>
/// Pins the numeric output of the two tracking transforms the engine binary shares with the
/// hosted analysis, so a changed rounding digit, corner order or clamp is caught even though the
/// parity tests compare the engine against the same functions.
/// </summary>
public sealed class ChromaFeatureTrackingTests
{
    private static FrameGridResult GreenPlate(int width, int height, int frames, double fps, int x0, int y0, int x1, int y1)
    {
        var pixels = new byte[frames * width * height * 3];
        for (int f = 0; f < frames; f++)
        {
            int frame = f * width * height * 3;
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int i = frame + (y * width + x) * 3;
                    pixels[i] = 0;
                    pixels[i + 1] = 255;
                    pixels[i + 2] = 0;
                }
            }
        }

        return new FrameGridResult(pixels, width, height, fps, frames);
    }

    [Fact]
    public void Chroma_track_pins_its_rounded_timing_and_colour()
    {
        FrameGridResult grid = GreenPlate(64, 36, 12, 10, 16, 9, 48, 27);

        IReadOnlyList<VideoInsertRegionTrack> tracks = ChromaInsertRegions.Track(
            grid,
            new ChromaInsertRegionOptions(
                ColorName: "green",
                MinTrackSeconds: 0.1,
                MeasureCurvature: false,
                SolveChromaKey: false),
            64,
            36);

        tracks.Should().ContainSingle();
        VideoInsertRegionTrack track = tracks[0];
        track.Id.Should().Be("r0");
        track.Method.Should().Be("chroma");
        track.ColorName.Should().Be("green");
        track.StartSec.Should().Be(0);
        track.EndSec.Should().Be(1.2);
        track.Keyframes.Should().HaveCount(12);
        track.Keyframes[0].TimeSec.Should().Be(0);
        track.Keyframes[0].X0.Should().BeApproximately(16.0 / 64, 0.03);
        track.Keyframes[0].Y0.Should().BeApproximately(9.0 / 36, 0.03);
        track.Keyframes[0].X3.Should().BeApproximately(48.0 / 64, 0.03);
        track.Keyframes[0].Y3.Should().BeApproximately(27.0 / 36, 0.03);
        track.MeanAreaRatio.Should().BeApproximately(0.25, 0.03);
        track.MeanAspectRatio.Should().BeApproximately((48.0 - 16.0) / (27.0 - 9.0), 0.1);
    }

    [Fact]
    public void Feature_track_pins_smoothed_corners_and_rounded_metrics()
    {
        var data = new byte[3 * 100 * 100];
        var frames = new GrayFrames(data, 100, 100, 3, 10);
        var quads = new List<TrackedQuad>
        {
            new(0, [(10, 10), (90, 10), (90, 90), (10, 90)], 0.9, 0.9, 50),
            new(1, [(11, 11), (91, 11), (91, 91), (11, 91)], 0.9, 0.9, 50),
            new(2, [(12, 12), (92, 12), (92, 92), (12, 92)], 0.9, 0.9, 50),
        };

        VideoInsertRegionTrack track = FeatureTracking.ToTrack("plate", quads, tuning: null!, frames, 100, 100)!;

        track.Id.Should().BeEmpty();
        track.ShotId.Should().BeNull();
        track.Method.Should().Be("feature");
        track.Label.Should().Be("plate");
        track.StartSec.Should().Be(0);
        track.EndSec.Should().Be(0.3);
        track.Keyframes.Should().HaveCount(3);
        track.Keyframes[0].TimeSec.Should().Be(0);
        track.Keyframes[0].X0.Should().Be(0.105);
        track.Keyframes[0].Y0.Should().Be(0.105);
        track.Keyframes[1].X0.Should().Be(0.11);
        track.Keyframes[2].X0.Should().Be(0.115);
        track.MeanAreaRatio.Should().Be(0.64);
        track.MeanAspectRatio.Should().Be(1);
        track.Confidence.Should().Be(0.9);
        track.MotionClass.Should().Be("Moving");
    }

    [Fact]
    public void Chroma_plan_preserves_a_portrait_source_aspect()
    {
        var probe = new MediaProbeResult(12, 24, 1, 1080, 1920, null, null, null);

        ChromaSamplingPlan plan = ChromaInsertRegions.Plan(probe, new ChromaInsertRegionOptions());

        plan.GridWidth.Should().Be(202);
        plan.GridHeight.Should().Be(360);
        plan.SampleFps.Should().Be(24);
    }
}
