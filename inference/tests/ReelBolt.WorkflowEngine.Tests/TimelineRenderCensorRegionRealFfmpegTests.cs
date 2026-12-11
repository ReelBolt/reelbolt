#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A tracked-object censor carried as a labelled region, rendered against the compile's own censor builder through the REAL ffmpeg: the carried box is
/// filled at the same frames in both pictures and the rest of the frame is untouched within a two-compile baseline. Skipped, visibly, where no ffmpeg
/// is on PATH.
/// </summary>
public sealed class TimelineRenderCensorRegionRealFfmpegTests : IDisposable
{
    private const int W = 320;
    private const int H = 180;
    private const int Fps = 30;
    private const int Seconds = 3;

    private static readonly Guid ProjectId = Guid.Parse("16161616-1616-4616-8616-161616161616");
    private static readonly EditTimelineSettings Settings = new(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tl-censor-region-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<AssetRef, LocalAsset> _assets = [];

    public TimelineRenderCensorRegionRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Tracked(double X0, double X1, double Y0, double Y1, double DxPerFrame);

    private static readonly Tracked Box = new(40, 120, 60, 120, 4);

    private static AnchorCensorRegion CarriedRegion() =>
        new("censor:r1:0", "plate", "Fill", 0.25, 0, 0, 1.0, 2.0, Fps, 1,
            [.. Enumerable.Range(0, Fps).Select(i => new AnchorCensorBox(
                i, Box.X0 + i * Box.DxPerFrame, Box.Y0, Box.X1 + i * Box.DxPerFrame, Box.Y0,
                Box.X1 + i * Box.DxPerFrame, Box.Y1, Box.X0 + i * Box.DxPerFrame, Box.Y1))]);

    private static string Censoring() => """{"version":1,"censorLabels":["plate"],"censorStyle":"Fill","censorPadding":0.25}""";

    private EditTimeline Head(AssetRef asset) =>
        new(Guid.NewGuid(), ProjectId, "run", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "film", 0, Seconds * Fps, asset)])],
            [], null, null);

    private static string CompileOutput(AssetRef asset)
    {
        CensorPlacement[] placements = [new(0, 0, Seconds, 0, Seconds, 1, asset)];
        JsonObject output = new()
        {
            ["censorRegions"] = 1,
            ["censorWindows"] = RunTimelineCensorGuard.WindowsNode([new CensorWindow(0, 1.0, 2.0)]),
            ["censorPlacements"] = RunTimelineCensorGuard.PlacementsNode(placements),
            ["censorPlacementsSha256"] = RunTimelineCensorGuard.PlacementsSha(placements),
            ["censorFps"] = (double)Fps,
            ["censorTimelineComplete"] = true
        };
        RunTimelineCensorRegions.Write(output, new AnchorCensorPlan(W, H, [CarriedRegion()]));
        return output.ToJsonString();
    }

    private static CensorClearance Clearance(EditTimeline head)
    {
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With(Censoring()) };
        TimelineBatch own = new(Guid.NewGuid(), head.Id, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 5, 1, 0,
            [new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1"], new Dictionary<string, string>(), "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), compile.Id)]);
        CensorDecision decision = RunTimelineCensorGuard.Decide(
            [compile], _ => CompileOutput(Media(head)), head, 7, [own], new Dictionary<long, EditTimeline> { [5] = head });
        decision.Refused.Should().BeFalse();
        decision.Clearance!.Regions.Should().ContainSingle("the target is carried as a labelled region");
        decision.Clearance.Windows.Should().BeEmpty("the carried region covers the window");
        return decision.Clearance;
    }

    private static AssetRef Media(EditTimeline head) =>
        head.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single().AssetRef;

    [FfmpegFact]
    public async Task The_carried_box_is_obscured_at_the_same_frames_as_the_compile_and_the_rest_is_untouched()
    {
        AssetRef asset = Source();
        EditTimeline head = Head(asset);
        CensorClearance clearance = Clearance(head);

        string timeline = await RenderTimeline(head, clearance);
        string compileA = RenderCompile(asset, "a");
        string compileB = RenderCompile(asset, "b");

        double baseline = MeanDiff(compileA, compileB, Whole(), 1.5);
        baseline.Should().BeLessThan(1.0, "two compiles of the same input are the baseline");

        double outside = MeanDiff(compileA, timeline, OutsideTheBox(), 1.5);
        outside.Should().BeLessThan(3.0, "the rest of the frame is untouched within the baseline (the timeline encodes twice)");

        foreach (double at in new[] { 1.1, 1.5, 1.9 })
        {
            Rect box = BoxAt(at);
            MeanLuma(compileA, box, at).Should().BeLessThan(12, $"the compile fills the tracked box at {at} s");
            MeanLuma(timeline, box, at).Should().BeLessThan(12, $"the timeline fills the tracked box at {at} s: no unblanked footage");
            MeanLuma(timeline, Outside(box), at).Should().BeGreaterThan(20, $"the rest of the frame shows the picture at {at} s");
        }
    }

    [FfmpegFact]
    public async Task A_ranged_preview_over_the_window_is_blank_and_a_preview_over_no_censor_is_untouched()
    {
        AssetRef asset = Source();
        EditTimeline head = Head(asset);
        CensorClearance clearance = Clearance(head);

        string censoredPreview = await RenderTimeline(head, clearance, new TimelineRenderRange(15, 75));
        MeanLuma(censoredPreview, Whole(), 0.75).Should().BeLessThan(12, "the preview frame at 0.75 s is film 1.25 s, inside the carried window: no unblanked footage");

        string plainPreview = await RenderTimeline(head, StoredClearance.For(head), new TimelineRenderRange(15, 75));
        MeanLuma(plainPreview, Whole(), 0.75).Should().BeGreaterThan(20, "a preview of a film with no censor is untouched");
    }

    [FfmpegFact]
    public async Task The_carried_region_moves_with_the_object_and_leaves_the_place_it_left_visible()
    {
        AssetRef asset = Source();
        EditTimeline head = Head(asset);
        string timeline = await RenderTimeline(head, Clearance(head));

        Rect early = BoxAt(1.1), late = BoxAt(1.9);
        MeanLuma(timeline, early, 1.1).Should().BeLessThan(12, "the box is filled where the object is at 1.1 s");
        MeanLuma(timeline, early, 1.9).Should().BeGreaterThan(20, "where the object has left, the picture is visible again");
        MeanLuma(timeline, late, 1.9).Should().BeLessThan(12);
    }

    private static Rect BoxAt(double atSec) => new((int)(Box.X0 + (atSec - 1) * Fps * Box.DxPerFrame), (int)Box.Y0, (int)(Box.X1 - Box.X0), (int)(Box.Y1 - Box.Y0));

    private static Rect Whole() => new(0, 0, W, H);

    private static Rect Outside(Rect box) => new(box.X + box.W + 8, 0, W - (box.X + box.W) - 8, H);

    private static Rect OutsideTheBox() => new((int)(Box.X1 + (Fps - 1) * Box.DxPerFrame) + 8, 8, W - (int)(Box.X1 + (Fps - 1) * Box.DxPerFrame) - 16, H - 16);

    private AssetRef Source()
    {
        string path = Path.Combine(_work, "src-" + Guid.NewGuid().ToString("N") + ".mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
            $"testsrc2=s={W}x{H}:r={Fps}:d={Seconds},noise=alls=8:allf=t+u",
            "-pix_fmt", "yuv420p", "-c:v", "libx264", "-crf", "8", "-g", "15", path]);
        AssetRef asset = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        _assets[asset] = new LocalAsset(path, $"src|{Guid.NewGuid():N}", new MediaProbeResult(Seconds, Fps, 1, W, H, "h264", null, null));
        return asset;
    }

    private async Task<string> RenderTimeline(EditTimeline doc, CensorClearance clearance, TimelineRenderRange? range = null)
    {
        FfmpegVideoToolRunner runner = new(
            new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "timeline-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = clearance };
        TimelineRenderStepConfig config = new(doc.Id, Preset: TimelineRenderPreset.Master, Range: range);
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, config, _assets, output, env, CancellationToken.None);
        File.Exists(output).Should().BeTrue();
        return output;
    }

    private string RenderCompile(AssetRef asset, string suffix)
    {
        string output = Path.Combine(_work, $"compile-{suffix}-{Guid.NewGuid().ToString("N")}.mp4");
        ResolvedCensorRegion region = new(
            "r1", "plate", 1.0, 2.0,
            [.. Enumerable.Range(0, Fps).Select(i => new InsertQuadFrame(
                i, Box.X0 + i * Box.DxPerFrame, Box.Y0, Box.X1 + i * Box.DxPerFrame, Box.Y0,
                Box.X1 + i * Box.DxPerFrame, Box.Y1, Box.X0 + i * Box.DxPerFrame, Box.Y1))],
            Fps, 1, 0.25, 0);
        string chain = CensorFilterBuilder.BuildFilterChain("[0:v]", [region], W, H, CensorStyle.Fill, "[vout]", Seconds);
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-i", _assets[asset].LocalPath, "-filter_complex", chain, "-map", "[vout]",
            "-an", "-c:v", "libx264", "-preset", "slow", "-crf", "14", "-pix_fmt", "yuv420p", "-r", $"{Fps}", output]);
        return output;
    }

    private readonly record struct Rect(int X, int Y, int W, int H);

    private static double MeanDiff(string a, string b, Rect r, double atSec)
    {
        byte[] fa = Frame(a, atSec), fb = Frame(b, atSec);
        double sum = 0;
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                int i = (y * W + x) * 3;
                sum += Math.Abs(fa[i] - fb[i]) + Math.Abs(fa[i + 1] - fb[i + 1]) + Math.Abs(fa[i + 2] - fb[i + 2]);
            }

        return sum / (r.W * r.H * 3.0);
    }

    private static double MeanLuma(string video, Rect r, double atSec)
    {
        byte[] f = Frame(video, atSec);
        double sum = 0;
        for (int y = r.Y; y < r.Y + r.H; y++)
            for (int x = r.X; x < r.X + r.W; x++)
            {
                int i = (y * W + x) * 3;
                sum += 0.299 * f[i] + 0.587 * f[i + 1] + 0.114 * f[i + 2];
            }

        return sum / (r.W * r.H);
    }

    private static byte[] Frame(string video, double atSec)
    {
        byte[] frame = RunBytes("ffmpeg", ["-hide_banner", "-loglevel", "error", "-ss", atSec.ToString("R", CultureInfo.InvariantCulture), "-i", video,
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
        frame.Length.Should().Be(W * H * 3);
        return frame;
    }

    private static string Run(string tool, IEnumerable<string> args) => System.Text.Encoding.UTF8.GetString(RunBytes(tool, args));

    private static byte[] RunBytes(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        using MemoryStream stdout = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        string stderr = process.StandardError.ReadToEnd();
        copy.Wait(60_000);
        process.WaitForExit(60_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.ToArray();
    }
}
