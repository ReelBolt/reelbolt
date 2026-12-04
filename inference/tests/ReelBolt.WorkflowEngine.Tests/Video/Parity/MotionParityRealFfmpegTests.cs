#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The compile's keyframed reframe against the run timeline's, with real ffmpeg on a small moving source. The compile path is the
/// compile's own <see cref="ReframeFilterBuilder.ZoompanStage"/> over the source; the timeline path is the compile's resolved
/// reframe through the fold, rendered by the region builder, which lays the same <c>fps,zoompan</c> crop on the clip's source
/// window (MediaClip.ReframeZoompan) before the fit. Two compiles of the same input are the baseline; a frame is compared with
/// the compile frame at its own time and at the two frames beside it, so a one-frame slip shows.
/// </summary>
public class MotionParityRealFfmpegTests
{
    private const int W = 320, H = 180, Fps = 30;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000021");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile);
    private static readonly TranslatorAuthor Author = ShadowTimelineTests.Author;

    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(3, Fps, 1, W, H, "h264", null);
        return new VideoAnalysisArtifact(
            2, media, [new("s1", 0, 3)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
    }

    private static VideoReframe Move() => new(
        0, 0.8, 1.8,
        [
            new ReframeKeyframe(0, 1.0, 0.5, 0.5, ReframeEasing.EaseInOut),
            new ReframeKeyframe(0.12, 1.3, 0.5, 0.5, ReframeEasing.Hold),
            new ReframeKeyframe(0.7, 1.3, 0.5, 0.5, ReframeEasing.EaseInOut),
            new ReframeKeyframe(1.0, 1.0, 0.5, 0.5, ReframeEasing.Linear)
        ]);

    private static TimelineAction Act(TimelineActionKind kind, params string[] ids) =>
        new(kind, TimelineActionKinds.DefaultLane(kind) ?? TimelineLane.Notes, ids, new Dictionary<string, string>(), "", "test", "agent", Author.Step);

    [RealFfmpegFact]
    public void A_keyframed_reframe_renders_the_same_picture_on_the_timeline_within_one_frame()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Path.Combine(Path.GetTempPath(), "motion-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "source.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
                ["-f", "lavfi", "-i", $"testsrc2=s={W}x{H}:r={Fps}:d=3", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", source]);

            VideoReframe move = Move();
            List<VideoReframe> resolved = [.. VideoReframe.Validate([move]).Normalized];
            string stage = ReframeFilterBuilder.ZoompanStage(resolved, 0, 3, W, H, Fps, 1)!;
            string chain = stage + $",scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";
            string first = Path.Combine(dir, "compile-1.mp4"), second = Path.Combine(dir, "compile-2.mp4");
            foreach (string output in new[] { first, second })
                MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-vf", chain, "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", output]);

            (EditTimeline document, Dictionary<AssetRef, LocalAsset> assets) = FoldTimeline(resolved);
            List<(long Start, long End, string File)> regions = RenderRegions(dir, document, assets, source);
            regions.Should().ContainSingle("one clip with one reframe is one region");

            double Baseline(double t) => Diff(MediaOverlayParityRealFfmpegTests.Frame(first, t), MediaOverlayParityRealFfmpegTests.Frame(second, t));

            double[] times = [0.3, 0.86, 1.0, 1.3, 1.72, 2.2];
            double baseline = times.Max(Baseline);
            baseline.Should().BeLessThan(1.0, "two compiles of the same input are the baseline");

            double worst = 0;
            List<string> measured = [];
            List<string> slipped = [];
            foreach (double t in times)
            {
                byte[] compiled = CompileFrame(first, regions, t);
                byte[] timeline = TimelineFrame(regions, t);
                double here = Diff(compiled, timeline);
                worst = Math.Max(worst, here);

                double beside = Math.Min(
                    Diff(MediaOverlayParityRealFfmpegTests.Frame(first, Math.Max(0, t - (1.0 / Fps))), timeline),
                    Diff(MediaOverlayParityRealFfmpegTests.Frame(first, Math.Min(2.9, t + (1.0 / Fps))), timeline));
                measured.Add($"{t.ToString("F2", CultureInfo.InvariantCulture)}:here={here:F2},beside={beside:F2}");
                if (here > beside + 0.5)
                    slipped.Add($"{t.ToString("F2", CultureInfo.InvariantCulture)}:here={here:F2},beside={beside:F2}");
            }

            slipped.Should().BeEmpty("the timeline frame at each time is its own, not the frame beside it: " + string.Join(" ", measured));
            string film = regions[0].File;
            double ssim = Metric("[0:v][1:v]ssim", first, film, "All");
            double psnr = Metric("[0:v][1:v]psnr", first, film, "average");
            (ssim >= 0.999).Should().BeTrue($"the films' SSIM is the compile's own crop and key times on the same window ({ssim:F4}); luma {string.Join(" ", measured)}");
            (psnr >= 50).Should().BeTrue($"the films' PSNR is the compile's own crop and key times on the same window ({psnr:F2} dB)");
            worst.Should().BeLessThan(1.0, "the compile's own crop on its own key times: the only gap is the region's own encode: " + string.Join(" ", measured));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static (EditTimeline Document, Dictionary<AssetRef, LocalAsset> Assets) FoldTimeline(IReadOnlyList<VideoReframe> resolved)
    {
        AnchorReframe reframe = AnchorReframe.From(resolved).Single();
        FootageAnchors anchors = new(Artifact());
        anchors.SetReframes([reframe]);
        TimelineFoldResult folded = ShadowTimelineTests.Fold(
            anchors, Act(TimelineActionKind.KeepSpans, "s1", "s1"), Act(TimelineActionKind.ApplyReframe, reframe.Id));
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        Dictionary<AssetRef, LocalAsset> assets = [];
        return (folded.Document, assets);
    }

    private static List<(long Start, long End, string File)> RenderRegions(
        string dir, EditTimeline document, Dictionary<AssetRef, LocalAsset> assets, string source)
    {
        assets[Source] = new LocalAsset(source, "source|1", new MediaProbeResult(3, Fps, 1, W, H, "h264", null, null));
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), document.Settings);
        List<(long, long, string)> regions = [];
        int index = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(document, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{index}.mp4");
            int captured = index++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(
                region, target, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{captured}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile]))
                File.WriteAllText(file.Path, file.Contents);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        regions.Should().NotBeEmpty();
        return regions;
    }

    private static byte[] CompileFrame(string compile, IReadOnlyList<(long Start, long End, string File)> regions, double t) =>
        MediaOverlayParityRealFfmpegTests.Frame(compile, t);

    private static byte[] TimelineFrame(IReadOnlyList<(long Start, long End, string File)> regions, double t)
    {
        long frame = (long)Math.Round(t * Fps);
        (long start, _, string file) = regions.First(x => frame >= x.Start && frame < x.End);
        return MediaOverlayParityRealFfmpegTests.Frame(file, Math.Max(0, t - (start / (double)Fps)));
    }

    private static double Diff(byte[] a, byte[] b) =>
        a.Length == b.Length ? a.Zip(b, (x, y) => Math.Abs(x - y)).Average() : double.MaxValue;

    private static double Metric(string graph, string first, string second, string key)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-i", first, "-i", second, "-lavfi", graph, "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(err, key + @":\s*([0-9.]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : double.NaN;
    }
}
