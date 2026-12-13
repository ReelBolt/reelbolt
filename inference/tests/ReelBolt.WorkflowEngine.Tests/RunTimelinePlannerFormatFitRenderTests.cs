#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Tests.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private const int FormatFitWidth = 1080, FormatFitHeight = 1920;
    private static readonly (int R, int G, int B) FormatFitRed = (0xc0, 0x30, 0x20), FormatFitBlue = (0x20, 0x30, 0xc0);

    private static string FormatFitHalfColourSource(MultiSourceFilmMedia.Work work)
    {
        string path = work.File("source.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", "color=c=0xc03020:s=320x180:r=30:d=6",
            "-f", "lavfi", "-i", "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25",
            "-vf", "drawbox=x=160:y=0:w=160:h=180:color=0x2030c0:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-shortest", "-y", path
        ]);
        return path;
    }

    private static async Task<MultiSourceFilm> FormatFitRunAsync(MultiSourceFilmMedia.Work work, Func<RunTimelineStepConfig, RunTimelineStepConfig> configure)
    {
        string source = FormatFitHalfColourSource(work);
        VideoAnalysisArtifact artifact = MultiSourceArtifact([("s0", 0.0, 6.0)], 6);
        MultiSourceFilm film = await MultiSourcePlanAndRenderAsync(work, artifact, MultiSourceDecision(("s0", "")),
            new Dictionary<Guid, string> { [MultiSourceFilmFile] = source }, c => configure(c with { PrePaddingMs = 0, PostPaddingMs = 0 }));
        MultiSourceAssertRendered(film);
        return film;
    }

    private static void FormatFitNear((int R, int G, int B) seen, (int R, int G, int B) expected, string what, int tolerance = 24)
    {
        string because = $"{what}: seen {seen}, expected {expected}";
        Math.Abs(seen.R - expected.R).Should().BeLessThanOrEqualTo(tolerance, because);
        Math.Abs(seen.G - expected.G).Should().BeLessThanOrEqualTo(tolerance, because);
        Math.Abs(seen.B - expected.B).Should().BeLessThanOrEqualTo(tolerance, because);
    }

    private static (int R, int G, int B) FormatFitPatch(string film, int x, int y, int w, int h, double at = 1.0) =>
        MultiSourceFilmMedia.PatchMean(film, at, x, y, w, h);

    [X264Fact]
    public async Task Plan_to_render_a_reframe_over_a_vertical_format_zooms_inside_the_canvas_crop()
    {
        // Given a half red, half blue source with a zoom in
        using MultiSourceFilmMedia.Work work = new();
        VideoReframe reframe = new(0, 0, 6, [new ReframeKeyframe(0, Zoom: 1.0), new ReframeKeyframe(3, Zoom: 1.6, Easing: ReframeEasing.EaseInOut)]);

        // When the plan is rendered to a vertical canvas
        MultiSourceFilm film = await FormatFitRunAsync(work, c => c with { OutputFormat = VideoOutputFormat.Vertical, OutputFit = VideoOutputFit.Crop, Reframes = [reframe] });

        // Then the canvas holds the zoomed middle of the picture
        MultiSourceFilmMedia.Size(film.Path!).Should().Be((FormatFitWidth, FormatFitHeight), "the vertical canvas");
        (int R, int G, int B) centre = FormatFitPatch(film.Path!, FormatFitWidth / 2 - 50, FormatFitHeight / 2 - 50, 100, 100);
        centre.R.Should().BeGreaterThan(60, $"the centre straddles the red half: {centre}");
        centre.B.Should().BeGreaterThan(60, $"the centre straddles the blue half: {centre}");
        FormatFitNear(FormatFitPatch(film.Path!, 20, FormatFitHeight / 2 - 30, 40, 60), FormatFitRed, "the left of the zoomed picture");
        FormatFitNear(FormatFitPatch(film.Path!, FormatFitWidth - 60, FormatFitHeight / 2 - 30, 40, 60, at: 4.0), FormatFitBlue, "the right of the zoomed picture");
    }

    [X264Theory]
    [InlineData(VideoOutputFit.Crop, VideoCanvasFill.Black)]
    [InlineData(VideoOutputFit.Pad, VideoCanvasFill.Black)]
    [InlineData(VideoOutputFit.Pad, VideoCanvasFill.Blur)]
    public async Task Plan_to_render_a_vertical_run_lays_the_canvas_crop_window_and_bars(VideoOutputFit fit, VideoCanvasFill fill)
    {
        // Given a half red, half blue source
        using MultiSourceFilmMedia.Work work = new();

        // When the plan is rendered to a vertical canvas
        MultiSourceFilm film = await FormatFitRunAsync(work, c => c with { OutputFormat = VideoOutputFormat.Vertical, OutputFit = fit, CanvasFill = fill });

        // Then the canvas, window and bars are the fit's
        film.Run.Document!.Settings.Width.Should().Be(FormatFitWidth);
        film.Run.Document.Settings.Height.Should().Be(FormatFitHeight);
        MultiSourceFilmMedia.Size(film.Path!).Should().Be((FormatFitWidth, FormatFitHeight), "the timeline's canvas");
        int middleX = FormatFitWidth / 2, middleY = FormatFitHeight / 2;
        (int R, int G, int B) centre = FormatFitPatch(film.Path!, middleX - 50, middleY - 50, 100, 100);
        centre.R.Should().BeGreaterThan(60, $"the centre straddles the red half: {centre}");
        centre.B.Should().BeGreaterThan(60, $"the centre straddles the blue half: {centre}");
        FormatFitNear(FormatFitPatch(film.Path!, 0, middleY - 30, 20, 60), FormatFitRed, "the left edge");
        FormatFitNear(FormatFitPatch(film.Path!, FormatFitWidth - 20, middleY - 30, 20, 60), FormatFitBlue, "the right edge");
        (int R, int G, int B) topBar = FormatFitPatch(film.Path!, 200, 40, 60, 60);
        if (fit == VideoOutputFit.Crop)
            FormatFitNear(topBar, FormatFitRed, "a crop fills the top with the picture");
        else if (fill == VideoCanvasFill.Black)
            topBar.Should().Be((0, 0, 0), "a black-filled pad's bar");
        else
            (topBar.R + topBar.G + topBar.B).Should().BeGreaterThan(30, "the bar shows the blurred fill, never black");
    }
}
