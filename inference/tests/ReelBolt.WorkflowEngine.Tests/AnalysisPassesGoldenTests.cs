using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Events;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Pins what the provider-free analysis passes produce for one synthetic clip (three solid colour shots, a tone, a silence, a tone):
/// the shot spans, the silence spans, the probe and the full event set, written as JSON to <c>analysis-passes.golden.json</c>.
/// Regenerate with <c>UPDATE_ANALYSIS_PASSES_GOLDEN=1</c> only when the analysis output is meant to change.
/// </summary>
public class AnalysisPassesGoldenTests : IDisposable
{
    private const string UpdateVariable = "UPDATE_ANALYSIS_PASSES_GOLDEN";
    private const string GoldenFile = "analysis-passes.golden.json";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "analysis-golden-" + Guid.NewGuid().ToString("N"));

    public AnalysisPassesGoldenTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string MakeClip()
    {
        string path = Path.Combine(_dir, "clip.mp4");
        ProcessStartInfo info = new("ffmpeg")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (string arg in new[]
        {
            "-y", "-v", "error",
            "-f", "lavfi", "-i", "color=c=red:s=320x180:r=25:d=1.2",
            "-f", "lavfi", "-i", "color=c=blue:s=320x180:r=25:d=1.2",
            "-f", "lavfi", "-i", "color=c=green:s=320x180:r=25:d=1.2",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=1.2:sample_rate=44100",
            "-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono:d=1.2",
            "-f", "lavfi", "-i", "sine=frequency=880:duration=1.2:sample_rate=44100",
            "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v];[3:a][4:a][5:a]concat=n=3:v=0:a=1[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "18",
            "-g", "25", "-c:a", "aac", "-b:a", "96k", "-ac", "1", path,
        })
        {
            info.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0);
        return path;
    }

    private static string GoldenPath()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "inference", "ReelBolt.sln")))
            dir = Path.GetDirectoryName(dir);
        dir.Should().NotBeNull("the test runs inside the repository");
        return Path.Combine(dir!, "inference", "tests", "ReelBolt.WorkflowEngine.Tests", "TestData", GoldenFile);
    }

    [FfmpegToolsFact]
    public async Task The_provider_free_passes_produce_the_pinned_artifact_parts()
    {
        string clip = MakeClip();
        VideoEditingOptions editing = new() { MaxConcurrentJobs = 1, DerivativeMaxConcurrentJobs = 1 };
        IOptions<VideoEditingOptions> options = Options.Create(editing);
        FfmpegVideoToolRunner runner = new(editing, NullLogger<FfmpegVideoToolRunner>.Instance);
        FfprobeMediaProbe probe = new(runner, editing, NullLogger<FfprobeMediaProbe>.Instance);
        FfmpegShotDetector shots = new(runner, options.Value, NullLogger<FfmpegShotDetector>.Instance);
        FfmpegSilenceDetector silence = new(runner, options.Value, NullLogger<FfmpegSilenceDetector>.Instance);
        VideoEventDetector events = new(new FrameSignalSampler(options.Value, NullLogger<FrameSignalSampler>.Instance), silence, options.Value, NullLogger<VideoEventDetector>.Instance);

        MediaProbeResult probed = await probe.ProbeAsync(clip, CancellationToken.None);
        IReadOnlyList<(double StartSec, double EndSec)> shotSpans = await shots.DetectShotsAsync(clip, 0.3, probed.DurationSec, CancellationToken.None);
        IReadOnlyList<(double StartSec, double EndSec)> silenceSpans = await silence.DetectAsync(clip, -40, 0.3, probed.DurationSec, CancellationToken.None);
        using LocalMediaWorkspaceLease lease = LocalMediaWorkspaceLease.For(clip, runner);
        VideoEventSet eventSet = await events.DetectAsync(lease.Workspace, lease.VirtualPath, probed, ct: CancellationToken.None);

        string actual = JsonSerializer.Serialize(
            new
            {
                probe = new { probed.DurationSec, probed.FpsNum, probed.FpsDen, probed.Width, probed.Height, probed.VideoCodec, probed.AudioCodec, probed.AudioChannels },
                shots = shotSpans.Select(s => new[] { s.StartSec, s.EndSec }),
                silence = silenceSpans.Select(s => new[] { s.StartSec, s.EndSec }),
                events = eventSet,
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });

        string golden = GoldenPath();
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            File.WriteAllText(golden, actual + "\n");
        }

        File.ReadAllText(golden).TrimEnd().Should().Be(actual.TrimEnd());
    }

    private sealed class LocalMediaWorkspaceLease : IDisposable
    {
        private LocalMediaWorkspaceLease(IMediaWorkspace workspace, string virtualPath)
        {
            Workspace = workspace;
            VirtualPath = virtualPath;
        }

        public IMediaWorkspace Workspace { get; }

        public string VirtualPath { get; }

        public static LocalMediaWorkspaceLease For(string clip, IVideoToolRunner runner) =>
            new(LocalMediaWorkspace.ForLocalFile(clip, runner), Path.GetFileName(clip));

        public void Dispose() => (Workspace as IDisposable)?.Dispose();
    }
}
