#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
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
/// The compile's screen insert against the run timeline's, with real ffmpeg on a small synthetic source. The compile path is
/// <see cref="ScreenInsertFilterBuilder.BuildFilterChain"/>; the timeline path is the compile's kept insert through the fold, rendered by the
/// region builder. Frames are compared inside the tracked quad, outside it and before and after its window, so the geometry and the matte agree
/// and nothing is drawn where the compile drew nothing. Returns early where ffmpeg or libx264 is absent.
/// </summary>
public class InsertParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);
    private static readonly AssetRef Content = new(AssetRefKind.ProjectFile, ContentFile, null);

    private static readonly InsertQuadFrame[] Quad =
    [
        new(0, 80, 40, 240, 40, 80, 140, 240, 140),
        new(60, 80, 40, 240, 40, 80, 140, 240, 140),
    ];

    private static readonly InsertQuadFrame[] MovingQuad =
    [
        new(0, 80, 40, 240, 40, 80, 140, 240, 140),
        new(60, 100, 40, 260, 40, 100, 140, 260, 140),
    ];

    private static AnchorInsert Kept(
        IReadOnlyList<InsertQuadFrame> frames, string? matteColor, bool reflections,
        AnchorInsertMesh? mesh = null, AnchorInsertFit? contentFit = null) =>
        new("r0", 0.5, 1.5, ContentFile,
            [.. frames.Select(k => new AnchorInsertCorner(k.FrameIndex, k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3))],
            matteColor, 0.3, 0, reflections ? 1 : 0, 0, Mesh: mesh, ContentFit: contentFit);

    private static TimelineFoldResult Fold(AnchorInsert insert)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddInsert(insert);

        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        List<TimelineAction> actions = [.. InsertTranslator.Translate(Author, [new ResolvedScreenInsert("r0", "", 0.5, 1.5, [], 30, 1)]).Actions];
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
        r.Dropped.Should().BeEmpty();
        return r;
    }

    private static async Task<(string Compile, IReadOnlyList<(long Start, long End, string File)> Regions)> RenderBothAsync(
        string dir, IReadOnlyList<InsertQuadFrame> frames, string? matteColor, bool reflections,
        InsertMeshPlan? mesh = null, AnchorInsertMesh? anchorMesh = null,
        InsertContentFitShape? contentFit = null, string? compilePrefilter = null)
    {
        string source = Path.Combine(dir, "base.mp4"), content = Path.Combine(dir, "content.mp4");
        string baseInput = matteColor is null
            ? $"color=c=0x404040:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x804020:t=fill,drawbox=x=160:y=90:w=160:h=90:color=0x208040:t=fill"
            : $"color=c=0x00FF00:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x404040:t=fill,drawbox=x=160:y=90:w=160:h=90:color=0x208040:t=fill";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", baseInput, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x2060e0:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", content]);

        ResolvedScreenInsert resolved = new("r0", content, 0.5, 1.5, frames, 30, 1,
            mesh, Matte: matteColor is null ? null : new VideoInsertChromaKey(0, 255, 0, 0.3, 0, 0.9),
            TransferReflections: reflections,
            ContentPrefilter: compilePrefilter);
        string chain = "[0:v]null[base];" + string.Join(";", ScreenInsertFilterBuilder.BuildFilterChain("[base]", [resolved], W, H, _ => 1, "[vout]"));
        string compile = Path.Combine(dir, "compile.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-i", content, "-filter_complex", chain, "-map", "[vout]", "-t", "2",
            "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", compile]);

        AnchorInsertFit? anchorFit = contentFit is { } cf
            ? new AnchorInsertFit(cf.Mode, cf.TargetWidth, cf.TargetHeight, cf.Overscan)
            : null;
        TimelineFoldResult fold = Fold(Kept(frames, matteColor, reflections, anchorMesh, anchorFit));
        EditTimelineSettings settings = shadowSettings();
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        List<Track> tracks = [new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]), .. fold.Document.Tracks];
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, tracks, [], null, null, null);
        MediaProbeResult baseProbe = new(2, 30, 1, W, H, "h264", null, null);
        MediaProbeResult contentProbe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Source] = new LocalAsset(source, "base|1", baseProbe),
            [Content] = new LocalAsset(content, "content|1", contentProbe),
        };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{index}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        return await Task.FromResult((compile, regions));
    }

    private static EditTimelineSettings shadowSettings() =>
        new(W, H, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static (byte[] Compile, byte[] Timeline) FramesAt((string Compile, IReadOnlyList<(long Start, long End, string File)> Regions) r, double t)
    {
        long frame = (long)Math.Round(t * 30);
        (long start, _, string file) = r.Regions.First(x => frame >= x.Start && frame < x.End);
        return (MediaOverlayParityRealFfmpegTests.Frame(r.Compile, t), MediaOverlayParityRealFfmpegTests.Frame(file, Math.Max(0, t - (start / 30.0))));
    }

    private static double[] Times() => [0.1, 0.3, 0.7, 1.0, 1.3, 1.7, 1.9];

    [X264Fact]
    public async Task A_flat_insert_lands_on_the_same_pixels_before_inside_and_after_its_window()
    {
        string dir = Directory.CreateTempSubdirectory("insert-parity-").FullName;
        try
        {
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderBothAsync(dir, Quad, null, false);
            var both = (compile, regions);
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(1.5, $"whole frame at {t}");
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84)).Should().BeLessThan(2.5, $"inside the quad at {t}");
            }

            (byte[] before, byte[] timeline) = FramesAt(both, 0.3);
            MediaOverlayParityRealFfmpegTests.RectDiff(before, timeline, (80, 40, 160, 100)).Should().BeLessThan(0.3, "nothing is drawn before the window");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_moving_quad_is_carried_to_the_same_place()
    {
        string dir = Directory.CreateTempSubdirectory("insert-parity-").FullName;
        try
        {
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderBothAsync(dir, MovingQuad, null, false);
            var both = (compile, regions);
            (byte[] c, byte[] tl) = FramesAt(both, 1.4);
            MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (108, 48, 144, 84)).Should().BeLessThan(3.0, "the quad by the end of its window");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_matted_insert_keys_the_same_plate()
    {
        string dir = Directory.CreateTempSubdirectory("insert-parity-").FullName;
        try
        {
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderBothAsync(dir, Quad, "#00FF00", false);
            var both = (compile, regions);
            foreach (double t in new[] { 0.7, 1.0, 1.3 })
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84)).Should().BeLessThan(3.0, $"inside the matted quad at {t}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static (InsertMeshPlan Compile, AnchorInsertMesh Anchor) CurvedMesh()
    {
        static (double X, double Y)[][] Grid(int dx) =>
        [
            [(60 + dx, 30), (160 + dx, 22), (260 + dx, 30)],
            [(60 + dx, 90), (160 + dx, 90), (260 + dx, 90)],
            [(60 + dx, 150), (160 + dx, 158), (260 + dx, 150)],
        ];

        static IReadOnlyList<QuadPoint> Fractions((double X, double Y)[][] grid) =>
            [.. grid.SelectMany(row => row).Select(p => new QuadPoint(p.X / W, p.Y / H))];

        InsertMeshPlan compile = new(2, 2,
        [
            new InsertMeshFrame(0, Grid(0)),
            new InsertMeshFrame(60, Grid(10)),
        ]);
        AnchorInsertMesh anchor = new(3, 3, Fractions(Grid(0)),
        [
            new AnchorInsertMeshFrame(0, Fractions(Grid(0))),
            new AnchorInsertMeshFrame(60, Fractions(Grid(10))),
        ]);
        return (compile, anchor);
    }

    [X264Fact]
    public async Task A_moving_mesh_surface_lands_on_the_same_pixels_as_the_compiles_own_cells()
    {
        string dir = Directory.CreateTempSubdirectory("insert-mesh-parity-").FullName;
        try
        {
            (InsertMeshPlan compileMesh, AnchorInsertMesh anchorMesh) = CurvedMesh();
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderBothAsync(dir, Quad, null, false, compileMesh, anchorMesh);
            var both = (compile, regions);
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(2.0, $"whole frame at {t}");
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (68, 28, 190, 128)).Should().BeLessThan(3.0, $"inside the curved mesh at {t}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_contain_content_fit_lands_on_the_same_pixels_as_the_compiles_own_pad()
    {
        string dir = Directory.CreateTempSubdirectory("insert-fit-parity-").FullName;
        try
        {
            InsertContentFitFilter.InsertContentFitPlan plan = InsertContentFitFilter.Resolve(InsertContentFit.Contain, W, H, 1.2)!.Value;
            string prefilter = InsertContentFitFilter.Build(plan)!;
            InsertContentFitShape shape = new(plan.TargetWidth, plan.TargetHeight, "contain");
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderBothAsync(dir, Quad, null, false, contentFit: shape, compilePrefilter: prefilter);
            var both = (compile, regions);
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(2.0, $"whole frame at {t}");
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84)).Should().BeLessThan(3.0, $"inside the contained content at {t}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_timeline_seeded_from_a_curved_compile_renders_the_compiles_mesh()
    {
        string dir = Directory.CreateTempSubdirectory("seeded-insert-mesh-parity-").FullName;
        try
        {
            (InsertMeshPlan compileMesh, _) = CurvedMesh();
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderSeededAsync(dir, compileMesh);
            var both = (compile, regions);
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(2.0, $"whole frame at {t}");
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (68, 28, 190, 128)).Should().BeLessThan(3.0, $"inside the seeded curved mesh at {t}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static async Task<(string Compile, IReadOnlyList<(long Start, long End, string File)> Regions)> RenderSeededAsync(
        string dir, InsertMeshPlan mesh)
    {
        string source = Path.Combine(dir, "base.mp4"), content = Path.Combine(dir, "content.mp4");
        string baseInput = $"color=c=0x404040:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x804020:t=fill,drawbox=x=160:y=90:w=160:h=90:color=0x208040:t=fill";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", baseInput, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x2060e0:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", content]);

        ResolvedScreenInsert resolved = new("r0", content, 0.5, 1.5, Quad, 30, 1, mesh, AssetStorageKey: "content");
        string chain = "[0:v]null[base];" + string.Join(";", ScreenInsertFilterBuilder.BuildFilterChain("[base]", [resolved], W, H, _ => 1, "[vout]"));
        string compile = Path.Combine(dir, "compile.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-i", content, "-filter_complex", chain, "-map", "[vout]", "-t", "2",
            "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", compile]);

        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "base", media, ProjectFileId: SourceFile)],
            InsertRegions:
            [
                new VideoInsertRegionTrack(
                    "r0", "s1", 0.5, 1.5,
                    [new VideoInsertQuadKeyframe(0.5, 80 / (double)W, 40 / (double)H, 240 / (double)W, 40 / (double)H,
                        80 / (double)W, 140 / (double)H, 240 / (double)W, 140 / (double)H)],
                    Confidence: 0.9, MeanAreaRatio: 0.4, MeanAspectRatio: 1.14, MotionClass: "Static", ColorName: "green"),
            ]);
        List<ResolvedSpan> spans = [new(0.0, 2.0, 0.0, 2.0, 0, 60, 0)];
        TimelineManifest manifest = TimelineManifestBuilder.Build(
            Guid.NewGuid(), Guid.NewGuid(), artifact, spans,
            OutputTimeline.Build(spans, []), "out.mp4", W, H, 30.0, inserts: [resolved]);

        EditTimeline doc = EditTimelineSeeder.Seed(
            manifest, Guid.NewGuid(), key => key switch { "base" => Source, "content" => Content, _ => null });

        MediaProbeResult baseProbe = new(2, 30, 1, W, H, "h264", null, null);
        MediaProbeResult contentProbe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Source] = new LocalAsset(source, "base|1", baseProbe),
            [Content] = new LocalAsset(content, "content|1", contentProbe),
        };
        EditTimelineSettings settings = shadowSettings();
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{index}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        return await Task.FromResult((compile, regions));
    }

    [X264Fact]
    public async Task A_plate_guard_darkens_the_same_plate_pixels_as_the_compiles_colour_input()
    {
        string dir = Directory.CreateTempSubdirectory("insert-guard-parity-").FullName;
        try
        {
            (string compile, IReadOnlyList<(long, long, string)> regions) = await RenderGuardBothAsync(dir);
            var both = (compile, regions);
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(1.5, $"whole frame at {t}");
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84)).Should().BeLessThan(3.0, $"inside the guarded plate at {t}");
            }

            (byte[] compiled, byte[] timeline) = FramesAt(both, 1.0);
            MediaOverlayParityRealFfmpegTests.RectDiff(compiled, timeline, (170, 100, 60, 30)).Should().BeLessThan(3.0, "the plate's green is darkened alike");
            Green(compiled, 200, 120).Should().BeLessThan(60, "the compile shows a dark screen, not the green plate");
            Green(timeline, 200, 120).Should().BeLessThan(60, "the timeline shows the same dark screen");
            (byte[] before, _) = FramesAt(both, 0.3);
            Green(before, 200, 120).Should().BeGreaterThan(200, "before the guard's window the plate is as filmed");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Fact]
    public async Task A_solid_fill_insert_exports_the_fill_colour_inside_the_quad_and_the_picture_outside_as_the_compiles_guard_does()
    {
        string dir = Directory.CreateTempSubdirectory("insert-fill-export-").FullName;
        try
        {
            List<string> regionArgs = [];
            List<string> regionHashes = [];
            var both = await RenderGuardBothAsync(dir, keyed: false, regionArgs, regionHashes);
            regionArgs.Should().Contain(a => a.Contains("color=c=0x101010:s=16x16", StringComparison.Ordinal), "the fill is a lavfi colour input");
            regionHashes.Should().OnlyHaveUniqueItems("the fill region's recipe differs from the regions without it");
            foreach (double t in Times())
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                MediaOverlayParityRealFfmpegTests.RectDiff(c, tl).Should().BeLessThan(1.5, $"whole frame at {t}");
            }

            (byte[] compiled, byte[] timeline) = FramesAt(both, 1.0);
            foreach (byte[] frame in new[] { compiled, timeline })
            {
                Math.Abs(Red(frame, 160, 90) - 16).Should().BeLessThan(8, "inside the quad the fill colour is shown");
                Math.Abs(Red(frame, 20, 150) - 0x80).Should().BeLessThan(8, "outside the quad the original picture is kept");
            }

            (byte[] before, _) = FramesAt(both, 0.3);
            Red(before, 160, 90).Should().BeGreaterThan(0x30, "before the window the picture is as filmed");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static int Red(byte[] rgb, int x, int y) => rgb[((y * W) + x) * 3];

    private static int Green(byte[] rgb, int x, int y) => rgb[((y * W) + x) * 3 + 1];

    private static async Task<(string Compile, IReadOnlyList<(long Start, long End, string File)> Regions)> RenderGuardBothAsync(
        string dir, bool keyed = true, List<string>? regionArgs = null, List<string>? regionHashes = null)
    {
        string source = Path.Combine(dir, "base.mp4");
        string baseInput = keyed
            ? $"color=c=0x00FF00:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x404040:t=fill,drawbox=x=160:y=150:w=160:h=30:color=0x208040:t=fill"
            : $"color=c=0x804020:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x404040:t=fill,drawbox=x=160:y=150:w=160:h=30:color=0x208040:t=fill";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", baseInput, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);

        ResolvedScreenInsert guard = new("r0", string.Empty, 0.5, 1.5, Quad, 30, 1,
            Matte: keyed ? new VideoInsertChromaKey(0, 255, 0, 0.3, 0, 0.9) : null, TransferReflections: keyed, GuardFillColor: InsertPlateGuardPlanner.FillColor);
        List<string> compileArgs = ["-i", source];
        RunTimelinePlanner.AddInsertInput(compileArgs, guard);
        string chain = "[0:v]null[base];" + string.Join(";", ScreenInsertFilterBuilder.BuildFilterChain("[base]", [guard], W, H, _ => 1, "[vout]"));
        string compile = Path.Combine(dir, "compile.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg([.. compileArgs, "-filter_complex", chain, "-map", "[vout]", "-t", "2",
            "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", compile]);

        RunTimelineStepConfig config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableInserts = true };
        AnchorInsert kept = RunTimelinePlanner.BuildKeptInserts(config, [guard], null, W, H).Single();
        kept.Fill.Should().Be("#101010");

        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddInsert(kept);
        ShadowTimelineTarget shadow = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), shadow.ExecutionId, shadow.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. InsertTranslator.Translate(Author, [guard]).Actions]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(shadow, anchors.Settings), [batch]);
        fold.Dropped.Should().BeEmpty();

        EditTimelineSettings settings = shadowSettings();
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        List<Track> tracks = [new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]), .. fold.Document.Tracks];
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, tracks, [], null, null, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [Source] = new LocalAsset(source, "base|1", new MediaProbeResult(2, 30, 1, W, H, "h264", null, null)) };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{index}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
            regionArgs?.Add(string.Join(' ', argv.Args));
            regionHashes?.Add(RegionRecipeHasher.Hash(region, target, assets, "/fonts/none.ttf"));
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        return await Task.FromResult((compile, regions));
    }
}
