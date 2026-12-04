#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using Xunit.Abstractions;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The run timeline's derived insert content against the compile's: a content file with a near-black stretch is
/// blackdetected with the compile's own thresholds, re-encoded video-only with the dip frozen, and the timeline's
/// insert picture and timing are measured against the compile's delivered insert with real ffmpeg.
/// </summary>
public class InsertContentDipsParityRealFfmpegTests
{
    private const int W = 320, H = 180, Fps = 30;

    private readonly ITestOutputHelper _output;

    public InsertContentDipsParityRealFfmpegTests(ITestOutputHelper output) => _output = output;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);
    private static readonly AssetRef Content = new(AssetRefKind.ProjectFile, ContentFile, null);

    private static readonly QuadCorners Quad = new(
        new QuadPoint(80, 40), new QuadPoint(240, 40), new QuadPoint(240, 140), new QuadPoint(80, 140));

    private static readonly InsertQuadFrame[] CompileQuad =
    [
        new(0, 80, 40, 240, 40, 80, 140, 240, 140),
        new(60, 80, 40, 240, 40, 80, 140, 240, 140),
    ];

    private static EditTimelineSettings Settings() =>
        new(W, H, new Rational(Fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static string MakeContent(string dir, bool withDip)
    {
        string path = Path.Combine(dir, withDip ? "content-dip.mp4" : "content-clean.mp4");
        string filter = withDip
            ? "color=c=0x2060e0:s=320x180:r=30:d=2,drawbox=x=0:y=0:w=320:h=180:color=black:t=fill:enable='between(t\\,0.8\\,1.16)'"
            : "color=c=0x2060e0:s=320x180:r=30:d=2";
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", filter, "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", path]);
        return path;
    }

    private static List<(double Start, double End)> Detect(string path)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[]
        {
            "-hide_banner", "-nostdin", "-nostats", "-loglevel", "info", "-i", path, "-an",
            "-vf", InsertContentDipStage.BlackDetectFilter, "-f", "null", "-"
        })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
        return ScreenInsertResolver.ParseBlackDetect(err);
    }

    private static string CompileContent(string dir, string content, List<(double Start, double End)> dips, InsertContentDipMode mode)
    {
        string path = Path.Combine(dir, "compile-content.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(
        [
            "-i", content, "-an", "-vf",
            ScreenInsertResolver.BuildInsertDipFilter(dips, mode, Fps, 1, 2.0),
            "-c:v", "libx264", "-crf", "16", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-y", path
        ]);
        return path;
    }

    private static string CompileFilm(string dir, string source, string content)
    {
        ResolvedScreenInsert resolved = new("r0", content, 0.3, 1.7, CompileQuad, Fps, 1);
        string chain = "[0:v]null[base];" + string.Join(";", ScreenInsertFilterBuilder.BuildFilterChain("[base]", [resolved], W, H, _ => 1, "[vout]"));
        string path = Path.Combine(dir, "compile.mp4");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", source, "-i", content, "-filter_complex", chain, "-map", "[vout]", "-t", "2",
            "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", path]);
        return path;
    }

    private static InsertClip Insert(string? dips, long recordIn = 9, long recordOut = 51) =>
        new(Guid.Parse("30000000-0000-4000-8000-000000000001"), "insert", recordIn, recordOut, Content,
            new Keyframed<QuadCorners>(Quad), ContentDips: dips);

    private static CountingVideoToolRunner Runner() =>
        new(new FfmpegVideoToolRunner(Options.Create(new VideoEditingOptions()), NullLogger<FfmpegVideoToolRunner>.Instance));

    private static async Task<(string Compile, IReadOnlyList<(long Start, long End, string File)>, string Derived, LocalAsset DerivedAsset)> RenderTimelineAsync(
        string dir, string source, string content, InsertClip insert, InsertContentDipMode mode)
    {
        string cacheDir = Path.Combine(dir, "cache");
        CountingVideoToolRunner runner = Runner();
        IReadOnlyDictionary<AssetRef, LocalAsset> assets = new Dictionary<AssetRef, LocalAsset>
        {
            [Source] = new LocalAsset(source, "base|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            [Content] = new LocalAsset(content, "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
        };

        InsertContentDipStage.Outcome derived = await InsertContentDipStage.ApplyAsync(
            [insert], assets, runner, TimeSpan.FromSeconds(120), cacheDir, NullLogger.Instance, CancellationToken.None);
        derived.Assets.Should().ContainKey(new InsertContentDipStage.ContentDipsRef(Content, insert.ContentDips!));

        MediaClip baseClip = new(Guid.Parse("40000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", Settings(),
            [new Track(Guid.Parse("50000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]),
             new Track(Guid.Parse("50000000-0000-4000-8000-000000000002"), TrackKind.Video, "V2", null, 64, false, true, false, false, null, [insert])],
            [], null, null, null);

        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings());
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(
                region, target, assets, output, "/fonts/none.ttf", k => Path.Combine(dir, $"t{index}-{k}.txt"), 2,
                insertContentAssets: derived.Assets);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile]))
                File.WriteAllText(file.Path, file.Contents);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        string compile = CompileFilm(dir, source, CompileContent(dir, content, Detect(content), mode));
        return (compile, regions, derived.Assets[new InsertContentDipStage.ContentDipsRef(Content, insert.ContentDips!)].LocalPath, derived.Assets[new InsertContentDipStage.ContentDipsRef(Content, insert.ContentDips!)]);
    }

    private static (byte[] Compile, byte[] Timeline) FramesAt((string Compile, IReadOnlyList<(long, long, string)> Regions, string Derived, LocalAsset DerivedAsset) r, double t)
    {
        long frame = (long)Math.Round(t * Fps);
        (long start, _, string file) = r.Regions.First(x => frame >= x.Item1 && frame < x.Item2);
        return (MediaOverlayParityRealFfmpegTests.Frame(r.Compile, t), MediaOverlayParityRealFfmpegTests.Frame(file, Math.Max(0, t - (start / (double)Fps))));
    }

    [Fact]
    public async Task A_dip_is_frozen_in_the_timelines_insert_exactly_as_the_compile_freezes_it()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-dips-parity-").FullName;
        try
        {
            string source = Path.Combine(dir, "base.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
            string content = MakeContent(dir, withDip: true);
            Detect(content).Should().NotBeEmpty("the fixture really has a near-black stretch");

            var both = await RenderTimelineAsync(dir, source, content, Insert("Freeze"), InsertContentDipMode.Freeze);

            byte[] stageCopy = File.ReadAllBytes(both.Derived);
            byte[] compileCopy = File.ReadAllBytes(Path.Combine(dir, "compile-content.mp4"));
            _output.WriteLine($"freeze derived copy: stage {stageCopy.Length} bytes, compile {compileCopy.Length} bytes, identical={stageCopy.SequenceEqual(compileCopy)}");
            stageCopy.Should().Equal(compileCopy, "the stage reproduces the compile's substituted copy exactly");

            foreach (double t in new[] { 0.5, 0.9, 1.05, 1.15, 1.3, 1.6 })
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                double whole = MediaOverlayParityRealFfmpegTests.RectDiff(c, tl);
                double quad = MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84));
                _output.WriteLine($"freeze t={t:0.00} whole={whole:F4} quad={quad:F4}");
                whole.Should().BeLessThan(2.0, $"whole frame at {t}");
                quad.Should().BeLessThan(3.0, $"inside the quad at {t}");
            }

            (byte[] dipCompile, byte[] dipTimeline) = FramesAt(both, 1.25);
            MediaOverlayParityRealFfmpegTests.RectDiff(dipCompile, dipTimeline, (88, 48, 144, 84)).Should().BeLessThan(3.0, "the dip is frozen, not black");
            dipTimeline[(((70 * W) + 110) * 3) + 2].Should().BeGreaterThan(150, "the frozen frame is the content's good frame, not black");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_cut_dip_shortens_the_timelines_copy_exactly_as_the_compile_cuts_it()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-dips-cut-").FullName;
        try
        {
            string source = Path.Combine(dir, "base.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
            string content = MakeContent(dir, withDip: true);
            List<(double Start, double End)> dips = Detect(content);
            double removed = dips.Sum(d => d.End - d.Start);

            var both = await RenderTimelineAsync(dir, source, content, Insert("Cut"), InsertContentDipMode.Cut);

            byte[] stageCopy = File.ReadAllBytes(both.Derived);
            byte[] compileCopy = File.ReadAllBytes(Path.Combine(dir, "compile-content.mp4"));
            _output.WriteLine($"cut derived copy: stage {stageCopy.Length} bytes, compile {compileCopy.Length} bytes, identical={stageCopy.SequenceEqual(compileCopy)}");
            stageCopy.Should().Equal(compileCopy, "the stage reproduces the compile's substituted copy exactly");

            both.DerivedAsset.Probe.DurationSec.Should().BeApproximately(2.0 - removed, 0.1, "the cut copy loses exactly the black stretch");
            foreach (double t in new[] { 0.5, 0.9, 1.05, 1.3, 1.6 })
            {
                (byte[] c, byte[] tl) = FramesAt(both, t);
                double whole = MediaOverlayParityRealFfmpegTests.RectDiff(c, tl);
                double quad = MediaOverlayParityRealFfmpegTests.RectDiff(c, tl, (88, 48, 144, 84));
                _output.WriteLine($"cut t={t:0.00} whole={whole:F4} quad={quad:F4}");
                whole.Should().BeLessThan(2.0, $"whole frame at {t}");
                quad.Should().BeLessThan(3.0, $"inside the quad at {t}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task One_content_file_with_two_treatments_gets_two_distinct_copies()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-dips-two-modes-").FullName;
        try
        {
            string content = MakeContent(dir, withDip: true);
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(content, "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };
            InsertClip freeze = new(Guid.Parse("30000000-0000-4000-8000-000000000001"), "freeze", 9, 51, Content,
                new Keyframed<QuadCorners>(Quad), ContentDips: "Freeze");
            InsertClip cut = new(Guid.Parse("30000000-0000-4000-8000-000000000002"), "cut", 9, 51, Content,
                new Keyframed<QuadCorners>(Quad), ContentDips: "Cut");
            CountingVideoToolRunner runner = Runner();

            InsertContentDipStage.Outcome outcome = await InsertContentDipStage.ApplyAsync(
                [freeze, cut], assets, runner, TimeSpan.FromSeconds(120), Path.Combine(dir, "cache"),
                NullLogger.Instance, CancellationToken.None);

            InsertContentDipStage.ContentDipsRef freezeKey = new(Content, "Freeze");
            InsertContentDipStage.ContentDipsRef cutKey = new(Content, "Cut");
            outcome.Assets.Should().ContainKeys(freezeKey, cutKey);
            outcome.Assets[freezeKey].LocalPath.Should().NotBe(outcome.Assets[cutKey].LocalPath);
            RegionFilterGraphBuilder.InsertAsset(freeze, assets, outcome.Assets).Should().Be(outcome.Assets[freezeKey]);
            RegionFilterGraphBuilder.InsertAsset(cut, assets, outcome.Assets).Should().Be(outcome.Assets[cutKey]);
            runner.FfmpegCount.Should().Be(4, "one blackdetect and one re-encode per treatment");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_content_file_with_no_black_keeps_its_original_bytes()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-dips-clean-").FullName;
        try
        {
            string source = Path.Combine(dir, "base.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
            string content = MakeContent(dir, withDip: false);
            InsertClip clip = Insert("Freeze");
            CountingVideoToolRunner runner = Runner();
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(content, "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };

            InsertContentDipStage.Outcome derived = await InsertContentDipStage.ApplyAsync(
                [clip], assets, runner, TimeSpan.FromSeconds(120), Path.Combine(dir, "cache"), NullLogger.Instance, CancellationToken.None);

            derived.Assets.Should().BeEmpty("nothing is substituted");
            Directory.GetFiles(Path.Combine(dir, "cache"), "*.mp4").Should().BeEmpty("no derivative copy is written");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task The_derived_copy_is_cached_and_a_second_run_makes_no_new_derivative()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("insert-dips-cache-").FullName;
        try
        {
            string content = MakeContent(dir, withDip: true);
            string cacheDir = Path.Combine(dir, "cache");
            InsertClip clip = Insert("Freeze");
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(content, "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };

            CountingVideoToolRunner first = Runner();
            InsertContentDipStage.Outcome one = await InsertContentDipStage.ApplyAsync(
                [clip], assets, first, TimeSpan.FromSeconds(120), cacheDir, NullLogger.Instance, CancellationToken.None);
            one.Assets.Should().ContainKey(new InsertContentDipStage.ContentDipsRef(Content, "Freeze"));
            first.FfmpegCount.Should().Be(2, "one blackdetect and one re-encode");
            string derivedPath = one.Assets[new InsertContentDipStage.ContentDipsRef(Content, "Freeze")].LocalPath;
            File.Exists(derivedPath).Should().BeTrue();

            CountingVideoToolRunner second = Runner();
            InsertContentDipStage.Outcome two = await InsertContentDipStage.ApplyAsync(
                [clip], assets, second, TimeSpan.FromSeconds(120), cacheDir, NullLogger.Instance, CancellationToken.None);
            second.FfmpegCount.Should().Be(0, "the second run reuses the cached derivative");
            two.Assets[new InsertContentDipStage.ContentDipsRef(Content, "Freeze")].LocalPath.Should().Be(derivedPath);
            Directory.GetFiles(cacheDir, "*.mp4").Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task An_insert_without_the_setting_runs_no_stage_and_writes_no_derivative()
    {
        string dir = Directory.CreateTempSubdirectory("insert-dips-absent-").FullName;
        try
        {
            string cacheDir = Path.Combine(dir, "cache");
            CountingVideoToolRunner runner = Runner();
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(Path.Combine(dir, "content.mp4"), "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };

            InsertContentDipStage.Outcome derived = await InsertContentDipStage.ApplyAsync(
                [Insert(null)], assets, runner, TimeSpan.FromSeconds(30), cacheDir, NullLogger.Instance, CancellationToken.None);

            derived.Assets.Should().BeEmpty();
            runner.FfmpegCount.Should().Be(0, "no stage runs");
            Directory.Exists(cacheDir).Should().BeFalse("no derivative is written");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_decode_failure_degrades_open_and_names_the_insert_without_a_path()
    {
        string dir = Directory.CreateTempSubdirectory("insert-dips-degraded-").FullName;
        try
        {
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(Path.Combine(dir, "content.mp4"), "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };

            InsertContentDipStage.Outcome outcome = await InsertContentDipStage.ApplyAsync(
                [Insert("Freeze")], assets, new FailingRunner("Conversion failed!"), TimeSpan.FromSeconds(30),
                Path.Combine(dir, "cache"), NullLogger.Instance, CancellationToken.None);

            outcome.Assets.Should().BeEmpty("the original content is composited");
            outcome.DegradedInserts.Should().Equal(Insert("Freeze").Name);
            string warning = InsertContentDipStage.DegradedMessage(outcome.DegradedInserts);
            warning.Should().Contain(Insert("Freeze").Name).And.NotContain(dir);
            warning.Should().NotContainAny("/", "\\");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task An_unreadable_content_file_is_refused_with_a_sentence_and_nothing_is_written()
    {
        string dir = Directory.CreateTempSubdirectory("insert-dips-unreadable-").FullName;
        try
        {
            string cacheDir = Path.Combine(dir, "cache");
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Content] = new LocalAsset(Path.Combine(dir, "missing.mp4"), "content|1", new MediaProbeResult(2, Fps, 1, W, H, "h264", null, null)),
            };

            Func<Task> act = () => InsertContentDipStage.ApplyAsync(
                [Insert("Freeze")], assets, new UnreadableRunner(), TimeSpan.FromSeconds(30), cacheDir,
                NullLogger.Instance, CancellationToken.None);

            InsertContentUnreadableException ex = (await act.Should().ThrowAsync<InsertContentUnreadableException>()).Which;
            ex.Message.Should().Contain("could not be read").And.Contain("film was not made");
            Directory.Exists(cacheDir).Should().BeFalse("nothing is published");
            if (Directory.Exists(cacheDir))
                Directory.GetFiles(cacheDir, "*", SearchOption.AllDirectories).Should().BeEmpty("no derivative or marker is written");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class FailingRunner(string stderr) : IVideoToolRunner
    {
        private VideoToolResult Failed => new(1, string.Empty, stderr, false);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Task.FromResult(Failed);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(Failed);
    }

    private sealed class UnreadableRunner : IVideoToolRunner
    {
        private static readonly VideoToolResult Refused = new(1, string.Empty, "Invalid data found when processing input", false);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Task.FromResult(Refused);

        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Task.FromResult(Refused);
    }
}
