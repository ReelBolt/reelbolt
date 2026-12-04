#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The held last picture under a line that runs past the cut, against the compile's own hold (its <c>tpad</c> clone filter), with real ffmpeg
/// on a moving picture. The timeline's hold is a freeze-frame clip of the last picture; the delivered length and the held frame are compared.
/// </summary>
public class NarrationHoldParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);

    private sealed record Shot(double CompileLength, double TimelineLength, byte[] CompileHeld, byte[] TimelineHeld, byte[] TimelineLast);

    private static Shot Render(double holdSec, double? timelineHoldSec)
    {
        string dir = Directory.CreateTempSubdirectory("hold-parity-").FullName;
        try
        {
            string film = Path.Combine(dir, "film.mp4"), compile = Path.Combine(dir, "compile.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"testsrc2=s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", film, "-vf", VideoCompileStepExecutor.BuildNarrationHoldVideoFilter(holdSec), "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", compile]);

            VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", null);
            VideoAnalysisArtifact artifact = new(2, media, [new("s1", 0, 2)], [], [], [], [],
                new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
                Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
            FootageAnchors anchors = new(artifact);
            if (timelineHoldSec is { } h) anchors.SetVoiceMix(new AnchorVoiceMix([], null, h));
            ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
            VideoCompileStepConfig config = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{\"enableVoiceover\":true}", VideoCompileParityInventory.ConfigJson)!;
            TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioParityTranslator.Translate(Author, config, null).Actions]);
            EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
            Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 60, Film)]);
            TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed with { Tracks = [video] }, [batch]);
            fold.Dropped.Should().BeEmpty();
            Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(film, "film|1", new MediaProbeResult(2, 30, 1, W, H, "h264", null, null)) };
            ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
            RenderPlan plan = SegmentPlanner.Plan(fold.Document, null);
            List<(long Start, string File)> parts = [];
            int r = 0;
            foreach (RenderRegion region in plan.Regions)
            {
                string output = Path.Combine(dir, $"region-{r}.mp4");
                int index = r++;
                RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, render, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{index}-{k}.txt"), 2);
                foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
                MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
                parts.Add((region.StartFrame, output));
            }

            byte[] At(double t) => MediaOverlayParityRealFfmpegTests.Frame(parts.Last(p => p.Start <= (long)Math.Round(t * 30)).File, Math.Max(0, t - parts.Last(p => p.Start <= (long)Math.Round(t * 30)).Start / 30.0));
            double heldT = 2.0 + holdSec * 0.6;
            // Both lengths are probed from the rendered files: the compile's one file, and the timeline's regions laid end to end.
            return new Shot(ProbeSeconds(compile), parts.Sum(p => ProbeSeconds(p.File)),
                MediaOverlayParityRealFfmpegTests.Frame(compile, heldT), At(Math.Min(heldT, plan.DurationFrames / 30.0 - 0.02)), At(1.95));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static double ProbeSeconds(string file)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffprobe") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", file })
            psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return double.Parse(text, CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.2)]
    public void The_last_picture_is_held_as_long_as_the_compile_holds_it(double holdSec)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Shot s = Render(holdSec, holdSec);
        s.TimelineLength.Should().BeApproximately(s.CompileLength, 1 / 30.0 + 1e-6, "the delivered length");
        MediaOverlayParityRealFfmpegTests.MaxDiff(s.CompileHeld, s.TimelineHeld).Should().BeLessThan(40, "the held frame is the compile's last picture");
    }

    [Fact]
    public void A_timeline_that_was_not_given_the_hold_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Shot s = Render(1.0, null);
        Math.Abs(s.TimelineLength - 2.0).Should().BeLessThan(1 / 30.0 + 1e-6);
        (s.CompileLength - s.TimelineLength).Should().BeGreaterThan(0.9);
    }

    [Fact]
    public void A_hold_that_is_a_different_length_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Shot s = Render(1.0, 0.5);
        Math.Abs(s.TimelineLength - s.CompileLength).Should().BeGreaterThan(0.4);
    }
}
