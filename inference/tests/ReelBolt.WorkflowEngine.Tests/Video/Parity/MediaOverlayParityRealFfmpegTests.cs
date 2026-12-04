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
/// The compile's pictures and videos over the film against the run timeline's, with real ffmpeg on a small synthetic source. The compile
/// path is <see cref="MediaOverlayFilterBuilder.BuildFilterChain"/> over a 2 s textured base with a plain colour clip as the second input;
/// the timeline path is the compile's kept record (<see cref="MediaOverlayTranslator.Describe"/>) through the fold, rendered by the region
/// builder. Frames are compared inside the inset, outside it and on its border ring, before, during and after the window; a control with a
/// different anchor must differ, so the comparison can tell. Returns early where ffmpeg or libx264 is absent.
/// </summary>
public class MediaOverlayParityRealFfmpegTests
{
    internal const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid ContentFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, SourceFile, null);
    private static readonly AssetRef Content = new(AssetRefKind.ProjectFile, ContentFile, null);

    internal static bool FfmpegWithX264()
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

    internal static byte[] Ffmpeg(IEnumerable<string> args, bool captureStdout = false)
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

    internal static byte[] Frame(string file, double t) =>
        Ffmpeg(["-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", file, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"], captureStdout: true);

    /// <summary>The mean absolute difference (0..255 per channel) of two frames over the rectangle; the whole frame when it is null.</summary>
    internal static double RectDiff(byte[] a, byte[] b, (int X, int Y, int W, int H)? rect = null)
    {
        a.Length.Should().Be(b.Length);
        (int rx, int ry, int rw, int rh) = rect ?? (0, 0, W, H);
        long sum = 0;
        for (int y = ry; y < ry + rh; y++)
            for (int x = rx; x < rx + rw; x++)
                for (int c = 0; c < 3; c++) sum += Math.Abs(a[(((y * W) + x) * 3) + c] - b[(((y * W) + x) * 3) + c]);
        return sum / (3.0 * rw * rh);
    }

    internal static int MaxDiff(byte[] a, byte[] b)
    {
        int m = 0;
        for (int i = 0; i < a.Length; i++) m = Math.Max(m, Math.Abs(a[i] - b[i]));
        return m;
    }

    /// <summary>Everything one comparison needs: what the compile resolved for the one overlay, and the content it plays.</summary>
    internal sealed record Case(
        string Name, MediaOverlayForm Form, MediaOverlayAnchor Anchor, MediaOverlaySize Size, MediaOverlayBorder Border, double SafeMargin, int OpacityPercent,
        int ContentW = 320, int ContentH = 180, string Colour = "0x2060e0", double ContentSec = 2, bool Loop = true, double Start = 0.5, double End = 1.5, bool Moving = false, double ContentFps = 30, bool EveryFrame = false, bool OneFrameJitter = false);

    internal sealed record Rendered(string Compile, IReadOnlyList<(long Start, long End, string File)> Regions, (int X, int Y, int W, int H) Box, int Border, bool IsCard = false);

    internal static AnchorMediaOverlay Resolve(Case c, out ResolvedMediaOverlay resolved)
    {
        (int x, int y, int w, int h) = c.Form == MediaOverlayForm.Card
            ? MediaOverlayFilterBuilder.ComputeCardBox(W, H)
            : MediaOverlayFilterBuilder.ComputeInsetBox(c.Anchor, c.Size, c.SafeMargin, c.ContentW, c.ContentH, W, H);
        resolved = new ResolvedMediaOverlay("mo0", c.Form, 0, x, y, w, h, c.OpacityPercent / 100.0, c.Border, c.Start, c.End, false, "content");
        return MediaOverlayTranslator.Describe(
            resolved, ContentFile, true, c.ContentSec, c.Anchor, c.Size, c.Border, c.SafeMargin, false, MediaOverlayVolume.Balanced, false, !c.Loop, W, H);
    }

    /// <summary>The fold's tracks for the overlays, with the compile's kept record registered as the writer registers it.</summary>
    internal static TimelineFoldResult Fold(IReadOnlyList<AnchorMediaOverlay> overlays, out EditTimeline seed)
    {
        VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", "aac");
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 2)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: SourceFile)]);
        FootageAnchors anchors = new(artifact);
        foreach (AnchorMediaOverlay overlay in overlays) anchors.AddMediaOverlay(overlay);

        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        List<TimelineAction> actions = [.. MediaOverlayTranslator.Translate(Author, overlays).Actions];
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
        TimelineFoldResult r = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
        r.Dropped.Should().BeEmpty();
        EditTimelineValidator.Validate(r.Document, new EditTimelineValidationContext(
                seed.ProjectId, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid> { [ContentFile] = seed.ProjectId, [SourceFile] = seed.ProjectId }, new Dictionary<Guid, Guid>()))
            .IsValid.Should().BeTrue();
        return r;
    }

    internal static async Task<Rendered> RenderBothAsync(string dir, Case c, AnchorMediaOverlay record)
    {
        string source = Path.Combine(dir, "base.mp4"), content = Path.Combine(dir, "content.mp4");
        // A base of flat colour blocks: no noise of its own, so any difference measured is the overlay's.
        Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2,drawbox=x=0:y=0:w=160:h=90:color=0x804020:t=fill,drawbox=x=160:y=90:w=160:h=90:color=0x208040:t=fill", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", source]);
        Ffmpeg(["-f", "lavfi", "-i", (c.Moving ? $"testsrc2=s={c.ContentW}x{c.ContentH}" : $"color=c={c.Colour}:s={c.ContentW}x{c.ContentH}") + $":r={c.ContentFps.ToString(CultureInfo.InvariantCulture)}:d={c.ContentSec.ToString(CultureInfo.InvariantCulture)}", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", content]);

        // Compile path: the compile's own overlay stage over the base.
        Resolve(c, out ResolvedMediaOverlay resolved);
        string chain = "[0:v]null[base];" + string.Join(";", MediaOverlayFilterBuilder.BuildFilterChain("[base]", [resolved], W, H, _ => 1, "[vout]", 30, 1));
        string compile = Path.Combine(dir, "compile.mp4");
        List<string> args = ["-i", source];
        if (c.Loop) args.AddRange(["-stream_loop", "-1"]);
        args.AddRange(["-i", content, "-filter_complex", chain, "-map", "[vout]", "-t", "2", "-c:v", "libx264", "-crf", "12", "-pix_fmt", "yuv420p", "-y", compile]);
        Ffmpeg(args);

        // Timeline path: the fold's clips over the same base, region by region.
        TimelineFoldResult fold = Fold([record], out EditTimeline seed);
        EditTimelineSettings settings = seed.Settings;
        MediaClip baseClip = new(Guid.Parse("10000000-0000-4000-8000-000000000001"), "base", 0, 60, Source);
        List<Track> tracks = [new(Guid.Parse("20000000-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [baseClip]), .. fold.Document.Tracks];
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "doc", settings, tracks, [], null, null, null);
        MediaProbeResult baseProbe = new(2, 30, 1, W, H, "h264", null, null);
        MediaProbeResult contentProbe = new(c.ContentSec, 30, 1, c.ContentW, c.ContentH, "h264", null, null);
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
            Ffmpeg(["-y", .. argv.Args]);
            regions.Add((region.StartFrame, region.EndFrame, output));
        }

        int border = c.Border == MediaOverlayBorder.None || c.Form == MediaOverlayForm.Card ? 0 : MediaOverlayFilterBuilder.BorderPixels(H);
        return await Task.FromResult(new Rendered(compile, regions, (resolved.BoxX, resolved.BoxY, resolved.BoxW, resolved.BoxH), border, c.Form == MediaOverlayForm.Card));
    }

    /// <summary>The two films' frames at program time <paramref name="t"/>.</summary>
    internal static (byte[] Compile, byte[] Timeline) FramesAt(Rendered r, double t)
    {
        long frame = (long)Math.Round(t * 30);
        (long start, _, string file) = r.Regions.First(x => frame >= x.Start && frame < x.End);
        return (Frame(r.Compile, t), Frame(file, Math.Max(0, t - start / 30.0)));
    }

    // Measured on this harness: two renders of the same flat-colour film agree to a mean of 0.014 over the frame; an exact overlay adds at most
    // a few hundredths, so the whole-frame bound sits near 0.1 and the overlay region (padded by its border) near 0.4. A picture scaled UP
    // from a small source is resampled twice on the timeline (layer, then box), so its region is allowed 1.0.
    internal const double WholeMean = 0.1, RegionMean = 0.4, UpscaledRegionMean = 1.0, UpscaledWholeMean = 0.4, MaxPixel = 12;

    /// <summary>Frame times (a hair before the frame's start, so a seek lands on that frame and a one-frame file still answers): well before, inside and after the window, and the frames just before, on and after each edge.</summary>
    internal static double[] SampleTimes(Case c)
    {
        List<double> times = [0.1, (c.Start + c.End) / 2, 1.9];
        if (c.EveryFrame)
            for (long n = (long)Math.Round(c.Start * 30) - 2; n <= (long)Math.Round(c.End * 30) + 2; n++)
                if (n >= 0 && n < 59) times.Add(Math.Max(0, (n / 30.0) - 0.002));
        foreach (double edge in new[] { c.Start, c.End })
        {
            long frame = (long)Math.Round(edge * 30);
            for (long n = frame - 2; n <= frame + 2; n++)
                if (n >= 0 && n < 59) times.Add(Math.Max(0, (n / 30.0) - 0.002));
        }

        return [.. times.Distinct().OrderBy(t => t)];
    }

    internal static (double Whole, double Region, int Max) Measure(Rendered r, double t, bool oneFrameJitter = false)
    {
        (byte[] compile, byte[] timeline) = FramesAt(r, t);
        if (oneFrameJitter)
        {
            // Content whose rate is not the film's does not fill whole film frames per loop: the compile's frame-rate conversion and the
            // timeline's each round to the nearest frame, so inside a cycle a frame can land one film frame away. The timeline's frame must
            // be the compile's frame at that time or the one next to it, never further.
            (double, double, int) best = (double.MaxValue, double.MaxValue, 255);
            foreach (double neighbour in new[] { t, t - (1 / 30.0), t + (1 / 30.0) })
            {
                if (neighbour < 0 || neighbour > 1.95) continue;
                byte[] other = Frame(r.Compile, neighbour);
                double whole = RectDiff(other, timeline);
                if (whole < best.Item1) best = (whole, whole, MaxDiff(other, timeline));
            }

            return best;
        }

        (int x, int y, int w, int h) = r.Box;
        int b = r.Border;
        (int, int, int, int) region = r.IsCard ? (0, 0, W, H) : (Math.Max(0, x - b), Math.Max(0, y - b), Math.Min(W, x + w + b) - Math.Max(0, x - b), Math.Min(H, y + h + b) - Math.Max(0, y - b));
        return (RectDiff(compile, timeline), RectDiff(compile, timeline, region), MaxDiff(compile, timeline));
    }

    internal static bool Upscaled(Case c) => c.ContentW < 200;

    // Detailed moving content differs by about 0.5 between two encodes of the same frame (colour conversion of fine detail), and a frame off by
    // one differs by many times that; so a moving case is bounded at 1.0 and the drift mutations must exceed it.
    internal static double WholeBound(Case c) => c.Moving ? 1.0 : Upscaled(c) ? UpscaledWholeMean : WholeMean;
    internal static double RegionBound(Case c) => c.Moving ? 1.0 : Upscaled(c) ? UpscaledRegionMean : RegionMean;

    internal static async Task CompareAsync(Case c)
    {
        if (!FfmpegWithX264()) return;
        string dir = Directory.CreateTempSubdirectory("media-overlay-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, c, Resolve(c, out _));
            foreach (double t in SampleTimes(c))
            {
                (double whole, double region, int max) = Measure(r, t, c.OneFrameJitter);
                whole.Should().BeLessThan(WholeBound(c), $"{c.Name}: the whole frame at {t}s");
                region.Should().BeLessThan(RegionBound(c), $"{c.Name}: the overlay region at {t}s");
                max.Should().BeLessThanOrEqualTo(c.Moving ? 255 : (int)MaxPixel, $"{c.Name}: the largest pixel difference at {t}s");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>
    /// Renders the compile with <paramref name="c"/> and the timeline from the record <paramref name="mutate"/> changed, and says whether the
    /// comparison above would catch it (some sample time exceeds a bound). A mutation the comparison cannot see would make every pass above vacuous.
    /// </summary>
    internal static async Task<bool> MutationIsCaughtAsync(Case c, Func<AnchorMediaOverlay, AnchorMediaOverlay> mutate)
    {
        if (!FfmpegWithX264()) return true;
        string dir = Directory.CreateTempSubdirectory("media-overlay-mutation-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, c, mutate(Resolve(c, out _)));
            return SampleTimes(c).Select(t => Measure(r, t, c.OneFrameJitter)).Any(m => m.Whole >= WholeBound(c) || m.Region >= RegionBound(c) || (!c.Moving && m.Max > MaxPixel));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>Inset: each anchor of the pad, at the default margin.</summary>
    [Theory]
    [InlineData(MediaOverlayAnchor.TopLeft)]
    [InlineData(MediaOverlayAnchor.Top)]
    [InlineData(MediaOverlayAnchor.TopRight)]
    [InlineData(MediaOverlayAnchor.Left)]
    [InlineData(MediaOverlayAnchor.Center)]
    [InlineData(MediaOverlayAnchor.Right)]
    [InlineData(MediaOverlayAnchor.BottomLeft)]
    [InlineData(MediaOverlayAnchor.Bottom)]
    [InlineData(MediaOverlayAnchor.BottomRight)]
    public Task An_inset_sits_where_the_compile_puts_it(MediaOverlayAnchor anchor) =>
        CompareAsync(new Case("anchor", MediaOverlayForm.PictureInPicture, anchor, MediaOverlaySize.Medium, MediaOverlayBorder.None, 0.04, 100));

    /// <summary>Inset: the three size words, a square picture that the box follows, and a fade.</summary>
    [Theory]
    [InlineData(MediaOverlaySize.Small, 320, 180, 100)]
    [InlineData(MediaOverlaySize.Large, 320, 180, 100)]
    [InlineData(MediaOverlaySize.Large, 100, 100, 100)]
    [InlineData(MediaOverlaySize.Medium, 180, 320, 100)]
    [InlineData(MediaOverlaySize.Medium, 320, 180, 50)]
    public Task An_inset_takes_the_compiles_size_aspect_and_opacity(MediaOverlaySize size, int cw, int ch, int opacity) =>
        CompareAsync(new Case("size", MediaOverlayForm.PictureInPicture, MediaOverlayAnchor.TopLeft, size, MediaOverlayBorder.None, 0.04, opacity, cw, ch));

    /// <summary>Card: full frame, fitted by aspect and padded to black, at full and reduced opacity.</summary>
    [Theory]
    [InlineData(320, 180, 100)]
    [InlineData(100, 100, 100)]
    [InlineData(100, 100, 60)]
    public Task A_card_fills_the_frame_as_the_compile_fills_it(int cw, int ch, int opacity) =>
        CompareAsync(new Case("card", MediaOverlayForm.Card, MediaOverlayAnchor.Center, MediaOverlaySize.Medium, MediaOverlayBorder.None, 0.04, opacity, cw, ch));

    /// <summary>A video shorter than its window loops (end to end), or plays once and lets the film show through.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task A_short_video_loops_or_plays_once_as_the_compile_does(bool loop) =>
        CompareAsync(new Case("loop", MediaOverlayForm.PictureInPicture, MediaOverlayAnchor.BottomRight, MediaOverlaySize.Large, MediaOverlayBorder.None, 0.04, 100,
            ContentSec: 0.4, Loop: loop, Start: 0.2, End: 1.6));

    /// <summary>
    /// Looping: moving content (a frame counter and motion on every frame, so a frame off shows) of 12, 14 and 21 frames at the film's rate and
    /// 14 frames at 25 fps in a 30 fps film, as a full-frame card so no resampling hides a frame, every frame of the window compared.
    /// </summary>
    [Theory]
    [InlineData(12, 30)]
    [InlineData(14, 30)]
    [InlineData(21, 30)]
    public Task A_looping_video_repeats_frame_for_frame_as_the_compile_repeats_it(int frames, int fps) =>
        CompareAsync(LoopCase(frames, fps));

    /// <summary>
    /// 14 frames at 25 fps in a 30 fps film: a cycle is 16.8 film frames, the cycle starts are the compile's (no drift, proven by the mutation
    /// below), and a frame inside a cycle is the compile's frame or the one next to it.
    /// </summary>
    [Fact]
    public Task A_looping_video_at_another_rate_starts_each_cycle_as_the_compile_does() =>
        CompareAsync(LoopCase(14, 25) with { OneFrameJitter = true });

    /// <summary>The first frame of every loop of the other-rate video is exactly the compile's (the starts are exact, not just within one frame).</summary>
    [Fact]
    public async Task The_first_frame_of_each_loop_at_another_rate_is_exactly_the_compiles()
    {
        if (!FfmpegWithX264()) return;
        Case c = LoopCase(14, 25);
        string dir = Directory.CreateTempSubdirectory("media-overlay-loop-").FullName;
        try
        {
            Rendered r = await RenderBothAsync(dir, c, Resolve(c, out _));
            foreach (long tick in new long[] { 6, 23, 40 })
            {
                (double whole, _, _) = Measure(r, Math.Max(0, (tick / 30.0) - 0.002));
                whole.Should().BeLessThan(WholeBound(c), $"loop starting at film frame {tick}");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static Case LoopCase(int frames, int fps) =>
        new($"loop {frames}@{fps}", MediaOverlayForm.Card, MediaOverlayAnchor.Center, MediaOverlaySize.Medium, MediaOverlayBorder.None, 0.04, 100,
            ContentSec: frames / (double)fps, Loop: true, Start: 0.2, End: 1.8, Moving: true, ContentFps: fps, EveryFrame: true);

    /// <summary>Windows that do not start or end on a frame boundary show the compile's own frames.</summary>
    [Theory]
    [InlineData(0.512, 1.487)]
    [InlineData(0.5167, 1.5167)]
    [InlineData(0.49, 1.51)]
    public Task A_window_between_frames_shows_the_same_frames_as_the_compile(double start, double end) =>
        CompareAsync(new Case("edges", MediaOverlayForm.Card, MediaOverlayAnchor.Center, MediaOverlaySize.Medium, MediaOverlayBorder.None, 0.04, 100,
            ContentSec: 2, Start: start, End: end, EveryFrame: true));

    /// <summary>Inset border: the hairline in each colour around insets of different shapes, outside the picture, as the compile draws it.</summary>
    [Theory]
    [InlineData(MediaOverlayBorder.Light, MediaOverlayAnchor.BottomRight, 320, 180)]
    [InlineData(MediaOverlayBorder.Dark, MediaOverlayAnchor.TopLeft, 320, 180)]
    [InlineData(MediaOverlayBorder.Light, MediaOverlayAnchor.Center, 180, 320)]
    [InlineData(MediaOverlayBorder.Dark, MediaOverlayAnchor.Right, 100, 100)]
    public Task An_inset_border_is_drawn_outside_the_picture_as_the_compile_draws_it(MediaOverlayBorder border, MediaOverlayAnchor anchor, int cw, int ch) =>
        CompareAsync(new Case("border", MediaOverlayForm.PictureInPicture, anchor, MediaOverlaySize.Medium, border, 0.04, 100, cw, ch));

    /// <summary>Safe margin: the inset keeps the compile's margin clear of the frame edge, at the extremes and between.</summary>
    [Theory]
    [InlineData(0.0, MediaOverlayAnchor.TopLeft)]
    [InlineData(0.0, MediaOverlayAnchor.BottomRight)]
    [InlineData(0.1, MediaOverlayAnchor.BottomRight)]
    [InlineData(0.15, MediaOverlayAnchor.TopRight)]
    [InlineData(0.15, MediaOverlayAnchor.Center)]
    public Task An_inset_keeps_the_compiles_safe_margin(double margin, MediaOverlayAnchor anchor) =>
        CompareAsync(new Case("margin", MediaOverlayForm.PictureInPicture, anchor, MediaOverlaySize.Medium, MediaOverlayBorder.Light, margin, 100));

    private static readonly Case Reference = new("mutation", MediaOverlayForm.PictureInPicture, MediaOverlayAnchor.TopLeft, MediaOverlaySize.Medium, MediaOverlayBorder.Light, 0.04, 100);

    /// <summary>
    /// The comparison must be able to fail: the timeline built from a record that differs in one setting from what the compile drew
    /// (opacity, size word, anchor, margin, border colour or presence, window start or end) is seen as different.
    /// </summary>
    [Fact]
    public async Task A_timeline_that_differs_in_one_setting_is_seen_as_different()
    {
        (string Name, Func<AnchorMediaOverlay, AnchorMediaOverlay> Mutate)[] mutations =
        [
            ("opacity", o => o with { Opacity = 0.7 }),
            ("size word", o => o with { Size = MediaOverlayFilterBuilder.SmallWidthFraction }),
            ("anchor", o => o with { Anchor = "bottomRight" }),
            ("margin", o => o with { SafeMargin = 0.1 }),
            ("border colour", o => o with { Border = "dark" }),
            ("no border", o => o with { Border = "none" }),
            ("window start, a frame later", o => o with { StartSec = o.StartSec + (1 / 30.0) }),
            ("window start, a frame earlier", o => o with { StartSec = o.StartSec - (1 / 30.0) }),
            ("window end, a frame earlier", o => o with { EndSec = o.EndSec - (1 / 30.0) }),
            ("window end, a frame later", o => o with { EndSec = o.EndSec + (1 / 30.0) }),
            ("window start, 0.1 s later", o => o with { StartSec = o.StartSec + 0.1 }),
            ("window start, 0.1 s earlier", o => o with { StartSec = o.StartSec - 0.1 }),
            ("window end, 0.1 s earlier", o => o with { EndSec = o.EndSec - 0.1 }),
            ("window end, 0.1 s later", o => o with { EndSec = o.EndSec + 0.1 }),
            ("form", o => o with { Form = "card" }),
        ];
        foreach ((string name, Func<AnchorMediaOverlay, AnchorMediaOverlay> mutate) in mutations)
            (await MutationIsCaughtAsync(Reference, mutate)).Should().BeTrue($"a timeline with another {name} must not compare equal");
    }

    /// <summary>A loop that drifts (the cycle taken a little longer or shorter than the content) is seen, for content at the film's rate and not.</summary>
    [Theory]
    [InlineData(14, 30, 1.03)]
    [InlineData(14, 30, 0.97)]
    [InlineData(21, 30, 0.95)]
    public async Task A_loop_that_drifts_is_seen_as_different(int frames, int fps, double stretch)
    {
        Case c = LoopCase(frames, fps);
        (await MutationIsCaughtAsync(c, o => o with { ContentDurationSec = o.ContentDurationSec * stretch })).Should().BeTrue("a cycle of another length repeats other frames");
    }

    [Theory]
    [InlineData(1.05)]
    [InlineData(0.95)]
    public async Task A_loop_at_another_rate_that_drifts_is_seen_as_different(double stretch)
    {
        Case c = LoopCase(14, 25) with { OneFrameJitter = true };
        (await MutationIsCaughtAsync(c, o => o with { ContentDurationSec = o.ContentDurationSec * stretch })).Should().BeTrue();
    }
}
