#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CameraProfileRenderRealFfmpegTests
{
    private static async Task<(PlanToRenderRun Run, string Delivered)> RenderAsync(string source, IReadOnlyDictionary<int, string>? profiles, MediaProbeResult plannerProbe)
    {
        VideoAnalysisArtifact artifact = ReelCompileFixture.SingleSourceArtifact(2.0, 320, 180);
        FamilyRenderFixture fixture = new(artifact)
        {
            Config = c => c with { PrePaddingMs = 0, PostPaddingMs = 0, SourceInputProfiles = profiles },
            ProbeHook = _ => plannerProbe,
            RealSource = _ => source
        };
        PlanToRenderRun run = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        string kept = Path.Combine(Path.GetDirectoryName(source)!, "delivered-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.Copy(run.Delivered!, kept);
        fixture.Dispose();
        return (run, kept);
    }

    [FfmpegFact]
    public async Task An_explicit_profile_converts_the_source_tags_the_output_and_is_reported_only_when_applied()
    {
        // Given a flat grey source and a run that names appleLog
        string root = Path.Combine(Path.GetTempPath(), "src-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "log.mp4");
            Ff("-f", "lavfi", "-i", "gradients=size=320x180:rate=30:duration=2:c0=0x6a6a6a:c1=0x8a8a8a:nb_colors=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "12", "-c:a", "aac", "-shortest", source);
            MediaProbeResult plain = new(2, 30, 1, 320, 180, "h264", "aac", 48000);

            // When it is rendered with and without the profile
            (PlanToRenderRun plainRun, string plainOut) = await RenderAsync(source, null, plain);
            (PlanToRenderRun profiledRun, string profiledOut) = await RenderAsync(source, new Dictionary<int, string> { [0] = "appleLog" }, plain);

            // Then only the profiled run reports and moves greys
            plainRun.PlanOutput.TryGetProperty("meta", out _).Should().BeFalse("a run that names no profile keeps its exact output JSON");
            plainRun.PlanOutput.TryGetProperty("warnings", out _).Should().BeFalse();
            JsonElement applied = profiledRun.PlanOutput.GetProperty("meta").GetProperty("inputProfiles");
            applied.GetArrayLength().Should().Be(1);
            applied[0].GetProperty("sourceIndex").GetInt32().Should().Be(0);
            applied[0].GetProperty("profile").GetString().Should().Be("appleLog");
            applied[0].GetProperty("source").GetString().Should().Be("explicit");
            Math.Abs(MeanLuma(plainOut) - MeanLuma(profiledOut)).Should().BeGreaterThan(3, "the profile table moves log mid-greys");
            Probe(profiledOut, "color_transfer").Should().Be("bt709");
            Probe(profiledOut, "color_space").Should().Be("bt709");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [FfmpegFact]
    public async Task An_hdr_source_ignores_the_profile_with_a_warning_and_records_nothing_applied()
    {
        // Given an HLG source and a run that names appleLog
        string root = Path.Combine(Path.GetTempPath(), "src-profile-hdr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "hlg.mp4");
            Ff("-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
                "-vf", "setparams=colorspace=bt2020nc:color_primaries=bt2020:color_trc=arib-std-b67", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "20", "-c:a", "aac", "-shortest", source);
            MediaProbeResult hdr = new(2, 30, 1, 320, 180, "h264", "aac", 48000, ColorTransfer: "arib-std-b67", ColorPrimaries: "bt2020", ColorSpace: "bt2020nc");

            // When it is rendered
            (PlanToRenderRun run, _) = await RenderAsync(source, new Dictionary<int, string> { [0] = "appleLog" }, hdr);

            // Then nothing is applied and the plan warns
            run.PlanOutput.TryGetProperty("meta", out _).Should().BeFalse("nothing was applied to an HDR source");
            run.PlanOutput.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()).Should().Contain("camera_profile_ignored_hdr");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static string Probe(string path, string entry) => Run("ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries", $"stream={entry}", "-of", "default=nw=1:nk=1", path).Trim();

    private static double MeanLuma(string path)
    {
        string text = Run("ffmpeg", "-hide_banner", "-i", path, "-vf", "signalstats,metadata=print:key=lavfi.signalstats.YAVG:file=-", "-f", "null", "-");
        List<double> values = [.. text.Split('\n').Where(l => l.Contains("YAVG=", StringComparison.Ordinal)).Select(l => double.Parse(l[(l.IndexOf('=') + 1)..].Trim(), CultureInfo.InvariantCulture))];
        values.Should().NotBeEmpty();
        return values.Average();
    }

    private static void Ff(params string[] args) => Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", .. args]);

    private static string Run(string exe, params string[] args)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, stderr);
        return stdout;
    }
}
