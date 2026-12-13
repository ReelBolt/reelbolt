#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A real the render plan run (real ffmpeg) of one source with two DipCut seams on the single-pass select path, with
/// xfade hidden from the filter probe so the planner demotes the seams to DipCut. Each dip darkens only its own window.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class DipCutSelectPathRealFfmpegTests
{
    private static readonly Guid ProjectId = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private const string SourceKey = "projects/p/userFiles/dip.mp4";
    private const double SeamOne = 2.0;
    private const double SeamTwo = 4.0;

    private static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };


    [FfmpegFact]
    public void The_whole_program_fade_pair_blackens_the_film_and_fails_the_same_checks()
    {
        string root = NewRoot();
        try
        {
            string source = MakeSource(root);
            string old = Path.Combine(root, "old.mp4");
            Ff("-i", source, "-vf",
                "fade=t=out:st=1.7:d=0.3:color=black,fade=t=in:st=2:d=0.3:color=black,fade=t=out:st=3.7:d=0.3:color=black,fade=t=in:st=4:d=0.3:color=black",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "12", "-an", old);

            Action check = () => AssertDipsAreLocal(old, [SeamOne, SeamTwo]);

            check.Should().Throw<Exception>("the old chain keeps every frame outside the dip black");
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void AssertDipsAreLocal(string produced, IReadOnlyList<double> seamCentres)
    {
        foreach (double t in new[] { 0.5, 3.0, 5.7 })
            Luma(produced, t).Should().BeGreaterThan(40, $"the frame at {t} s lies outside every dip");
        foreach (double t in seamCentres)
            Luma(produced, t).Should().BeLessThan(20, $"the frame at the seam centre {t} s is black");
    }

    private static void AssertWindowEdgesAreSharp(string produced, double seamCentre, double halfWindow)
    {
        const double frame = 1.0 / 30;
        int framesPerHalf = (int)Math.Round(halfWindow / frame);

        double before = Luma(produced, seamCentre - halfWindow - frame);
        double after = Luma(produced, seamCentre + halfWindow + frame);
        double[] darkening = Enumerable.Range(0, framesPerHalf + 1).Select(k => Luma(produced, seamCentre - halfWindow + k * frame)).ToArray();
        double[] brightening = Enumerable.Range(0, framesPerHalf + 1).Select(k => Luma(produced, seamCentre + k * frame)).ToArray();

        before.Should().BeGreaterThan(65, "the frame just before the window is untouched");
        after.Should().BeGreaterThan(65, "the frame just after the window is untouched");
        for (int k = 1; k < darkening.Length; k++)
            darkening[k].Should().BeLessThanOrEqualTo(darkening[k - 1] + 2, $"frame {k} of the fade-out is not brighter than the one before");
        for (int k = 1; k < brightening.Length; k++)
            brightening[k].Should().BeGreaterThanOrEqualTo(brightening[k - 1] - 2, $"frame {k} of the fade-in is not darker than the one before");
        darkening[0].Should().BeGreaterThan(60, "the fade-out starts from the full picture");
        brightening[^1].Should().BeGreaterThan(60, "the fade-in ends on the full picture");
    }

    private static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "dip-select-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }

    private static string MakeSource(string root)
    {
        string source = Path.Combine(root, "red.mp4");
        Ff("-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=10", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "12", "-an", source);
        return source;
    }


    private sealed class XfadeHidingRunner(IVideoToolRunner inner) : IVideoToolRunner
    {
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, priority));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine));

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Hide(args, inner.RunFfmpegAsync(args, timeout, ct, onStdOutLine, priority));

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => inner.RunFfprobeAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => inner.RunFfprobeAsync(args, timeout, ct, priority);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
            workspace.RunFfmpegAsync(args, timeout, ct);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) =>
            workspace.RunFfmpegAsync(args, timeout, ct, onStdOutLine);

        private static async Task<VideoToolResult> Hide(IReadOnlyList<string> args, Task<VideoToolResult> run)
        {
            VideoToolResult result = await run;
            bool filterListing = args.Contains("-filters");
            return filterListing
                ? result with { StdOut = string.Join('\n', result.StdOut.Split('\n').Where(l => !l.Contains("xfade", StringComparison.Ordinal))) }
                : result;
        }
    }

    private static double Luma(string path, double atSec)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-ss", atSec.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", path, "-frames:v", "1", "-vf", "scale=1:1", "-pix_fmt", "gray", "-f", "rawvideo", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream buffer = new();
        p.StandardOutput.BaseStream.CopyTo(buffer);
        p.WaitForExit();
        buffer.Length.Should().Be(1, p.StandardError.ReadToEnd());
        return buffer.ToArray()[0];
    }

    private static void Ff(params string[] args)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, stderr);
    }
}
