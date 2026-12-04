using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>Real ffmpeg on tiny generated clips (lavfi). Returns early where ffmpeg or libx264 is not on this host.</summary>
public class ParityFactMeasurerTests
{
    private static string? Ffmpeg(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("ffmpeg", "-hide_banner -nostdin -loglevel error " + args)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? null : err;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ex.Message;
        }
    }

    internal static string? MissingFfmpegReason()
    {
        try
        {
            var psi = new ProcessStartInfo("ffmpeg", "-hide_banner -encoders") { RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Contains("libx264", StringComparison.Ordinal) && o.Contains(" aac ", StringComparison.Ordinal)
                ? null
                : "this ffmpeg has no libx264 or aac encoder";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "ffmpeg is not on PATH; this test runs the real binary.";
        }
    }

    // A test pattern then colour bars, 1.5 s each: one hard cut at 1.5 s, a 1 kHz tone underneath.
    private static void TwoColourClip(string path) =>
        Ffmpeg($"-f lavfi -i testsrc2=s=160x90:r=25:d=1.5 -f lavfi -i smptebars=s=160x90:r=25:d=1.5 " +
               $"-f lavfi -i sine=frequency=1000:sample_rate=48000:duration=3 " +
               $"-filter_complex \"[0:v][1:v]concat=n=2:v=1:a=0[v]\" -map \"[v]\" -map 2:a -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest -y \"{path}\"")
            .Should().BeNull();

    private static void SilentTestsrc(string path) =>
        Ffmpeg($"-f lavfi -i testsrc2=s=160x90:r=25:d=5 -c:v libx264 -pix_fmt yuv420p -an -y \"{path}\"").Should().BeNull();

    [ParityFfmpegFact]
    public async Task Measures_duration_cut_and_loudness_of_a_generated_clip()
    {
        string dir = Directory.CreateTempSubdirectory("parity-test-").FullName;
        try
        {
            string clip = Path.Combine(dir, "a.mp4");
            TwoColourClip(clip);

            var facts = await ParityFactMeasurer.CreateDefault().MeasureAsync(clip);

            facts.DurationSec.Should().BeApproximately(3, 0.2);
            facts.FrameRate.Should().BeApproximately(25, 0.01);
            facts.CutTimesSec.Should().ContainSingle().Which.Should().BeApproximately(1.5, 0.1);
            facts.Loudness.Should().NotBeNull();
            facts.Loudness!.HasAudioTrack.Should().BeTrue();
            facts.Loudness.IntegratedLufs.Should().NotBeNull();
            facts.FrameContrastSpread.Should().NotBeNull();
            facts.FrozenRuns.Should().NotBeNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [ParityFfmpegFact]
    public async Task Same_clip_twice_is_faithful_and_a_different_clip_is_not()
    {
        string dir = Directory.CreateTempSubdirectory("parity-test-").FullName;
        try
        {
            string a = Path.Combine(dir, "a.mp4"), b = Path.Combine(dir, "b.mp4"), c = Path.Combine(dir, "c.mp4");
            TwoColourClip(a);
            File.Copy(a, b);
            SilentTestsrc(c);

            var same = await ParityCorpusRunner.RunVideosAsync("same", a, b, Path.Combine(dir, "out"));
            same.Facts.Should().OnlyContain(f => f.Verdict == ParityVerdict.Faithful);
            File.Exists(Path.Combine(dir, "out", "same.parity.md")).Should().BeTrue();
            File.Exists(Path.Combine(dir, "out", "same.compile.json")).Should().BeTrue();

            var diff = await ParityCorpusRunner.RunVideosAsync("diff", a, c, Path.Combine(dir, "out"));
            diff.Facts.Single(f => f.Fact == "duration").Verdict.Should().Be(ParityVerdict.Missing);
            diff.Facts.Single(f => f.Fact == "loudness").Verdict.Should().Be(ParityVerdict.Missing);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Missing_file_throws()
    {
        var act = () => ParityFactMeasurer.CreateDefault().MeasureAsync("/nonexistent/film.mp4");
        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [ParityOperatorFact("PARITY_COMPILE_VIDEO", "PARITY_SHADOW_VIDEO", "PARITY_OUT_DIR")]
    public async Task Operator_run_over_two_videos_writes_the_report()
    {
        string runId = Environment.GetEnvironmentVariable("PARITY_RUN_ID") is { Length: > 0 } id ? id : "run";
        string[]? features = Environment.GetEnvironmentVariable("PARITY_FEATURES")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        await ParityCorpusRunner.RunVideosAsync(
            runId, Environment.GetEnvironmentVariable("PARITY_COMPILE_VIDEO")!, Environment.GetEnvironmentVariable("PARITY_SHADOW_VIDEO")!,
            Environment.GetEnvironmentVariable("PARITY_OUT_DIR")!, exercisedFeatures: features);
    }

    // Rule 2 at the measurer: the ffmpeg exit code and timeout are read, and a failure is carried with its reason.
    [Theory]
    [InlineData(1, false, "exited with code 1")]
    [InlineData(0, true, "timed out")]
    [InlineData(0, false, "no integrated loudness")]
    public async Task A_failed_or_unparseable_loudness_pass_is_recorded_as_unmeasured_with_the_reason(int exit, bool timedOut, string reason)
    {
        string dir = Directory.CreateTempSubdirectory("parity-test-").FullName;
        try
        {
            string clip = Path.Combine(dir, "a.mp4");
            File.WriteAllBytes(clip, new byte[] { 0 });
            var runner = new Mock<IVideoToolRunner>();
            runner.Setup(r => r.RunFfmpegAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(exit, "", exit == 0 && !timedOut ? "nothing useful" : "boom", timedOut));
            var probe = new Mock<IMediaProbe>();
            probe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MediaProbeResult(3, 25, 1, 160, 90, "h264", "aac", 48000));
            var shots = new Mock<IShotDetector>();
            shots.Setup(s => s.DetectShotsAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<(double StartSec, double EndSec)> { (0, 3) });
            var sampler = new Mock<IFrameGridSampler>();
            sampler.Setup(s => s.SampleAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<double>(), It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<double>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FrameGridResult(new byte[2 * 2 * 3], 2, 2, 2, 1));

            var facts = await new ParityFactMeasurer(runner.Object, probe.Object, shots.Object, sampler.Object).MeasureAsync(clip);

            facts.Loudness.Should().BeNull();
            facts.Unmeasured.Should().ContainKey("loudness").WhoseValue.Should().Contain(reason);
            ParityComparer.Compare("r", facts, facts).Facts.Single(f => f.Fact == "loudness").Verdict.Should().Be(ParityVerdict.Missing);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Contrast_is_the_median_of_frames_so_one_dark_frame_does_not_pin_it()
    {
        // Three frames of a 2x2 grid: a high-spread frame (0,255), the same, and a flat black one.
        static byte[] Frame(params byte[] px) => px.SelectMany(v => new[] { v, v, v }).ToArray();
        byte[] data = [.. Frame(0, 0, 255, 255), .. Frame(0, 0, 255, 255), .. Frame(0, 0, 0, 0)];
        var grid = new FrameGridResult(data, 2, 2, 2, 3);
        ParityFactMeasurer.MedianFrameContrastSpread(grid).Should().BeGreaterThan(5);
    }
}

/// <summary>A test that needs a real ffmpeg with libx264 and aac: skipped, with the reason shown, where this host has none.</summary>
[AttributeUsage(AttributeTargets.Method)]
public class ParityFfmpegFactAttribute : FactAttribute
{
    public ParityFfmpegFactAttribute()
    {
        string? missing = ParityFactMeasurerTests.MissingFfmpegReason();
        if (missing is not null)
        {
            Skip = missing;
        }
    }
}
