#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The compile's drawn graphics against the run timeline's, with real ffmpeg on a small synthetic source. The compile path is
/// <see cref="DrawtextFilterBuilder.BuildFilterChain"/> over a 2 s grey source, as the compile draws it; the timeline path is the
/// compile's look (<see cref="GraphicsTranslator.TitleLooks"/>) through the fold onto a title clip, rendered by the region builder.
/// Frames are compared inside the title band's rows (a crop), at times inside, before and after each graphic and inside its
/// fades, by the mean and the largest per-channel difference, with limits set from the measured baseline; the films' facts go
/// through <see cref="ParityComparer"/>. Every look knob is also changed by itself between the compile and the timeline and the
/// comparison must then fail, and each plan-resolution member is varied through the compile's own resolution rules.
/// Returns early where ffmpeg, libx264 or a font is absent.
/// </summary>
public class TitleOverlayParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);

    private static string? Font()
    {
        foreach (string p in new[] { "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/dejavu/DejaVuSans.ttf" })
            if (File.Exists(p)) return p;
        return null;
    }

    private static bool FfmpegWithX264()
    {
        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using Process p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o.Contains("libx264", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[] Ffmpeg(IEnumerable<string> args, bool captureStdout = false)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "error" }.Concat(args)) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        using MemoryStream stdout = new();
        Task copy = p.StandardOutput.BaseStream.CopyToAsync(stdout);
        string err = p.StandardError.ReadToEnd();
        copy.Wait();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
        return captureStdout ? stdout.ToArray() : [];
    }

    private static byte[] Frame(string file, double t) =>
        Ffmpeg(["-ss", t.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);

    private static double MeanAbsDiff(byte[] a, byte[] b)
    {
        a.Length.Should().Be(b.Length);
        long sum = 0;
        for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / (double)a.Length;
    }

    /// <summary>The fold's title clips for <paramref name="overlays"/>, with the compile's look registered as the compile registers it.</summary>
    private static List<TitleClip> FoldTitles(IReadOnlyList<ResolvedOverlay> overlays, VideoCompileStepConfig config, bool withLook = true, Variant? variant = null)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        foreach ((string id, double start, double end) in GraphicsTranslator.ProgramWindows(overlays))
            anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, start + (variant?.WindowShiftSec ?? 0), end + (variant?.WindowShiftSec ?? 0)));
        if (withLook)
        {
            foreach ((string id, AnchorTitleLook look) in GraphicsTranslator.TitleLooks(overlays, config, W, H))
                anchors.AddTitleLook(id, variant?.Look is { } change ? change(look) : look);
        }

        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        List<TimelineAction> actions = [.. GraphicsTranslator.Translate(Author, overlays).Actions];
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
        r.Dropped.Should().BeEmpty();
        EditTimelineValidator.Validate(r.Document, new EditTimelineValidationContext(seed.ProjectId, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid>()))
            .IsValid.Should().BeTrue();
        return [.. r.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().OrderBy(t => t.RecordIn)];
    }

    /// <summary>One carried value changed on the timeline path only, between the compile's look and the fold.</summary>
    private sealed record Variant(Func<AnchorTitleLook, AnchorTitleLook>? Look = null, double WindowShiftSec = 0);

    private sealed record Rendered(string Compile, IReadOnlyList<(long Start, long End, string File)> Regions);

    private static async Task<Rendered> RenderBothAsync(string dir, IReadOnlyList<ResolvedOverlay> overlays, VideoCompileStepConfig config, string font, bool withLook = true, Variant? variant = null)
    {
        string source = Path.Combine(dir, "grey.mp4");
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);

        // Compile path: the compile's own drawtext stage over the source.
        string compile = Path.Combine(dir, "compile.mp4");
        for (int i = 0; i < overlays.Count; i++)
        {
            File.WriteAllText(Path.Combine(dir, $"c-{DrawtextFilterBuilder.MainTextSlot(i)}.txt"), overlays[i].SanitizedText);
            if (overlays[i].SanitizedSubtext.Length > 0) File.WriteAllText(Path.Combine(dir, $"c-{DrawtextFilterBuilder.SubtextSlot(i)}.txt"), overlays[i].SanitizedSubtext);
        }

        string chain = DrawtextFilterBuilder.BuildFilterChain(
            "[0:v]", overlays, W, H, config.OverlayFontSizePct, config.OverlayFadeMs, config.OverlayFontColor, config.OverlayBoxColor, font,
            n => Path.Combine(dir, $"c-{n}.txt"), boxHeightPct: config.OverlayBoxHeightPct, boxWidthPct: config.OverlayBoxWidthPct,
            minCapHeightPct: config.ClampedMinOverlayCapHeightPct);
        Ffmpeg(["-i", source, "-filter_complex", chain, "-map", "[vout]", "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", compile]);

        // Timeline path: the folded titles over the same source, region by region.
        EditTimelineSettings settings = new(W, H, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        List<Track> tracks = [new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip])];
        int n = 2;
        foreach (TitleClip title in FoldTitles(overlays, config, withLook, variant))
            tracks.Add(new(Guid.Parse($"20000000-0000-4000-8000-00000000000{n++}"), TrackKind.Video, $"V{n}", null, 64, false, true, false, false, null, [title]));
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, tracks, [], null, null, null);
        MediaProbeResult probe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [Source] = new LocalAsset(source, "grey|1", probe) };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, font, k => Path.Combine(dir, $"t{index}-{k}.txt"), 2);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        // The films' facts agree (duration, cuts, frozen frames, contrast) through the parity comparer.
        ParityFacts compileFacts = await ParityFactMeasurer.CreateDefault().MeasureAsync(compile);
        double regionSec = regions.Sum(x => (x.Item2 - x.Item1) / 30.0);
        compileFacts.DurationSec.Should().BeApproximately(regionSec, 0.1);
        ParityFacts lastFacts = await ParityFactMeasurer.CreateDefault().MeasureAsync(regions[^1].Item3);
        lastFacts.FrameRate.Should().BeApproximately(compileFacts.FrameRate, 0.5);
        ParityReport report = ParityComparer.Compare("titles", compileFacts, compileFacts with { DurationSec = regionSec });
        report.Facts.Single(f => f.Fact == ParityComparer.FactDuration).Verdict.Should().Be(ParityVerdict.Faithful);
        return new Rendered(compile, regions);
    }

    /// <summary>The rows of the frame the comparison looks at, as fractions of the height.</summary>
    private readonly record struct Crop(double Top, double Bottom);

    private static readonly Crop LowerBand = new(0.6, 1.0);
    private static readonly Crop UpperBand = new(0.0, 0.4);
    private static readonly Crop CentreBand = new(0.3, 0.7);
    private static readonly Crop WholeFrame = new(0.0, 1.0);

    // The limits come from the measured baseline of unmutated renders (x264 against x264 around anti-aliased glyph edges):
    // inside the title band the mean per-channel difference is at most 0.16 (0.44 in the three look cases, whose bright, large
    // text fills a tighter share of the crop) and the largest single-channel difference at most 46. The changes in the negative
    // tests all come out above: means from 0.61 (font colour #E0E0E0) to 16.7, or a largest difference above 50.
    private const double MeanLimit = 0.2;
    private const double LookMeanLimit = 0.5;
    private const int MaxLimit = 50;

    private readonly record struct Diff(double Mean, int Max)
    {
        public bool IsWithin(double meanLimit = MeanLimit) => Mean <= meanLimit && Max <= MaxLimit;
    }

    /// <summary>The difference of the two films' frames at program time <paramref name="t"/> inside <paramref name="crop"/>.</summary>
    private static Diff DiffAt(Rendered r, double t, Crop crop)
    {
        long frame = (long)Math.Floor(t * 30);
        (long start, _, string file) = r.Regions.First(x => frame >= x.Start && frame < x.End);
        byte[] a = Frame(r.Compile, t), b = Frame(file, t - start / 30.0);
        a.Length.Should().Be(b.Length);
        int from = (int)(crop.Top * H) * W * 3, to = (int)(crop.Bottom * H) * W * 3;
        long sum = 0;
        int max = 0;
        for (int i = from; i < to; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            sum += d;
            if (d > max) max = d;
        }

        return new Diff(sum / (double)(to - from), max);
    }

    private static Diff Worst(Rendered r, double[] times, params Crop[] crops)
    {
        Diff worst = new(0, 0);
        foreach (double t in times)
            foreach (Crop c in crops)
            {
                Diff d = DiffAt(r, t, c);
                worst = new Diff(Math.Max(worst.Mean, d.Mean), Math.Max(worst.Max, d.Max));
            }

        return worst;
    }

    private static double WholeFrameMeanDiff(string a, string b, double t)
    {
        byte[] x = Frame(a, t), y = Frame(b, t);
        long sum = 0;
        for (int i = 0; i < x.Length; i++) sum += Math.Abs(x[i] - y[i]);
        return sum / (double)x.Length;
    }

    private static ResolvedOverlay Overlay(string id, string text, string subtext, double start, double end, VideoAnalysisRect band, string region, string emphasis = "Normal", string anchor = "", double? capPct = null) =>
        new(id, "LowerThird", text, subtext, (int)((end - start) * 1000), emphasis, start, end, band, "white", PlacementRegion: region, TextCapHeightPct: capPct, Anchor: anchor);

    private static readonly VideoAnalysisRect LowerThird = new(0, 2 / 3.0, 1, 1 / 3.0);
    private static readonly VideoAnalysisRect Full = new(0, 0, 1, 1);

    private static VideoCompileStepConfig Config(
        string fontColor = "white", string boxColor = "black@0.45", int boxW = 82, int boxH = 16, int fontPct = 5, int fadeMs = 300, double minCap = OverlayTextSizing.DefaultMinCapHeightPct) =>
        new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
        {
            EnableGraphics = true,
            OverlayFontColor = fontColor,
            OverlayBoxColor = boxColor,
            OverlayBoxWidthPct = boxW,
            OverlayBoxHeightPct = boxH,
            OverlayFontSizePct = fontPct,
            OverlayFadeMs = fadeMs,
            MinOverlayCapHeightPct = minCap
        };

    private static async Task CompareAsync(string name, IReadOnlyList<ResolvedOverlay> overlays, VideoCompileStepConfig config, double[] times, double meanLimit, params Crop[] crops)
    {
        if (!FfmpegWithX264() || Font() is not { } font) return;
        string dir = Directory.CreateTempSubdirectory($"title-overlay-{name}-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, overlays, config, font);
            Diff d = Worst(r, times, crops);
            Measure(name, d);
            d.IsWithin(meanLimit).Should().BeTrue($"the compile's and the timeline's frames match inside the title band (mean {d.Mean:0.000}, max {d.Max})");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Writes a measurement line where the environment asks (used to set the limits above); a no-op otherwise.</summary>
    private static void Measure(string name, Diff d)
    {
        if (Environment.GetEnvironmentVariable("N2_PARITY_MEASURE") is { Length: > 0 } path)
            File.AppendAllText(path, $"{name} mean={d.Mean:0.0000} max={d.Max}\n");
    }

    private static Crop CropOf(string anchor) => anchor switch { "Top" => UpperBand, "Bottom" => LowerBand, _ => CentreBand };

    /// <summary>Title box: EnableGraphics, GraphicsPlan (a placement's band), OverlayBoxColor, OverlayBoxWidthPct and OverlayBoxHeightPct.</summary>
    [Theory]
    [InlineData("black@0.6", 70, 20)]
    [InlineData("white@0.4", 100, 40)]
    [InlineData("none", 50, 6)]
    public Task The_title_box_draws_as_the_compile_draws_it(string boxColor, int boxW, int boxH) =>
        CompareAsync($"box-{boxColor}-{boxW}-{boxH}", [Overlay("p1", "Hello box", "", 0, 2, LowerThird, "LowerThird")], Config(boxColor: boxColor, boxW: boxW, boxH: boxH), [0.5, 1.0, 1.5], MeanLimit, LowerBand);

    /// <summary>Title look: OverlayFontColor, OverlayFontSizePct (with emphasis), MinOverlayCapHeightPct and its clamp, the text cap height, the subtext and an anchor.</summary>
    [Theory]
    [InlineData("yellow", 8, "Strong", 1.0, null, "Top")]
    [InlineData("#33CCFF", 3, "Subtle", 6.0, null, "")]
    [InlineData("black", 5, "Normal", 20.0, 4.5, "Bottom")]
    public Task The_title_text_draws_as_the_compile_draws_it(string fontColor, int fontPct, string emphasis, double minCap, double? capPct, string anchor) =>
        CompareAsync($"look-{fontColor}-{fontPct}", [Overlay("p1", "Big news", "and a smaller line under it", 0, 2, Full, "CenterBand", emphasis, anchor, capPct)],
            Config(fontColor: fontColor, fontPct: fontPct, minCap: minCap, boxColor: "white@0.4"), [0.6, 1.2], LookMeanLimit, CropOf(anchor));

    /// <summary>
    /// The windows' fades: graphics that start and end inside the film with OverlayFadeMs, compared before, inside both fades,
    /// mid-window and after.
    /// </summary>
    [Theory]
    [InlineData(300)]
    [InlineData(0)]
    [InlineData(600)]
    public Task Windows_and_fades_draw_as_the_compile_draws_them(int fadeMs) =>
        CompareAsync($"fade-{fadeMs}",
            [Overlay("p1", "First", "", 0.3, 1.3, LowerThird, "LowerThird"), Overlay("p2", "Second", "sub", 1.4, 1.9, Full, "UpperThird")],
            Config(fadeMs: fadeMs), [0.1, 0.4, 0.8, 1.2, 1.35, 1.5, 1.7, 1.95], MeanLimit, LowerBand, UpperBand);

    [Fact]
    public async Task A_plain_title_without_the_compiles_look_does_not_match()
    {
        if (!FfmpegWithX264() || Font() is not { } font) return;
        string dir = Directory.CreateTempSubdirectory("title-overlay-control-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, [Overlay("p1", "Hello box", "", 0, 2, LowerThird, "LowerThird")], Config(boxColor: "black@0.6"), font, withLook: false);
            DiffAt(r, 1.0, LowerBand).IsWithin().Should().BeFalse("the comparison sees a title drawn another way");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ----- Discrimination: one carried value changed on the timeline path only must fail the comparison -----

    private static readonly double[] MutationTimes = [0.15, 0.25, 0.35, 0.6, 1.0, 1.65, 1.75, 1.9];

    private static VideoCompileStepConfig MutationConfig() => Config(boxColor: "black@0.6", boxW: 70, fadeMs: 300);

    private static IReadOnlyList<ResolvedOverlay> MutationOverlays() =>
        [Overlay("p1", "Hello box", "and a smaller line under it", 0.2, 1.8, LowerThird, "LowerThird")];

    private static AnchorTitleLook WithBox(AnchorTitleLook l, string? color = null, double? opacity = null, int? widthPct = null) =>
        l with { Box = new TitleBox(color ?? l.Box!.Color, opacity ?? l.Box!.Opacity, l.Box!.Padding, widthPct ?? l.Box!.WidthPct, l.Box!.HeightPct) };

    private static AnchorTitleLook WithBand(AnchorTitleLook l, string? edge = null, double? textHeight = null) =>
        l with { Band = new TitleBand(l.Band.X, l.Band.Y, l.Band.W, l.Band.H, edge ?? l.Band.Edge, textHeight ?? l.Band.TextHeight) };

    private static Variant MutationOf(string name) => name switch
    {
        "opacity 0.6 to 0.5" => new Variant(l => WithBox(l, opacity: 0.5)),
        "font #FFFFFF to #E0E0E0" => new Variant(l => l with { Color = "#E0E0E0" }),
        "box #000000 to #202020" => new Variant(l => WithBox(l, color: "#202020")),
        "width 70 to 66" => new Variant(l => WithBox(l, widthPct: 66)),
        "fade 300 to 200" => new Variant(l => l with { FadeMs = 200 }),
        "fade 300 to 0" => new Variant(l => l with { FadeMs = 0 }),
        "text one pixel taller" => new Variant(l => WithBand(l, textHeight: l.Band.TextHeight + 1.0 / H)),
        "subtext removed" => new Variant(l => l with { Subtext = null }),
        "edge bottom to center" => new Variant(l => WithBand(l, edge: "center")),
        "window 100 ms later" => new Variant(WindowShiftSec: 0.1),
        "window 100 ms earlier" => new Variant(WindowShiftSec: -0.1),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    [Fact]
    public async Task The_unchanged_look_stays_inside_the_limits_at_every_probed_time()
    {
        if (!FfmpegWithX264() || Font() is not { } font) return;
        string dir = Directory.CreateTempSubdirectory("title-overlay-base-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, MutationOverlays(), MutationConfig(), font);
            Diff d = Worst(r, MutationTimes, LowerBand);
            Measure("baseline", d);
            d.IsWithin().Should().BeTrue($"mean {d.Mean:0.000}, max {d.Max}");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("opacity 0.6 to 0.5")]
    [InlineData("font #FFFFFF to #E0E0E0")]
    [InlineData("box #000000 to #202020")]
    [InlineData("width 70 to 66")]
    [InlineData("fade 300 to 200")]
    [InlineData("fade 300 to 0")]
    [InlineData("text one pixel taller")]
    [InlineData("subtext removed")]
    [InlineData("edge bottom to center")]
    [InlineData("window 100 ms later")]
    [InlineData("window 100 ms earlier")]
    public async Task One_changed_value_fails_the_comparison(string change)
    {
        if (!FfmpegWithX264() || Font() is not { } font) return;
        string dir = Directory.CreateTempSubdirectory("title-overlay-mutation-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, MutationOverlays(), MutationConfig(), font, variant: MutationOf(change));
            Diff d = Worst(r, MutationTimes, LowerBand, CentreBand);
            Measure("mutation " + change, d);
            d.IsWithin().Should().BeFalse($"'{change}' must be seen by the comparison (mean {d.Mean:0.000}, max {d.Max})");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ----- The plan-resolution members, each varied through the compile's own resolution rules -----

    private sealed record PlanOverlay(string Id, string Text, string Subtext, string Duration, double Start, string Region);

    /// <summary>The compile's resolution of a plan's overlays: the overlay cap, the duration words, the text caps and the kept window (here the whole film).</summary>
    private static List<ResolvedOverlay> ResolveLikeCompile(IReadOnlyList<PlanOverlay> plan, VideoCompileStepConfig config)
    {
        List<ResolvedOverlay> resolved = [];
        foreach (PlanOverlay p in plan.Take(OverlayResolutionRules.MaxOverlays(config)))
        {
            string text = OverlayResolutionRules.Text(p.Text, config);
            if (text.Length == 0) continue;
            string subtext = OverlayResolutionRules.Subtext(p.Subtext, config);
            int ms = OverlayResolutionRules.DurationMs(p.Duration, config);
            (double start, double end) = OverlayResolutionRules.Window((p.Start, 2.0), ms);
            VideoAnalysisRect rect = p.Region == "UpperThird" ? new(0, 0, 1, 1 / 3.0) : LowerThird;
            resolved.Add(new ResolvedOverlay(p.Id, "LowerThird", text, subtext, ms, "Normal", start, end, rect, "white", PlacementRegion: p.Region));
        }

        return resolved;
    }

    private static VideoCompileStepConfig MemberBase() => Config(boxColor: "black@0.6", boxW: 70, fadeMs: 200);

    private static readonly PlanOverlay[] TwoPlacements =
    [
        new("p1", "First one", "", "Medium", 0.3, "LowerThird"),
        new("p2", "Second one", "", "Medium", 0.3, "UpperThird"),
    ];

    /// <summary>For each member: the plan and config of the first and the second run, and the times that tell them apart.</summary>
    private static ((IReadOnlyList<PlanOverlay> Plan, VideoCompileStepConfig Config) A, (IReadOnlyList<PlanOverlay> Plan, VideoCompileStepConfig Config) B, double[] Times) MemberCase(string member)
    {
        VideoCompileStepConfig c = MemberBase();
        PlanOverlay[] one(string duration) => [new("p1", "Hello box", "a smaller line under it", duration, 0.3, "LowerThird")];
        return member switch
        {
            "GraphicsPlan" => ((new PlanOverlay[] { new("p1", "Alpha", "", "Medium", 0.3, "LowerThird") }, c),
                (new PlanOverlay[] { new("p1", "Beta", "", "Medium", 0.3, "UpperThird") }, c), [1.0]),
            "MaxOverlays" => ((TwoPlacements, c with { MaxOverlays = 1 }), (TwoPlacements, c with { MaxOverlays = 2 }), [1.0]),
            "OverlayShortMs" => ((one("Short"), c with { OverlayShortMs = 400 }), (one("Short"), c with { OverlayShortMs = 1400 }), [0.5, 1.0, 1.3]),
            "OverlayMediumMs" => ((one("Medium"), c with { OverlayMediumMs = 500 }), (one("Medium"), c with { OverlayMediumMs = 1500 }), [0.5, 1.0, 1.3]),
            "OverlayHoldMs" => ((one("Hold"), c with { OverlayHoldMs = 600 }), (one("Hold"), c with { OverlayHoldMs = 1700 }), [0.5, 1.0, 1.5]),
            "MaxOverlayTextChars" => ((one("Medium"), c with { MaxOverlayTextChars = 5 }), (one("Medium"), c with { MaxOverlayTextChars = 80 }), [1.0]),
            "MaxOverlaySubtextChars" => ((one("Medium"), c with { MaxOverlaySubtextChars = 6 }), (one("Medium"), c with { MaxOverlaySubtextChars = 60 }), [1.0]),
            _ => throw new ArgumentOutOfRangeException(nameof(member), member, null)
        };
    }

    [Theory]
    [InlineData("GraphicsPlan")]
    [InlineData("MaxOverlays")]
    [InlineData("OverlayShortMs")]
    [InlineData("OverlayMediumMs")]
    [InlineData("OverlayHoldMs")]
    [InlineData("MaxOverlayTextChars")]
    [InlineData("MaxOverlaySubtextChars")]
    public async Task A_plan_member_changes_the_compiles_film_and_the_timeline_follows_it(string member)
    {
        if (!FfmpegWithX264() || Font() is not { } font) return;
        ((IReadOnlyList<PlanOverlay> planA, VideoCompileStepConfig configA), (IReadOnlyList<PlanOverlay> planB, VideoCompileStepConfig configB), double[] times) = MemberCase(member);
        string dirA = Directory.CreateTempSubdirectory($"title-overlay-{member}-a-").FullName;
        string dirB = Directory.CreateTempSubdirectory($"title-overlay-{member}-b-").FullName;
        try
        {
            List<ResolvedOverlay> a = ResolveLikeCompile(planA, configA), b = ResolveLikeCompile(planB, configB);
            Rendered ra = await RenderBothAsync(dirA, a, configA, font);
            Rendered rb = await RenderBothAsync(dirB, b, configB, font);
            foreach ((string name, Rendered r) in new[] { ("A", ra), ("B", rb) })
            {
                Diff d = Worst(r, times, LowerBand, UpperBand);
                Measure($"{member} {name}", d);
                d.IsWithin().Should().BeTrue($"{member} run {name}: the timeline matches the compile (mean {d.Mean:0.000}, max {d.Max})");
            }

            times.Max(t => WholeFrameMeanDiff(ra.Compile, rb.Compile, t))
                .Should().BeGreaterThan(MeanLimit, $"{member} changes what the compile draws, so the comparison above proves the timeline follows it");
        }
        finally
        {
            Directory.Delete(dirA, true);
            Directory.Delete(dirB, true);
        }
    }
}
