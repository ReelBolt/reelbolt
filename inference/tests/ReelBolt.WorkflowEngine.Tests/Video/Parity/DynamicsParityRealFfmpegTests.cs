#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The compile's dynamics and safe-area pad against the run timeline's, with real ffmpeg. The compile path is the compile's own
/// <see cref="VideoCompileStepExecutor.SegmentLengthSuffix"/> (the speed retime and the one-frame strobe) and
/// <see cref="ReframeFilterBuilder.SafePadSuffix"/> (the safe-area pad); the timeline path is the compile's resolved data through
/// the fold and the render. Two compiles of the same input are the baseline. A dynamics strobe's frame is measured on both films
/// and the frames around it are compared one frame at a time; the safe-area pad's picture rectangle is measured on both frames.
/// </summary>
public class DynamicsParityRealFfmpegTests
{
    private const int Fps = 30;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000061");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile);

    private static VideoAnalysisArtifact Artifact(VideoAnalysisMedia media) => new(
        2, media, [new("s1", 0, media.DurationSec)], [], [], [], [],
        new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);

    private static TimelineAction Keep(AnchorResolvedSpan span) =>
        new(TimelineActionKind.KeepSpans, TimelineActionKinds.DefaultLane(TimelineActionKind.KeepSpans) ?? TimelineLane.Notes,
            [span.Id, span.Id], new Dictionary<string, string>(), "", "test", "agent", ShadowTimelineTests.Author.Step);

    private static List<(long Start, long End, string File)> RenderRegions(
        string dir, EditTimeline document, string source, int width, int height, double seconds)
    {
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Source] = new LocalAsset(source, "source|1", new MediaProbeResult(seconds, Fps, 1, width, height, "h264", null, null))
        };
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

    private static byte[] FrameAt(string file, long frame) =>
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
            ["-i", file, "-vf", $"select='eq(n,{frame})'", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"],
            captureStdout: true);

    private static byte[] TimelineFrameAt(IReadOnlyList<(long Start, long End, string File)> regions, long frame)
    {
        (long start, _, string file) = regions.First(x => frame >= x.Start && frame < x.End);
        return FrameAt(file, frame - start);
    }

    /// <summary>The bounding box of the non-black picture of a frame, or null when the frame is black.</summary>
    private static (int X, int Y, int W, int H)? Picture(byte[] rgb, int width, int height)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int at = ((y * width) + x) * 3;
                if (rgb[at] > 16 || rgb[at + 1] > 16 || rgb[at + 2] > 16)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }

        return maxX < 0 ? null : (minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    private static double Mean(byte[] rgb, long from, long to)
    {
        long sum = 0;
        for (long i = from * 3; i < to * 3; i++) sum += rgb[i];
        return sum / (3.0 * (to - from));
    }

    [RealFfmpegFact]
    public void A_dynamics_speed_and_strobe_render_alike_on_the_timeline()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        const int W = 320, H = 180;
        string dir = Path.Combine(Path.GetTempPath(), "dynamics-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "source.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
                ["-f", "lavfi", "-i", $"testsrc2=s={W}x{H}:r={Fps}:d=2", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", source]);

            VideoCompileStepExecutor.ResolvedSpan span = new(0, 2, 0, 2, 0, 2 * Fps, 0, ["s1"], 2.0, [(5, "white")]);
            string chain = $"[0:v]trim=start=0:end=2,setpts=PTS-STARTPTS{VideoCompileStepExecutor.SegmentLengthSuffix(span, Fps, 1)}," +
                           $"scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";
            string first = Path.Combine(dir, "compile-1.mp4"), second = Path.Combine(dir, "compile-2.mp4");
            foreach (string output in new[] { first, second })
                MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-vf", chain, "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", output]);

            VideoAnalysisMedia media = new(2, Fps, 1, W, H, "h264", null);
            FootageAnchors anchors = new(Artifact(media));
            IReadOnlyList<AnchorResolvedSpan> carried = VideoCompileStepExecutor.BuildResolvedSpans([span], OutputTimeline.Build([span], []));
            anchors.SetResolvedSpans(carried);
            TimelineFoldResult folded = ShadowTimelineTests.Fold(anchors, Keep(carried.Single()));
            folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
            List<(long Start, long End, string File)> regions = RenderRegions(dir, folded.Document, source, W, H, 2);

            byte[] compiledStrobe = FrameAt(first, 5);
            byte[] timelineStrobe = TimelineFrameAt(regions, 5);
            Mean(compiledStrobe, 0, W * H).Should().BeGreaterThan(200, "the compile fills program frame 5 white");
            Mean(timelineStrobe, 0, W * H).Should().BeGreaterThan(200, "the timeline lays the same one-frame strobe");

            List<string> measured = [];
            double worst = 0;
            foreach (long frame in new long[] { 1, 3, 15, 27, 29 })
            {
                byte[] compiled = FrameAt(first, frame);
                byte[] timeline = TimelineFrameAt(regions, frame);
                double here = MediaOverlayParityRealFfmpegTests.RectDiff(compiled, timeline);
                double baseline = Math.Max(
                    MediaOverlayParityRealFfmpegTests.RectDiff(FrameAt(first, frame), FrameAt(second, frame)),
                    MediaOverlayParityRealFfmpegTests.RectDiff(FrameAt(first, Math.Max(0, frame - 1)), timeline));

                worst = Math.Max(worst, here - baseline);
                measured.Add($"{frame}:here={here:F2},base={baseline:F2}");
            }

            worst.Should().BeLessThan(2.0, "the compile's own retime on the same source: " + string.Join(" ", measured));
            (roundTrippedFrames(regions)).Should().Be(30, "two source seconds at twice the speed play one program second");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        static long roundTrippedFrames(IReadOnlyList<(long Start, long End, string File)> regions) => regions.Last().End;
    }

    [RealFfmpegFact]
    public void A_dynamics_whip_slides_and_blurs_alike_on_the_timeline()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        const int W = 320, H = 180;
        string dir = Path.Combine(Path.GetTempPath(), "whip-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "source.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
                ["-f", "lavfi", "-i", $"testsrc2=s={W}x{H}:r={Fps}:d=2", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", source]);

            VideoCompileStepExecutor.ResolvedSpan span = new(0, 2, 0, 2, 0, 2 * Fps, 0, ["s1"], 1.0, null, 5, 5, "WhipLeft");
            string fit = $"scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p";
            string chain = $"[0:v]trim=start=0:end=2,setpts=PTS-STARTPTS{VideoCompileStepExecutor.SegmentLengthSuffix(span, Fps, 1)},{fit}";
            string plain = $"[0:v]trim=start=0:end=2,setpts=PTS-STARTPTS,{fit}";
            string compile = Path.Combine(dir, "compile-whip.mp4"), noWhip = Path.Combine(dir, "compile-plain.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-vf", chain, "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", compile]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-vf", plain, "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", noWhip]);

            VideoAnalysisMedia media = new(2, Fps, 1, W, H, "h264", null);
            FootageAnchors anchors = new(Artifact(media));
            IReadOnlyList<AnchorResolvedSpan> carried = VideoCompileStepExecutor.BuildResolvedSpans([span], OutputTimeline.Build([span], []));
            carried.Single().Whips.Should().HaveCount(2);
            anchors.SetResolvedSpans(carried);
            TimelineFoldResult folded = ShadowTimelineTests.Fold(anchors, Keep(carried.Single()));
            folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
            List<(long Start, long End, string File)> regions = RenderRegions(dir, folded.Document, source, W, H, 2);
            regions.Should().HaveCount(1, "the whip is duration-neutral and adds no region boundary");
            regions[0].Start.Should().Be(0);
            regions[0].End.Should().Be(2 * Fps, "the span keeps its length");

            List<string> measured = [];
            double worst = 0;
            foreach (long frame in new long[] { 0, 2, 4, 30, 55, 57, 59 })
            {
                double here = MediaOverlayParityRealFfmpegTests.RectDiff(FrameAt(compile, frame), TimelineFrameAt(regions, frame));
                worst = Math.Max(worst, here);
                measured.Add($"{frame}:{here:F2}");
            }

            worst.Should().BeLessThan(2.0, "the timeline lays the compile's own whip: " + string.Join(" ", measured));

            MediaOverlayParityRealFfmpegTests.RectDiff(FrameAt(compile, 2), FrameAt(noWhip, 2)).Should().BeGreaterThan(4.0,
                "the whip is active on the span's first frames in the compile");
            MediaOverlayParityRealFfmpegTests.RectDiff(TimelineFrameAt(regions, 2), FrameAt(noWhip, 2)).Should().BeGreaterThan(4.0,
                "the timeline's whip is active on the same frames");
            MediaOverlayParityRealFfmpegTests.RectDiff(FrameAt(compile, 30), FrameAt(noWhip, 30)).Should().BeLessThan(1.0,
                "the whip ends before the middle of the span in the compile");
            MediaOverlayParityRealFfmpegTests.RectDiff(TimelineFrameAt(regions, 30), FrameAt(noWhip, 30)).Should().BeLessThan(1.0,
                "the timeline's whip ends at the same frame");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [RealFfmpegFact]
    public void A_safe_area_pad_puts_the_picture_in_the_same_box_on_the_timeline()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        const int SW = 640, SH = 480, CW = 360, CH = 640;
        const double Margin = 0.1;
        string dir = Path.Combine(Path.GetTempPath(), "safe-pad-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string source = Path.Combine(dir, "source.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
                ["-f", "lavfi", "-i", $"testsrc2=s={SW}x{SH}:r={Fps}:d=2", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", source]);

            string chain = $"[0:v]trim=start=0:end=2,setpts=PTS-STARTPTS{ReframeFilterBuilder.SafePadSuffix(CW, CH, Margin, Fps, 1)}";
            string compile = Path.Combine(dir, "compile.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-vf", chain, "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", compile]);

            VideoAnalysisMedia media = new(2, Fps, 1, SW, SH, "h264", null);
            FootageAnchors anchors = new(Artifact(media));
            VideoCompileStepExecutor.ResolvedSpan span = new(0, 2, 0, 2, 0, 2 * Fps, 0, ["s1"]);
            double? scale = ReframePlanner.SafePadScale(media, CW, CH, Margin);
            scale.Should().NotBeNull();
            IReadOnlyList<AnchorResolvedSpan> carried = VideoCompileStepExecutor.BuildResolvedSpans(
                [span], OutputTimeline.Build([span], []), _ => scale);
            anchors.SetResolvedSpans(carried);
            TimelineFoldResult folded = ShadowTimelineTests.Fold(anchors, Keep(carried.Single()));
            EditTimeline document = folded.Document with
            {
                Settings = new EditTimelineSettings(CW, CH, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0)
            };
            List<(long Start, long End, string File)> regions = RenderRegions(dir, document, source, SW, SH, 2);

            byte[] compiledFrame = FrameAt(compile, Fps);
            byte[] timelineFrame = TimelineFrameAt(regions, Fps);
            (int X, int Y, int W, int H)? compiled = Picture(compiledFrame, CW, CH);
            (int X, int Y, int W, int H)? timeline = Picture(timelineFrame, CW, CH);

            compiled.Should().NotBeNull("the compile's padded picture is inside its safe box");
            timeline.Should().NotBeNull("the timeline's padded picture is inside the same box");
            compiled!.Value.Should().Be(timeline!.Value, "the safe-area pad geometry is the compile's own");
            (compiled.Value.W, compiled.Value.H).Should().Be((288, 216), "the safe box fit of a 640x480 picture inside 288x512");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
