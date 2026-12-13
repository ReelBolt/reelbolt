#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A dynamics <c>BeatAlternate</c> whose other side is a generated clip, on the run timeline: the resolver gives the clip its own source index
/// as the compile does, carries the clip's file on every span cut from it, and the fold lays those spans from the clip, picture only and
/// cover-fit. The real-ffmpeg half renders the compile's own two-span chain (letterboxed footage, cover-cropped clip) against the fold.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class DynamicsAlternationParityRealFfmpegTests
{
    private const int W = 320, H = 180, Fps = 30;
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-3333333333a1");
    private static readonly Guid FilmFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000a1");
    private static readonly Guid ClipFile = Guid.Parse("dddddddd-0000-4000-8000-0000000000a2");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile);
    private static readonly AssetRef Clip = new(AssetRefKind.ProjectFile, ClipFile);
    private static readonly VideoAnalysisMedia FilmMedia = new(10, Fps, 1, W, H, "h264", "aac");
    private static readonly VideoAnalysisMedia ClipMedia = new(4, Fps, 1, 480, H, "h264", null);
    private static readonly RunTimelineAlternationClip Alternation = new("g1", 1, ClipFile, $"projects/{ProjectId}/agentFiles/generated/e/step-4-g1.mp4", ClipMedia);

    private static VideoAnalysisArtifact Artifact() => new(
        Version: 2,
        Media: FilmMedia,
        Shots: [new("s0", 0, 10)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Sources: [new VideoAnalysisSourceInfo(0, "k", FilmMedia, ProjectFileId: FilmFile)]);

    private static VideoAnalysisArtifact WithClip(VideoAnalysisArtifact artifact) =>
        artifact with { Sources = [.. artifact.Sources!, new VideoAnalysisSourceInfo(1, Alternation.StorageKey, ClipMedia, ProjectFileId: ClipFile)] };

    private static StepExecutionContext Context() => new()
    {
        Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
        Step = new WorkflowStep { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.ResolveRunTimeline },
        AllSteps = [],
        AccumulatedOutput = "{}",
        StepOutputHistory = [],
        CurrentStepIndex = 0,
        IterationCount = 0,
        CorrelationId = "test",
        CancellationToken = CancellationToken.None
    };

    private static RunTimelineStepConfig Config() => new RunTimelineStepConfig(
        Version: 1,
        Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
        AnalysisStepOrder: 1,
        GeneratedClips: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4),
        EnableGeneratedClips: true,
        MaxGeneratedClips: 8,
        PrePaddingMs: 0,
        PostPaddingMs: 0) with
    {
        Dynamics = new VideoDynamicsConfig(Pace: DynamicPace.Fast, KeepSceneBoundaries: false)
    };

    private static VideoEditDecisionOutput Decision() => new()
    {
        Keep = [new VideoEditKeepSpan { FromId = "s0", ToId = "s0", Reason = "keep" }],
        Dynamics =
        [
            new DynamicsEntryOutput
            {
                Effect = "BeatAlternate", AnchorId = "s0", OtherId = "g1", Moment = "OnBeat", Beats = "Four", Division = "Beat", Winner = "A", Reason = "mix"
            }
        ]
    };

    private static TimelineAction Keep(AnchorResolvedSpan span) =>
        new(TimelineActionKind.KeepSpans, TimelineActionKinds.DefaultLane(TimelineActionKind.KeepSpans) ?? TimelineLane.Notes,
            [span.Id, span.Id], new Dictionary<string, string>(), "", "test", "agent", ShadowTimelineTests.Author.Step);

    private static TimelineFoldResult Fold(VideoAnalysisArtifact artifact, IReadOnlyList<AnchorResolvedSpan> kept, AnchorCanvasFit? canvas)
    {
        FootageAnchors anchors = new(artifact);
        anchors.SetResolvedSpans(kept);
        if (canvas is not null) anchors.SetCanvasFit(canvas);
        return ShadowTimelineTests.Fold(anchors, [.. kept.Select(Keep)]);
    }

    [Fact]
    public void The_resolver_cuts_to_the_generated_clip_on_its_own_source_and_the_fold_lays_it_picture_only()
    {
        MusicBeatAnalysis grid = new(120, 0.5, 0, 0, 40, null, null, 1);
        RunTimelineCutResolution cut = RunTimelineCutResolver.Resolve(
            Context(), WithClip(Artifact()), Decision(), Config(),
            new RunTimelineCutMusic(new ResolvedMusicGrid(grid, MusicGridResolver.AnalysisSource, null, null, null), 0),
            [Alternation]);

        List<AnchorResolvedSpan> fromClip = [.. cut.Kept.Where(s => s.SourceIndex == Alternation.SourceIndex)];
        fromClip.Should().NotBeEmpty("the alternation cuts to the generated clip");
        fromClip.Should().OnlyContain(s => s.Kind == AnchorResolvedSpanKinds.Footage && s.FileId == ClipFile && s.Purpose == AnchorResolvedSpanKinds.AlternationPurpose);
        cut.Kept.Where(s => s.SourceIndex == 0).Should().OnlyContain(s => s.Purpose == null && s.FileId == Guid.Empty);

        TimelineFoldResult folded = Fold(Artifact(), cut.Kept, null);
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        List<MediaClip> clips = [.. folded.Document.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>()];
        clips.Count(c => c.AssetRef == Clip).Should().Be(fromClip.Count, "every cell of the clip is laid from the clip's own file");
        folded.Document.Tracks.Where(t => t.Kind == TrackKind.Audio).SelectMany(t => t.Items).OfType<MediaClip>()
            .Should().NotContain(c => c.AssetRef == Clip, "the alternation clip is picture only, as the compile plays it");
    }

    [Fact]
    public void Without_alternation_clips_the_resolver_drops_the_entry_as_the_compile_does()
    {
        MusicBeatAnalysis grid = new(120, 0.5, 0, 0, 40, null, null, 1);
        RunTimelineCutResolution cut = RunTimelineCutResolver.Resolve(
            Context(), Artifact(), Decision(), Config(),
            new RunTimelineCutMusic(new ResolvedMusicGrid(grid, MusicGridResolver.AnalysisSource, null, null, null), 0));

        cut.Kept.Should().OnlyContain(s => s.SourceIndex == 0 && s.Purpose == null);
    }

    [Fact]
    public void An_alternation_source_is_cover_fit_and_left_out_of_the_canvas_choice()
    {
        List<ResolvedSpan> spans = [new(0, 1, 0, 1, 0, Fps, 0, ["s0"]), new(0, 1, 0, 1, 0, Fps, 1, ["g1"])];
        IReadOnlyList<AnchorResolvedSpan> kept = RunTimelineCutResolver.CarryAlternation(
            RunTimelinePlanner.BuildResolvedSpans(spans, OutputTimeline.Build(spans, [new SeamPlan(0, SeamTreatment.HardCut, 0, 0, string.Empty, 0, string.Empty)])), [Alternation]);

        AnchorCanvasFit fit = RunTimelineCanvasFit.Build(Config(), WithClip(Artifact()), kept, null, null, out _, out string? error)!;

        error.Should().BeNull();
        (fit.Width, fit.Height).Should().Be((W, H), "the canvas is the footage's, never the generated clip's");
        fit.SourceFit(1)!.Cover.Should().BeTrue("the compile cover-fits a generated alternation clip");
        fit.SourceFit(0)!.Cover.Should().BeFalse();
    }

    [X264Fact]
    public void A_generated_alternation_cell_renders_the_compiles_cover_cropped_picture()
    {
        string dir = Path.Combine(Path.GetTempPath(), "alternation-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string film = Path.Combine(dir, "film.mp4"), clip = Path.Combine(dir, "clip.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
                ["-f", "lavfi", "-i", $"testsrc2=s={W}x{H}:r={Fps}:d=2", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", film]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(
            [
                "-f", "lavfi", "-i", $"color=c=0x2060e0:s=480x{H}:r={Fps}:d=2,drawbox=x=0:y=0:w=80:h={H}:color=0xe02020:t=fill,drawbox=x=400:y=0:w=80:h={H}:color=0x20e020:t=fill,drawbox=x=200:y=60:w=80:h=60:color=0xf0f0f0:t=fill",
                "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", clip
            ]);

            List<ResolvedSpan> spans = [new(0, 1, 0, 1, 0, Fps, 0, ["s0"]), new(0, 1, 0, 1, 0, Fps, 1, ["g1"])];
            string footageSuffix = $",scale={W}:{H}:force_original_aspect_ratio=decrease,pad={W}:{H}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps={Fps}/1";
            string coverSuffix = $",scale={W}:{H}:force_original_aspect_ratio=increase,{RunTimelinePlanner.CoverCropFilter(W, H, null)},setsar=1,fps={Fps}/1";
            string chain =
                $"[0:v]trim=start=0:end=1,setpts=PTS-STARTPTS{footageSuffix}[v0];" +
                $"[1:v]trim=start=0:end=1,setpts=PTS-STARTPTS{coverSuffix}[v1];" +
                "[v0][v1]concat=n=2:v=1:a=0,format=yuv420p[vout]";
            string compile = Path.Combine(dir, "compile.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", film, "-i", clip, "-filter_complex", chain, "-map", "[vout]",
                "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", "-y", compile]);

            IReadOnlyList<AnchorResolvedSpan> kept = RunTimelineCutResolver.CarryAlternation(
                RunTimelinePlanner.BuildResolvedSpans(spans, OutputTimeline.Build(spans, [new SeamPlan(0, SeamTreatment.HardCut, 0, 0, string.Empty, 0, string.Empty)])), [Alternation]);
            AnchorCanvasFit? canvas = RunTimelineCanvasFit.Build(Config(), WithClip(Artifact()), kept, null, null, out _, out _);
            TimelineFoldResult folded = Fold(Artifact(), kept, canvas);
            folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));

            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Film] = new LocalAsset(film, "film|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
                [Clip] = new LocalAsset(clip, "clip|1", new MediaProbeResult(2, Fps, 1, 480, H, "h264", null, null))
            };
            ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), folded.Document.Settings);
            List<(long Start, long End, string File)> regions = [];
            int index = 0;
            foreach (RenderRegion region in SegmentPlanner.Plan(folded.Document, null).Regions)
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

            foreach (long frame in new long[] { 5, 20, 35, 45, 55 })
            {
                byte[] compiled = FrameAt(compile, frame);
                byte[] timeline = TimelineFrameAt(regions, frame);
                MediaOverlayParityRealFfmpegTests.RectDiff(compiled, timeline).Should().BeLessThan(2.0, $"program frame {frame}");
            }

            byte[] cell = TimelineFrameAt(regions, 45);
            Pixel(cell, 5, 90).Should().Match<(int R, int G, int B)>(p => p.B > 150 && p.R < 100, "the clip's left edge is cropped away, as the compile's cover crop does");
            Pixel(cell, 160, 90).Should().Match<(int R, int G, int B)>(p => p.R > 200 && p.G > 200 && p.B > 200, "the clip's centre stays in the middle of the canvas");
            regions.Last().End.Should().Be(2 * Fps, "the cell keeps the program length");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static (int R, int G, int B) Pixel(byte[] rgb, int x, int y)
    {
        int at = ((y * W) + x) * 3;
        return (rgb[at], rgb[at + 1], rgb[at + 2]);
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
}
