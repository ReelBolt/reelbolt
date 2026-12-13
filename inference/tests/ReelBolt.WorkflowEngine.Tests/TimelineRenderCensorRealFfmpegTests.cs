#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Privacy, end to end: a short two-clip film (red, then blue) with a censor window across the seam is folded, rendered through
/// the REAL renderer and ffmpeg, and the delivered frames are read back. Inside the window no original picture may show (black);
/// outside it the picture is the source's own. 4 s at 320x180. Skipped, visibly, where no ffmpeg is on PATH.
/// </summary>
public sealed class TimelineRenderCensorRealFfmpegTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tl-censor-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<AssetRef, LocalAsset> _assets = [];

    public TimelineRenderCensorRealFfmpegTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class WindowAnchors(Dictionary<string, AnchorSpan> spans) : ITimelineAnchors
    {
        public EditTimelineSettings? Settings => null;

        public AnchorSpan? Resolve(string id) => spans.GetValueOrDefault(id);

        public AnchorAsset? SourceAsset(int sourceIndex) => null;

        public AnchorAsset? Asset(string id) => null;

        public IReadOnlyList<AnchorAsset> KnownAssets => [];
    }

    private EditTimeline TwoClipFilm(out AssetRef red, out AssetRef blue)
    {
        red = Source("red", "color=c=red:s=320x180:r=30", 3);
        blue = Source("blue", "color=c=blue:s=320x180:r=30", 3);
        Track cut = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
        [
            new MediaClip(Guid.NewGuid(), "red", 0, 60, red),
            new MediaClip(Guid.NewGuid(), "blue", 60, 120, blue)
        ]);
        return new EditTimeline(Guid.NewGuid(), ProjectId, "run", Settings, [cut], [], null, null);
    }

    // The compile censored 1.0 s to 3.0 s of its program, across the seam, and stored the placements of its two spans.
    private static readonly CensorPlacement[] Placements = [new(0, 0, 2, 0, 2, 1), new(1, 0, 2, 2, 4, 1)];

    /// <summary>The clearance the guard gives a head: the stored windows (widened outward) when the head plays the compile's own placements, else a refusal.</summary>
    private static CensorDecision Decide(EditTimeline head, EditTimeline? committed = null, CensorPlacement[]? stored = null, double windowStart = 1.0, double windowEnd = 3.0)
    {
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With("""{"version":1,"censorLabels":["face"]}""") };
        AssetRef[] files = [.. (committed ?? head).Tracks.SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn).Select(c => c.AssetRef)];
        CensorPlacement[] Placements = [.. (stored ?? TimelineRenderCensorRealFfmpegTests.Placements).Select((p, i) => p with { Asset = files[i] })];
        CensorWindow window = RunTimelineCensorGuard.Widen(0, windowStart, windowEnd, 30, 1);
        string output = new JsonObject
        {
            ["censorRegions"] = 1,
            ["censorWindows"] = RunTimelineCensorGuard.WindowsNode([window]),
            ["censorPlacements"] = RunTimelineCensorGuard.PlacementsNode(Placements),
            ["censorPlacementsSha256"] = RunTimelineCensorGuard.PlacementsSha(Placements),
            ["censorFps"] = 30.0,
            ["censorTimelineComplete"] = true
        }.ToJsonString();
        // The compile's own batch committed at revision 5, when the run timeline was `committed` (default: the head itself); the head is revision 7.
        TimelineBatch own = new(Guid.NewGuid(), head.Id, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 4, 5, 1, 0,
            [new TimelineAction(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s1"], new Dictionary<string, string>(), "", "", nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), compile.Id)]);
        return RunTimelineCensorGuard.Decide([compile], _ => output, head, 7, [own], new Dictionary<long, EditTimeline> { [5] = committed ?? head });
    }

    private void AssertBlankInsideTheWindowAndTheSourceOutside(string output)
    {
        Near(Pixel(output, 0.5), (255, 0, 0)).Should().BeTrue("before the window the film is the red source");
        Near(Pixel(output, 3.5), (0, 0, 255)).Should().BeTrue("after the window the film is the blue source");
        // 3.0 + 0.5/30 s is the middle of frame 90, the last frame the compile's inclusive window touches.
        foreach (double t in new[] { 1.02, 1.5, 1.98, 2.02, 2.5, 3.0 + 0.5 / 30 })
        {
            (int r, int g, int b) = Pixel(output, t);
            r.Should().BeLessThan(60, $"frame at {t} s is inside the window: no original picture");
            g.Should().BeLessThan(60);
            b.Should().BeLessThan(60);
        }
    }

    [FfmpegFact]
    public async Task The_last_frame_of_a_window_is_blank_in_the_rendered_film_and_the_rest_is_the_source()
    {
        EditTimeline film = TwoClipFilm(out _, out _);
        CensorDecision decision = Decide(film);
        decision.Refused.Should().BeFalse();

        string output = await Render(film, decision.Clearance!);

        AssertBlankInsideTheWindowAndTheSourceOutside(output);
    }

    [FfmpegFact]
    public async Task A_program_transition_does_not_draw_handle_frames_of_a_censored_film_and_the_cut_stays_hard()
    {
        // Both clips have a handle (red plays 0..2 s of 4, blue plays 2..4 s of 4), so a default seam of 90 frames (45 either side of the cut)
        // would blend the footage in from 0.5 s to 3.5 s. A censored film keeps its hard cut: the window stays blank and the rest is the source.
        AssetRef red = Source("red4", "color=c=red:s=320x180:r=30", 4);
        AssetRef blue = Source("blue4", "color=c=blue:s=320x180:r=30", 4);
        Track cut = new(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
        [
            new MediaClip(Guid.NewGuid(), "red", 0, 60, red),
            new MediaClip(Guid.NewGuid(), "blue", 60, 120, blue, SourceIn: 60)
        ]);
        EditTimeline film = new(Guid.NewGuid(), ProjectId, "run", Settings, [cut], [], null, null);
        film = film with { Tracks = [cut], Settings = new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent(Transition: "fade", TransitionFrames: 100)) };
        SeamPolicy.Apply(film).Tracks.Single().Items.OfType<Transition>().Should().ContainSingle("without a clearance the program transition would add a seam at the cut");
        CensorDecision decision = Decide(film, stored: [new(0, 0, 2, 0, 2, 1), new(1, 2, 4, 2, 4, 1)], windowStart: 1.5, windowEnd: 2.5);
        decision.Refused.Should().BeFalse();

        string output = await Render(film, decision.Clearance!);

        // 1.2 s and 2.8 s are outside the window and a third of the way into the seam: a blend would read well under 200 red / blue.
        Near(Pixel(output, 1.2), (250, 0, 10), 15).Should().BeTrue($"outside the window the cut is hard: no blend from the other clip (got {Pixel(output, 1.2)})");
        Near(Pixel(output, 2.8), (0, 0, 255), 15).Should().BeTrue($"outside the window the cut is hard: no blend from the other clip (got {Pixel(output, 2.8)})");
        foreach (double t in new[] { 1.52, 1.8, 1.98, 2.02, 2.3, 2.5 - 0.5 / 30 })
        {
            (int r, int g, int b) = Pixel(output, t);
            (r < 60 && g < 60 && b < 60).Should().BeTrue($"frame at {t} s is inside the window: no original picture");
        }
    }

    [FfmpegFact]
    public async Task After_a_replay_that_dropped_every_withhold_action_the_window_is_still_blank()
    {
        EditTimeline film = TwoClipFilm(out _, out _);
        // A replay resolves its anchors without the censor windows: the fold drops the WithholdPicture. The document is the uncensored cut,
        // which is exactly the compile's picture, so the guard clears it and the render blanks the window all the same.
        string id = CensorTranslator.WindowId("r1", 0);
        TimelineAction withhold = TranslatorSupport.Make(new TranslatorAuthor(Guid.NewGuid()), TimelineActionKind.WithholdPicture, [id]);
        TimelineBatch batch = new(Guid.NewGuid(), film.Id, Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, [withhold]);
        TimelineFoldResult replayed = new TimelineFold(new TimelinePrimitives(), new WindowAnchors([])).Fold(film, [batch]);
        replayed.Dropped.Should().ContainSingle();
        replayed.Document.Tracks.Single().Items.Should().HaveCount(2, "nothing was withheld in the document");
        CensorDecision decision = Decide(replayed.Document);
        decision.Refused.Should().BeFalse();

        string output = await Render(replayed.Document, decision.Clearance!);

        AssertBlankInsideTheWindowAndTheSourceOutside(output);
    }

    [FfmpegFact]
    public void A_later_edit_that_puts_footage_back_over_the_window_is_refused_and_no_frame_is_made()
    {
        EditTimeline film = TwoClipFilm(out AssetRef red, out _);
        Track over = new(Guid.NewGuid(), TrackKind.Video, "V2", null, 1, false, true, false, false, null,
            [new MediaClip(Guid.NewGuid(), "back again", 30, 90, red)]);
        EditTimeline edited = film with { Tracks = [.. film.Tracks, over] };

        CensorDecision decision = Decide(edited, film);

        decision.Refused.Should().BeTrue("the head is no longer the picture the compile censored");
        decision.Clearance.Should().BeNull("no clearance, so there is nothing to hand the renderer: no frame is produced");
        decision.Code.Should().Be("CENSOR_NOT_CARRIED");
    }

    [FfmpegFact]
    public async Task A_ranged_preview_blanks_the_part_of_the_window_inside_its_range()
    {
        EditTimeline film = TwoClipFilm(out _, out _);
        CensorDecision decision = Decide(film);

        // Frames 60..105 (2.0 s to 3.5 s of the film): the first second is inside the window, the rest is the blue source.
        string output = await Render(film, decision.Clearance!, new TimelineRenderRange(60, 105));

        (int r, int g, int b) = Pixel(output, 0.2);
        (r < 60 && g < 60 && b < 60).Should().BeTrue("the preview's first second is film time 2.0 s to 3.0 s, inside the window");
        (int r2, int g2, int b2) = Pixel(output, 1.3);
        Near((r2, g2, b2), (0, 0, 255)).Should().BeTrue("after the window the preview shows the blue source");
    }

    [FfmpegFact]
    public async Task A_render_with_no_window_is_untouched()
    {
        EditTimeline film = TwoClipFilm(out _, out _);

        string output = await Render(film, ReelBolt.WorkflowEngine.Tests.StoredClearance.For(film));

        Near(Pixel(output, 1.5), (255, 0, 0)).Should().BeTrue();
        Near(Pixel(output, 2.5), (0, 0, 255)).Should().BeTrue();
    }

    private async Task<string> Render(EditTimeline doc, CensorClearance clearance, TimelineRenderRange? range = null)
    {
        FfmpegVideoToolRunner runner = new(
            new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 },
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = clearance };
        TimelineRenderStepConfig config = new(doc.Id, Preset: TimelineRenderPreset.Master, Range: range);
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(doc, config, _assets, output, env, CancellationToken.None);
        File.Exists(output).Should().BeTrue();
        return output;
    }

    private AssetRef Source(string name, string video, double seconds)
    {
        string path = Path.Combine(_work, $"{name}.mp4");
        Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", video, "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt", "yuv420p", "-c:v", "libx264", "-g", "15", path]);
        AssetRef reference = new(AssetRefKind.ProjectFile, Guid.NewGuid(), null);
        _assets[reference] = new LocalAsset(path, $"{name}|{Guid.NewGuid():N}", new MediaProbeResult(seconds, 30, 1, 320, 180, "h264", null, null));
        return reference;
    }

    /// <summary>The centre pixel of the frame shown at <paramref name="atSec"/>.</summary>
    private static (int R, int G, int B) Pixel(string video, double atSec)
    {
        byte[] frame = Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-i", video, "-vf", $"select=eq(n\\,{(long)Math.Floor(atSec * 30 + 1e-6)})", "-fps_mode", "passthrough",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
        frame.Length.Should().Be(320 * 180 * 3);
        int i = (90 * 320 + 160) * 3;
        return (frame[i], frame[i + 1], frame[i + 2]);
    }

    private static bool Near((int R, int G, int B) actual, (int R, int G, int B) expected, int tolerance = 40) =>
        Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance && Math.Abs(actual.B - expected.B) <= tolerance;

    private static byte[] Run(string tool, IEnumerable<string> args)
    {
        ProcessStartInfo info = new(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using Process process = Process.Start(info)!;
        using MemoryStream stdout = new();
        Task copy = process.StandardOutput.BaseStream.CopyToAsync(stdout);
        string stderr = process.StandardError.ReadToEnd();
        copy.Wait(60_000);
        process.WaitForExit(60_000);
        process.ExitCode.Should().Be(0, $"{tool} failed: {stderr}");
        return stdout.ToArray();
    }
}
