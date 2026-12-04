#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// The compile's default burned caption against the run timeline's, with real ffmpeg on a small synthetic source. The compile path is
/// <see cref="CaptionFilterBuilder.BuildFilterChain"/> at the default Subtitle style; the timeline path is the compile's kept look through the
/// fold onto a caption clip, rendered by the region builder. Two compiles of the same input are the baseline. Frames are compared inside the
/// caption band; each carried value changed on the timeline path only must fail. Returns early where ffmpeg, libx264 or a font is absent.
/// </summary>
public class CaptionParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static readonly VideoCompileStepConfig Captions = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0) { EnableCaptions = true };
    private static readonly ResolvedCaptionCue Cue = new("l1", 0, "Hello caption", 0.5, 1.5);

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
        Ffmpeg(["-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);

    private static Caption FoldCaption(AnchorCaptionLook? look)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddSpan(Cue.LineId, new AnchorSpan(AnchorDomain.Program, Cue.OutputStartSec, Cue.OutputEndSec));
        if (look is not null) anchors.SetCaptionLook(look);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. CaptionsTranslator.Translate(Author, [Cue]).Actions]);
        Track video = new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 60, Film)]);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings) with { Tracks = [video] }, [batch]);
        r.Dropped.Should().BeEmpty();
        return r.Document.Tracks.SelectMany(t => t.Items).OfType<Caption>().Single();
    }

    private sealed record Rendered(string Compile, string CompileAgain, IReadOnlyList<(long Start, long End, string File)> Regions);

    private static async Task<Rendered> RenderBothAsync(string dir, AnchorCaptionLook? look, string font, string? captionFontsDir = null,
        string fontColor = "white", string boxColor = "black@0.6", string highlightColor = "yellow", string? renderFont = null)
    {
        string source = Path.Combine(dir, "grey.mp4");
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);

        int fontSize = CaptionLayout.Resolve(W, H, Captions.CaptionStyle, Captions.CaptionFontSizePct, Captions.CaptionPosition).FontSizePx;
        string mainPath = Path.Combine(dir, CaptionFilterBuilder.SlotFileName(CaptionFilterBuilder.MainTextSlot(Cue.CueIndex)));
        File.WriteAllText(mainPath, Cue.Text);
        string chain = CaptionFilterBuilder.BuildFilterChain(
            "[0:v]", [Cue], W, H, Captions.CaptionStyle, Captions.CaptionFontSizePct, fontColor, boxColor, highlightColor, font,
            _ => mainPath, fontSizePx: fontSize);

        string CompileOnce(string name)
        {
            string outp = Path.Combine(dir, name);
            Ffmpeg(["-i", source, "-filter_complex", chain, "-map", "[vout]", "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", outp]);
            return outp;
        }

        string compile = CompileOnce("compile.mp4"), again = CompileOnce("compile-again.mp4");

        EditTimelineSettings settings = new(W, H, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        Caption caption = FoldCaption(look);
        Track video = new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 60, Film)]);
        Track captions = new(Guid.Parse("20000000-0000-4000-8000-000000000002"), TrackKind.Video, "Captions", null, 64, false, true, false, false, null, [caption]);
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, [video, captions], [], null, null, null);
        MediaProbeResult probe = new(2, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(source, "grey|1", probe) };
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), settings);
        List<(long, long, string)> regions = [];
        int r = 0;
        foreach (RenderRegion region in SegmentPlanner.Plan(doc, null).Regions)
        {
            string output = Path.Combine(dir, $"region-{r}.mp4");
            int index = r++;
            RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, target, assets, output, renderFont ?? font, k => Path.Combine(dir, $"t{index}-{k}.txt"), 2,
                captionFontsDir: captionFontsDir);
            foreach (RegionFilterGraphBuilder.TextFile file in argv.TextFiles.Concat(argv.GraphFile is null ? [] : [argv.GraphFile])) File.WriteAllText(file.Path, file.Contents);
            Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        await Task.CompletedTask;
        return new Rendered(compile, again, regions);
    }

    private readonly record struct Crop(double Top, double Bottom);

    private static readonly Crop CaptionBand = new(0.6, 1.0);
    private static readonly Crop WholeFrame = new(0.0, 1.0);

    private readonly record struct Diff(double Mean, int Max)
    {
        public bool IsWithin(double meanLimit = MeanLimit) => Mean <= meanLimit && Max <= MaxLimit;
    }

    private const double MeanLimit = 0.5;
    private const int MaxLimit = 60;

    private static Diff DiffAt(Rendered r, double t, string file, double fileT, Crop crop)
    {
        byte[] a = Frame(r.Compile, t), b = Frame(file, fileT);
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

    private static Diff TimelineAt(Rendered r, double t, Crop crop)
    {
        long frame = (long)Math.Floor(t * 30);
        (long start, _, string file) = r.Regions.First(x => frame >= x.Start && frame < x.End);
        return DiffAt(r, t, file, t - start / 30.0, crop);
    }

    private static Diff Worst(Rendered r, double[] times, params Crop[] crops) =>
        times.SelectMany(t => crops.Select(c => TimelineAt(r, t, c))).Aggregate(new Diff(0, 0), (w, d) => new Diff(Math.Max(w.Mean, d.Mean), Math.Max(w.Max, d.Max)));

    private static readonly double[] Times = [0.7, 1.0, 1.3];

    private static async Task<Rendered> RenderAsync(string dir, AnchorCaptionLook? look)
    {
        if (!FfmpegWithX264() || Font() is not { } font) return new Rendered("", "", []);
        return await RenderBothAsync(dir, look, font);
    }

    [Fact]
    public async Task The_default_caption_draws_as_the_compile_draws_it()
    {
        if (!FfmpegWithX264() || Font() is null) return;
        string dir = Directory.CreateTempSubdirectory("caption-parity-").FullName;
        try
        {
            AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions, W, H)!;
            Rendered r = await RenderAsync(dir, look);
            Diff d = Worst(r, Times, CaptionBand);
            d.IsWithin().Should().BeTrue($"the compile's and the timeline's caption frames match (mean {d.Mean:0.000}, max {d.Max})");
            Diff baseline = new[] { 0.7, 1.0, 1.3 }.Select(t => DiffAt(r, t, r.CompileAgain, t, CaptionBand))
                .Aggregate(new Diff(0, 0), (w, x) => new Diff(Math.Max(w.Mean, x.Mean), Math.Max(w.Max, x.Max)));
            baseline.Mean.Should().BeLessThan(0.05, "two compiles of the same input are the baseline");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_caption_without_the_kept_look_does_not_match()
    {
        if (!FfmpegWithX264() || Font() is null) return;
        string dir = Directory.CreateTempSubdirectory("caption-parity-control-").FullName;
        try
        {
            Rendered r = await RenderAsync(dir, look: null);
            Worst(r, Times, CaptionBand).IsWithin().Should().BeFalse("the legacy caption is drawn another way");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static AnchorCaptionLook With(AnchorCaptionLook look, int? fontSize = null, string? fontColor = null, string? boxColor = null, int? boxY = null, int? boxW = null) =>
        look with
        {
            FontSizePx = fontSize ?? look.FontSizePx,
            FontColor = fontColor ?? look.FontColor,
            BoxColor = boxColor ?? look.BoxColor,
            BoxY = boxY ?? look.BoxY,
            BoxW = boxW ?? look.BoxW,
        };

    private static string BundledFont(string fileName) =>
        Path.Combine(ReelBolt.WorkflowEngine.Tests.AssSubtitleBuilderTests.RepoFontsDir(), fileName);

    [Fact]
    public async Task A_kept_caption_font_draws_the_compile_glyphs_and_brand_text_colour_matches()
    {
        if (!FfmpegWithX264() || Font() is null || !File.Exists(BundledFont("Anton-Regular.ttf"))) return;
        string fontsDir = ReelBolt.WorkflowEngine.Tests.AssSubtitleBuilderTests.RepoFontsDir();
        string dir = Directory.CreateTempSubdirectory("caption-parity-font-").FullName;
        try
        {
            VideoCompileStepConfig config = Captions with { CaptionFont = CaptionFont.Anton, CaptionFontColor = "#FFE066" };
            AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(config, W, H)!;
            look.Font.Should().Be("Anton");
            Rendered r = await RenderBothAsync(dir, look, BundledFont("Anton-Regular.ttf"), fontsDir, fontColor: "#FFE066", renderFont: Font());
            Diff d = Worst(r, Times, CaptionBand);
            d.IsWithin().Should().BeTrue($"the compile's and the timeline's captions use the same font file and colour (mean {d.Mean:0.000}, max {d.Max})");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_caption_of_another_font_does_not_match_the_kept_font()
    {
        if (!FfmpegWithX264() || Font() is null || !File.Exists(BundledFont("Anton-Regular.ttf")) || !File.Exists(BundledFont("Poppins-Bold.ttf"))) return;
        string fontsDir = ReelBolt.WorkflowEngine.Tests.AssSubtitleBuilderTests.RepoFontsDir();
        string dir = Directory.CreateTempSubdirectory("caption-parity-font-mutation-").FullName;
        try
        {
            AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions with { CaptionFont = CaptionFont.Anton }, W, H)!;
            Rendered r = await RenderBothAsync(dir, look with { Font = "Poppins" }, BundledFont("Anton-Regular.ttf"), fontsDir, renderFont: Font());
            Worst(r, Times, CaptionBand).IsWithin().Should().BeFalse("another font must be seen by the comparison");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("font size 12 to 15")]
    [InlineData("font colour white to yellow")]
    [InlineData("box colour black@0.6 to none")]
    [InlineData("band 4 px higher")]
    [InlineData("band 20 px narrower")]
    public async Task One_changed_carried_value_fails_the_comparison(string change)
    {
        if (!FfmpegWithX264() || Font() is null) return;
        string dir = Directory.CreateTempSubdirectory("caption-parity-mutation-").FullName;
        try
        {
            AnchorCaptionLook look = VideoCompileStepExecutor.BuildCaptionLook(Captions, W, H)!;
            AnchorCaptionLook mutated = change switch
            {
                "font size 12 to 15" => With(look, fontSize: look.FontSizePx + 3),
                "font colour white to yellow" => With(look, fontColor: "yellow"),
                "box colour black@0.6 to none" => With(look, boxColor: "none"),
                "band 4 px higher" => With(look, boxY: look.BoxY - 4),
                "band 20 px narrower" => With(look, boxW: look.BoxW - 20),
                _ => throw new ArgumentOutOfRangeException(nameof(change), change, null)
            };
            Rendered r = await RenderAsync(dir, mutated);
            Worst(r, Times, CaptionBand).IsWithin().Should().BeFalse($"'{change}' must be seen by the comparison");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
