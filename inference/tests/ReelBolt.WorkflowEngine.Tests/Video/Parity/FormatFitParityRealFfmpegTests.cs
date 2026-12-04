#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.ChannelLayoutParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A run cut to a 9:16 format against the compile it stands in for, with real ffmpeg: the canvas is the same
/// size, the centre-cropped picture shows the same window (a two-colour source makes a wrongly placed crop
/// visible) and the black bars of a padded clip are the same black in both films.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class FormatFitParityRealFfmpegTests
{
    private const int CanvasWidth = 1080, CanvasHeight = 1920;
    private const double SampleAtSec = 1.0;

    private static byte[] RunBytes(string exe, params string[] args)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream output = new();
        p.StandardOutput.BaseStream.CopyTo(output);
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, error);
        return output.ToArray();
    }

    private static string Run(string exe, params string[] args) => System.Text.Encoding.UTF8.GetString(RunBytes(exe, args));

    private static void MakeHalfColourSource(string path)
    {
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-f", "lavfi", "-i", "color=c=0xc03020:s=320x180:r=30:d=6",
            "-f", "lavfi", "-i", "sine=frequency=300:sample_rate=48000:duration=6,volume=0.25",
            "-vf", "drawbox=x=160:y=0:w=160:h=180:color=0x2030c0:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-shortest", "-y", path
        ]);
    }

    private static (int Width, int Height) Size(string file)
    {
        string size = Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", file).Trim();
        string[] parts = size.Split(',');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    private static (int R, int G, int B) PatchMean(string file, int x, int y, int w, int h)
    {
        byte[] bytes = RunBytes("ffmpeg", "-hide_banner", "-nostdin", "-loglevel", "error", "-ss", SampleAtSec.ToString(CultureInfo.InvariantCulture), "-i", file,
            "-frames:v", "1", "-vf", $"crop={w}:{h}:{x}:{y},scale=1:1:flags=area,format=rgb24", "-f", "rawvideo", "-");
        return (bytes[0], bytes[1], bytes[2]);
    }

    private static void ShouldMatch((int R, int G, int B) compile, (int R, int G, int B) timeline, string what, int tolerance = 6)
    {
        Math.Abs(compile.R - timeline.R).Should().BeLessThanOrEqualTo(tolerance, $"{what}: red {compile} vs {timeline}");
        Math.Abs(compile.G - timeline.G).Should().BeLessThanOrEqualTo(tolerance, $"{what}: green {compile} vs {timeline}");
        Math.Abs(compile.B - timeline.B).Should().BeLessThanOrEqualTo(tolerance, $"{what}: blue {compile} vs {timeline}");
    }

    private static double Metric(string filter, string a, string b)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-hide_banner", "-nostdin", "-i", a, "-i", b, "-lavfi", filter, "-f", "null", "-" }) psi.ArgumentList.Add(arg);
        using Process process = Process.Start(psi)!;
        string output = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, output);
        return filter.StartsWith("ssim", StringComparison.Ordinal)
            ? double.Parse(output.Split("All:")[1].Split(' ')[0], CultureInfo.InvariantCulture)
            : double.Parse(output.Split("average:")[1].Split(' ')[0], CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task A_reframe_plus_a_non_native_format_measures_its_known_difference()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("reframe-fit-delta-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            MakeHalfColourSource(source);
            VideoReframe reframe = new(0, 0, 6,
            [
                new ReframeKeyframe(0, Zoom: 1.0),
                new ReframeKeyframe(3, Zoom: 1.6, Easing: ReframeEasing.EaseInOut)
            ]);
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with
            {
                OutputFormat = VideoOutputFormat.Vertical,
                OutputFit = VideoOutputFit.Crop,
                Reframes = [reframe],
                PrePaddingMs = 0,
                PostPaddingMs = 0
            };

            string compiled = await CompileAsync(work, source, ProgramLoudness.Off, configure: configure);
            FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await CompileAsync(work, source, ProgramLoudness.Off, writer: writer, configure: configure);
            string rendered = await RenderAsync(work, source, writer.Folded!, LastOutput, 2);

            double ssim = Metric("ssim", compiled, rendered);
            double psnr = Metric("psnr", compiled, rendered);
            ssim.Should().BeLessThan(0.75, $"a reframe plus a non-native format is not composed, measured SSIM {ssim:0.000}");
            psnr.Should().BeLessThan(16.0, $"a reframe plus a non-native format is not composed, measured PSNR {psnr:0.0} dB");
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }

    [Theory]
    [InlineData(VideoOutputFit.Crop, VideoCanvasFill.Black)]
    [InlineData(VideoOutputFit.Pad, VideoCanvasFill.Black)]
    [InlineData(VideoOutputFit.Pad, VideoCanvasFill.Blur)]
    public async Task A_vertical_run_matches_the_compiles_canvas_crop_window_and_bars(VideoOutputFit fit, VideoCanvasFill fill)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string work = Directory.CreateTempSubdirectory("format-fit-parity-").FullName;
        try
        {
            string source = Path.Combine(work, "source.mp4");
            MakeHalfColourSource(source);
            Func<VideoCompileStepConfig, VideoCompileStepConfig> configure = c => c with
            {
                OutputFormat = VideoOutputFormat.Vertical,
                OutputFit = fit,
                CanvasFill = fill,
                PrePaddingMs = 0,
                PostPaddingMs = 0
            };

            string compiled = await CompileAsync(work, source, ProgramLoudness.Off, configure: configure);
            FoldingWriter writer = new(new ShadowAnchorsRegistry());
            await CompileAsync(work, source, ProgramLoudness.Off, writer: writer, configure: configure);
            writer.Folded!.Settings.Width.Should().Be(CanvasWidth);
            writer.Folded!.Settings.Height.Should().Be(CanvasHeight);
            string rendered = await RenderAsync(work, source, writer.Folded!, LastOutput, 2);

            Size(compiled).Should().Be((CanvasWidth, CanvasHeight), "the compile's canvas");
            Size(rendered).Should().Be((CanvasWidth, CanvasHeight), "the timeline's canvas");

            int middleX = CanvasWidth / 2, middleY = CanvasHeight / 2;
            int barTolerance = 6;
            ShouldMatch(PatchMean(compiled, middleX - 50, middleY - 50, 100, 100), PatchMean(rendered, middleX - 50, middleY - 50, 100, 100), "the centre of the picture");
            ShouldMatch(PatchMean(compiled, 200, 40, 60, 60), PatchMean(rendered, 200, 40, 60, 60), "the top bar", barTolerance);
            ShouldMatch(PatchMean(compiled, 0, middleY - 30, 20, 60), PatchMean(rendered, 0, middleY - 30, 20, 60), "the left edge");
            ShouldMatch(PatchMean(compiled, CanvasWidth - 20, middleY - 30, 20, 60), PatchMean(rendered, CanvasWidth - 20, middleY - 30, 20, 60), "the right edge");

            if (fit == VideoOutputFit.Pad)
            {
                (int R, int G, int B) topBar = PatchMean(rendered, 200, 40, 60, 60);
                (int R, int G, int B) compileBar = PatchMean(compiled, 200, 40, 60, 60);
                if (fill == VideoCanvasFill.Black)
                {
                    topBar.Should().Be((0, 0, 0), "a black-filled pad's bar");
                    ShouldMatch(compileBar, topBar, "the top bar colour");
                }
                else
                {
                    (topBar.R + topBar.G + topBar.B).Should().BeGreaterThan(30, "the bar shows the blurred fill, never black");
                    ShouldMatch(compileBar, topBar, "the blurred bar colour", barTolerance);
                    ShouldMatch(PatchMean(compiled, middleX, 40, 60, 60), PatchMean(rendered, middleX, 40, 60, 60), "the blurred bar's seam", 21);
                }
            }
        }
        finally
        {
            Directory.Delete(work, true);
        }
    }
}
