#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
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
/// Many seams in one program, against the compile, with real ffmpeg: thirteen spans joined by twelve blends. Each blend pulls the outgoing clip back
/// by its overlap, so a program that rounds each overlap to whole frames on its own drifts by up to half a frame per seam (0.6 s at 24 fps is 14.4
/// frames). The fold counts the overlaps as a running total in the compile's own seconds, so the program is as long as the compile's and every seam
/// sits where the compile put it. Compared: the program length, and the picture in the middle of every seam and well inside every span.
/// </summary>
public class SeamManyParityRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private const int Spans = 13;
    private const double Stretch = 2.2, Kept = 1.6;
    private readonly string _work = Path.Combine(Path.GetTempPath(), "n3-many-" + Guid.NewGuid().ToString("N"));

    public SeamManyParityRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly string[] Colours = ["0xd02020", "0x20d020", "0x2030d0", "0xd0d020", "0x20d0d0", "0xd020d0", "0x808080"];

    private string Source(int fps)
    {
        string source = Path.Combine(_work, $"source-{fps}.mp4");
        List<string> args = [];
        List<string> parts = [];
        for (int i = 0; i < Spans; i++)
        {
            args.AddRange(["-f", "lavfi", "-i", $"color=c={Colours[i % Colours.Length]}:s=160x90:r={fps}:d={Stretch}"]);
            args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={300 + 70 * i}:sample_rate=48000:duration={Stretch}"]);
            parts.Add($"[{2 * i}:v][{2 * i + 1}:a]");
        }

        MediaOverlayParityRealFfmpegTests.Ffmpeg([.. args, "-filter_complex", string.Concat(parts) + $"concat=n={Spans}:v=1:a=1[v][a0];[a0]aformat=channel_layouts=stereo[a]", "-map", "[v]", "-map", "[a]",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "12", "-c:a", "aac", "-b:a", "128k", "-y", source]);
        return source;
    }

    private static (double Start, double End) Window(int i) => (i * Stretch + 0.3, i * Stretch + 0.3 + Kept);

    private (string File, double[] SeamMiddles, double[] SpanMiddles, OutputTimeline Timeline) Compile(int fps, double overlap)
    {
        VideoCompileStepExecutor.ResolvedSpan[] spans =
        [
            .. Enumerable.Range(0, Spans).Select(i => new VideoCompileStepExecutor.ResolvedSpan(
                Window(i).Start, Window(i).End, Window(i).Start, Window(i).End, (long)Math.Round(Window(i).Start * fps), (long)Math.Round(Window(i).End * fps), OriginKeepFromIds: [$"s{i}"]))
        ];
        SeamPlan[] seams = [.. Enumerable.Range(0, Spans - 1).Select(i => new SeamPlan(i, SeamTreatment.Dissolve, overlap, overlap, "fade", 0, "test"))];
        OutputTimeline timeline = OutputTimeline.Build(spans, seams);
        string prep = string.Concat(Enumerable.Range(0, Spans).Select(i =>
            $"[0:v]trim={Window(i).Start}:{Window(i).End},setpts=PTS-STARTPTS[v{i}];[0:a]atrim={Window(i).Start}:{Window(i).End},asetpts=PTS-STARTPTS[a{i}];"));
        string chain = string.Join(';', TransitionFilterBuilder.BuildSegmentedTransitions(seams, timeline, Spans, true, i => $"[v{i}]", i => $"[a{i}]", "[vo]", "[ao]").FilterParts);
        string output = Path.Combine(_work, $"compile-{fps}-{overlap}.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", Source(fps), "-filter_complex", prep + chain, "-map", "[vo]", "-map", "[ao]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-y", output]);
        double[] seamMiddles = [.. Enumerable.Range(1, Spans - 1).Select(i => timeline.Placements[i].OutputStartSec + overlap / 2)];
        double[] spanMiddles = [.. Enumerable.Range(0, Spans).Select(i => (timeline.Placements[i].OutputStartSec + timeline.Placements[i].OutputEndSec) / 2)];
        return (output, seamMiddles, spanMiddles, timeline);
    }

    private async Task<string> TimelineFileAsync(int fps, double overlap)
    {
        VideoAnalysisMedia media = new(Spans * Stretch, fps, 1, 160, 90, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [.. Enumerable.Range(0, Spans).Select(i => new VideoAnalysisShot($"s{i}", Window(i).Start, Window(i).End))], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.SetProgramPlan(new AnchorProgramPlan(null, null,
            [.. Enumerable.Range(1, Spans - 1).Select(i => new AnchorSeam($"s{i}", "blend", overlap, overlap, "fade"))]));
        TranslatorAuthor author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ShadowTimelineTarget target = new(Guid.NewGuid(), ProjectId, author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0,
            [.. Enumerable.Range(0, Spans).Select(i => TranslatorSupport.Make(author, TimelineActionKind.KeepSpans, [$"s{i}", $"s{i}"]))]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();
        EditTimeline document = fold.Document with { Name = "many" };

        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(Source(fps), "film|1", new MediaProbeResult(Spans * Stretch, fps, 1, 160, 90, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 240 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N")), "/fonts/missing.ttf", TimeSpan.FromMinutes(4), 2, NullRegionCache.Instance, ProjectId)
        { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    private static void Note(string what, string numbers)
    {
        if (Environment.GetEnvironmentVariable("N3_BASELINE_FILE") is { Length: > 0 } file)
            File.AppendAllText(file, $"{what}: {numbers}\n");
    }

    private async Task<(double Length, double Picture)> GapAsync(int fps, double overlap, double timelineOverlap)
    {
        var compile = Compile(fps, overlap);
        string timeline = await TimelineFileAsync(fps, timelineOverlap);
        double length = Math.Abs(SeamParityRealFfmpegTests.Duration(timeline) - SeamParityRealFfmpegTests.Duration(compile.File));
        double picture = compile.SeamMiddles.Concat(compile.SpanMiddles)
            .Select(t => SeamParityRealFfmpegTests.Mean(compile.File, t).Zip(SeamParityRealFfmpegTests.Mean(timeline, t), (a, b) => Math.Abs(a - b)).Max()).Max();
        return (length, picture);
    }

    // Measured: the program differs from the compile's by at most one frame (24 fps 0.042 s, 25 fps 0.040 s, 30 fps 0.000 s) and a seam sits within one frame of the
    // compile's (picture gap 10, 20 and 5 in the middle of a 0.6 s, 0.5 s and 0.45 s blend). One frame does not add up over twelve seams; rounding each overlap on
    // its own would drift by up to six. The limits are that one frame (the length at 24 fps; the picture at 25 fps over a 0.5 s blend, where a frame is about 16 levels).
    private const double LengthLimit = 1.0 / 24 + 0.01, PictureLimit = 24;

    [Theory]
    [InlineData(24, 0.6)]
    [InlineData(25, 0.5)]
    [InlineData(30, 0.45)]
    public async Task Twelve_blends_make_a_program_as_long_as_the_compiles_with_every_seam_in_place(int fps, double overlap)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double length, double picture) = await GapAsync(fps, overlap, overlap);
        Note($"{fps} fps {overlap} s", $"length gap {length:0.000} s, picture gap {picture:0.0}");
        length.Should().BeLessThan(LengthLimit, "the overlaps are counted in the compile's own seconds, so nothing drifts");
        picture.Should().BeLessThan(PictureLimit, "every seam and every span sits where the compile put it");
    }

    [Fact]
    public async Task A_program_whose_overlaps_are_a_little_short_drifts_and_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double length, double picture) = await GapAsync(24, 0.6, 0.55);
        Note("mutation 0.55 for 0.6", $"length gap {length:0.000} s, picture gap {picture:0.0}");
        (length > LengthLimit * 4 || picture > PictureLimit * 2).Should().BeTrue($"twelve seams each 0.05 s short drift by 0.6 s: length gap {length:0.000}, picture gap {picture:0.0}");
    }
}
