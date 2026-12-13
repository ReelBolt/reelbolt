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
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The titles the planner resolves, folded onto a run timeline and rendered region by region with the real ffmpeg over a flat grey film,
/// checked on the rendered pixels alone: box, text colour, windows and fades, and each plan-resolution member changing the film.
/// Returns early where ffmpeg, libx264 or a font is absent.
/// </summary>
public class TitleOverlayRenderRealFfmpegTests
{
    private const int W = 320, H = 180;
    private const int Grey = 0x40;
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

    private static List<TitleClip> FoldTitles(IReadOnlyList<ResolvedOverlay> overlays, RunTimelineStepConfig config)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        foreach ((string id, double start, double end) in GraphicsTranslator.ProgramWindows(overlays))
            anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, start, end));
        foreach ((string id, AnchorTitleLook look) in GraphicsTranslator.TitleLooks(overlays, config, W, H))
            anchors.AddTitleLook(id, look);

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

    private sealed record Rendered(IReadOnlyList<(long Start, long End, string File)> Regions)
    {
        public byte[] FrameAt(double t)
        {
            long frame = (long)Math.Floor(t * 30);
            (long start, _, string file) = Regions.First(x => frame >= x.Start && frame < x.End);
            return Frame(file, t - start / 30.0);
        }
    }

    private static Rendered Render(string dir, IReadOnlyList<ResolvedOverlay> overlays, RunTimelineStepConfig config, string font)
    {
        string source = Path.Combine(dir, "grey.mp4");
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
        EditTimelineSettings settings = new(W, H, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        List<Track> tracks = [new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip])];
        int n = 2;
        foreach (TitleClip title in FoldTitles(overlays, config))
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

        regions.Sum(x => (x.Item2 - x.Item1) / 30.0).Should().BeApproximately(2.0, 0.05, "the titles never change the film's length");
        return new Rendered(regions);
    }

    private readonly record struct Crop(double Top, double Bottom);

    private static readonly Crop LowerBand = new(0.6, 1.0);
    private static readonly Crop UpperBand = new(0.0, 0.4);
    private static readonly Crop CentreBand = new(0.3, 0.7);

    private const double MeanLimit = 0.2;

    private static IEnumerable<(int R, int G, int B)> PixelsIn(byte[] frame, Crop crop)
    {
        for (int i = (int)(crop.Top * H) * W * 3; i < (int)(crop.Bottom * H) * W * 3; i += 3) yield return (frame[i], frame[i + 1], frame[i + 2]);
    }

    private static double MeanLevel(byte[] frame, Crop crop) => PixelsIn(frame, crop).Average(p => (p.R + p.G + p.B) / 3.0);

    private static double MeanOffGrey(byte[] frame, Crop crop) => PixelsIn(frame, crop).Average(p => (Math.Abs(p.R - Grey) + Math.Abs(p.G - Grey) + Math.Abs(p.B - Grey)) / 3.0);

    private static double WholeFrameMeanDiff(byte[] x, byte[] y)
    {
        long sum = 0;
        for (int i = 0; i < x.Length; i++) sum += Math.Abs(x[i] - y[i]);
        return sum / (double)x.Length;
    }

    private static Crop CropOf(string anchor) => anchor switch { "Top" => UpperBand, "Bottom" => LowerBand, _ => CentreBand };

    private static ResolvedOverlay Overlay(string id, string text, string subtext, double start, double end, VideoAnalysisRect band, string region, string emphasis = "Normal", string anchor = "", double? capPct = null) =>
        new(id, "LowerThird", text, subtext, (int)((end - start) * 1000), emphasis, start, end, band, "white", PlacementRegion: region, TextCapHeightPct: capPct, Anchor: anchor);

    private static readonly VideoAnalysisRect LowerThird = new(0, 2 / 3.0, 1, 1 / 3.0);
    private static readonly VideoAnalysisRect Full = new(0, 0, 1, 1);

    private static RunTimelineStepConfig Config(
        string fontColor = "white", string boxColor = "black@0.45", int boxW = 82, int boxH = 16, int fontPct = 5, int fadeMs = 300, double minCap = OverlayTextSizing.DefaultMinCapHeightPct) =>
        new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with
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

    private sealed record PlanOverlay(string Id, string Text, string Subtext, string Duration, double Start, string Region);

    /// <summary>The planner's resolution of a plan's overlays: the overlay cap, the duration words, the text caps and the kept window (here the whole film).</summary>
    private static List<ResolvedOverlay> ResolveLikePlanner(IReadOnlyList<PlanOverlay> plan, RunTimelineStepConfig config)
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

    private static RunTimelineStepConfig MemberBase() => Config(boxColor: "black@0.6", boxW: 70, fadeMs: 200);

    private static readonly PlanOverlay[] TwoPlacements =
    [
        new("p1", "First one", "", "Medium", 0.3, "LowerThird"),
        new("p2", "Second one", "", "Medium", 0.3, "UpperThird"),
    ];

    /// <summary>For each member: the plan and config of the first and the second run, and the times that tell them apart.</summary>
    private static ((IReadOnlyList<PlanOverlay> Plan, RunTimelineStepConfig Config) A, (IReadOnlyList<PlanOverlay> Plan, RunTimelineStepConfig Config) B, double[] Times) MemberCase(string member)
    {
        RunTimelineStepConfig c = MemberBase();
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

    private static (int R, int G, int B) Colour(string name) => name switch
    {
        "yellow" => (255, 255, 0),
        "black" => (0, 0, 0),
        _ => (Convert.ToInt32(name[1..3], 16), Convert.ToInt32(name[3..5], 16), Convert.ToInt32(name[5..7], 16))
    };

    private static void InTempDir(string name, Action<string, string> body)
    {
        string font = Font()!;
        string dir = Directory.CreateTempSubdirectory($"title-overlay-render-{name}-").FullName;
        try
        {
            body(dir, font);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [X264Theory]
    [InlineData("black@0.6", 70, 20, -1)]
    [InlineData("white@0.4", 100, 40, 1)]
    [InlineData("none", 50, 6, 0)]
    public void The_title_box_draws_its_colour_inside_the_band_and_nothing_outside_the_window(string boxColor, int boxW, int boxH, int shade) =>
        InTempDir($"box-{boxW}", (dir, font) =>
        {
            // Given a lower-third title over the whole grey film
            Rendered r = Render(dir, [Overlay("p1", "Hello box", "", 0, 2, LowerThird, "LowerThird")], Config(boxColor: boxColor, boxW: boxW, boxH: boxH), font);

            // When the band is read mid-window
            byte[] frame = r.FrameAt(1.0);

            // Then a box shades it, or bare text marks it
            double level = MeanLevel(frame, LowerBand);
            if (shade < 0) level.Should().BeLessThan(Grey - 5, "a black box darkens the band");
            if (shade > 0) level.Should().BeGreaterThan(Grey + 5, "a white box lightens the band");
            if (shade == 0) PixelsIn(frame, LowerBand).Count(p => p.R > 200 && p.G > 200 && p.B > 200).Should().BeGreaterThan(20, "white text without a box");

            // And the upper band stays the grey film
            MeanOffGrey(frame, UpperBand).Should().BeLessThan(3);
        });

    [X264Theory]
    [InlineData("yellow", 8, "Strong", 1.0, null, "Top")]
    [InlineData("#33CCFF", 3, "Subtle", 6.0, null, "")]
    [InlineData("black", 5, "Normal", 20.0, 4.5, "Bottom")]
    public void The_title_text_draws_in_its_colour_where_its_anchor_puts_it(string fontColor, int fontPct, string emphasis, double minCap, double? capPct, string anchor) =>
        InTempDir($"look-{fontPct}", (dir, font) =>
        {
            // Given a full-frame title with a subtext and an anchor
            Rendered r = Render(dir, [Overlay("p1", "Big news", "and a smaller line under it", 0, 2, Full, "CenterBand", emphasis, anchor, capPct)],
                Config(fontColor: fontColor, fontPct: fontPct, minCap: minCap, boxColor: "white@0.4"), font);

            // When the anchored band is read
            (int R, int G, int B) want = Colour(fontColor);
            int Hits(double t) => PixelsIn(r.FrameAt(t), CropOf(anchor)).Count(p => Math.Abs(p.R - want.R) < 50 && Math.Abs(p.G - want.G) < 50 && Math.Abs(p.B - want.B) < 50);

            // Then glyphs of the font colour are drawn there
            Hits(0.6).Should().BeGreaterThan(10, $"{fontColor} text in the {anchor} band");
            Hits(1.2).Should().BeGreaterThan(10);
        });

    [X264Theory]
    [InlineData(300)]
    [InlineData(0)]
    [InlineData(600)]
    public void Windows_and_fades_show_each_title_only_inside_its_window(int fadeMs) =>
        InTempDir($"fade-{fadeMs}", (dir, font) =>
        {
            // Given two titles, 0.3-1.3 s low and 1.4-1.9 s high
            Rendered r = Render(dir,
                [Overlay("p1", "First", "", 0.3, 1.3, LowerThird, "LowerThird"), Overlay("p2", "Second", "sub", 1.4, 1.9, Full, "UpperThird")],
                Config(fadeMs: fadeMs), font);

            // When each band is read across the windows
            double Low(double t) => MeanOffGrey(r.FrameAt(t), LowerBand);
            double High(double t) => MeanOffGrey(r.FrameAt(t), UpperBand);

            // Then each title shows inside its window only
            Low(0.1).Should().BeLessThan(3, "before the first window");
            Low(0.8).Should().BeGreaterThan(5, "inside the first window");
            Low(1.35).Should().BeLessThan(3, "between the windows");
            High(1.7).Should().BeGreaterThan(5, "inside the second window");
            High(0.8).Should().BeLessThan(3, "before the second window");
            Low(1.95).Should().BeLessThan(3);

            // And a fade shows the text partly at its start
            int Lit(double t) => PixelsIn(r.FrameAt(t), LowerBand).Count(p => (p.R + p.G + p.B) / 3 > 180);
            Lit(0.8).Should().BeGreaterThan(20, "the white text is lit mid-window");
            if (fadeMs > 0) Lit(0.4).Should().BeLessThan(Lit(0.8) / 2, "the text fade-in is under way 100 ms in");
            else Lit(0.4).Should().BeGreaterThan(Lit(0.8) * 3 / 4, "no fade, full at once");
        });

    [X264Theory]
    [InlineData("GraphicsPlan")]
    [InlineData("MaxOverlays")]
    [InlineData("OverlayShortMs")]
    [InlineData("OverlayMediumMs")]
    [InlineData("OverlayHoldMs")]
    [InlineData("MaxOverlayTextChars")]
    [InlineData("MaxOverlaySubtextChars")]
    public void A_plan_member_changes_the_rendered_film(string member) =>
        InTempDir(member, (dir, font) =>
        {
            // Given two runs that differ in one plan member
            ((IReadOnlyList<PlanOverlay> planA, RunTimelineStepConfig configA), (IReadOnlyList<PlanOverlay> planB, RunTimelineStepConfig configB), double[] times) = MemberCase(member);
            Directory.CreateDirectory(Path.Combine(dir, "a"));
            Directory.CreateDirectory(Path.Combine(dir, "b"));

            // When both are resolved and rendered
            Rendered a = Render(Path.Combine(dir, "a"), ResolveLikePlanner(planA, configA), configA, font);
            Rendered b = Render(Path.Combine(dir, "b"), ResolveLikePlanner(planB, configB), configB, font);

            // Then the films differ where the member acts
            times.Max(t => WholeFrameMeanDiff(a.FrameAt(t), b.FrameAt(t))).Should().BeGreaterThan(MeanLimit, $"{member} changes the rendered titles");
        });
}
