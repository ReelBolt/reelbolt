#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class MediaOverlayRenderRealFfmpegTests
{
    private const int CanvasWidth = 640;
    private const int CanvasHeight = 360;
    private const double ProgramSeconds = 6.0;
    private const string LowPass = "lowpass=f=1500,volumedetect";
    private const string HighPass = "highpass=f=2000,volumedetect";

    internal sealed record OverlaySpec(Guid Id, string Name, string Mime, string FixturePath);

    internal sealed class Rendered(PlanToRenderRun run, string delivered, string root) : IDisposable
    {
        public PlanToRenderRun Run { get; } = run;

        public string Delivered { get; } = delivered;

        public JsonElement Item(int index) => Run.PlanOutput.GetProperty("mediaOverlays").GetProperty("items")[index];

        public void Dispose()
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static string Fixtures
    {
        get
        {
            foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                for (DirectoryInfo? d = new(start); d is not null; d = d.Parent)
                {
                    string candidate = Path.Combine(d.FullName, "TestData", "picture-overlay");
                    if (File.Exists(Path.Combine(candidate, "card.png")) && File.Exists(Path.Combine(candidate, "inset.mp4"))) return candidate;
                }
            }

            throw new DirectoryNotFoundException("TestData/picture-overlay fixtures were not found.");
        }
    }

    internal static async Task<Rendered> RenderAsync(
        IReadOnlyList<OverlaySpec> overlays, IReadOnlyList<VideoMediaOverlay> configured,
        Func<RunTimelineStepConfig, RunTimelineStepConfig>? also = null, Func<VideoAnalysisArtifact, VideoAnalysisArtifact>? withArtifact = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "media-overlay-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string program = Path.Combine(root, "program.mp4");
        string seconds = ProgramSeconds.ToString(CultureInfo.InvariantCulture);
        Ff("-f", "lavfi", "-i", $"color=c=blue:s={CanvasWidth}x{CanvasHeight}:r=30:d={seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "18", "-c:a", "aac", "-b:a", "96k", "-ar", "48000", "-ac", "2", "-shortest", program);

        Dictionary<string, string> byKey = new(StringComparer.Ordinal);
        Dictionary<string, string> downloaded = new(StringComparer.Ordinal);
        VideoAnalysisArtifact artifact = (withArtifact ?? (a => a))(ReelCompileFixture.SingleSourceArtifact(ProgramSeconds, CanvasWidth, CanvasHeight));
        FamilyRenderFixture fixture = new(artifact)
        {
            Config = c => (also ?? (x => x))(c with { PrePaddingMs = 0, PostPaddingMs = 0, LoudnessTarget = ProgramLoudness.Off, MediaOverlays = configured }),
            DownloadHook = (key, dest) =>
            {
                File.Copy(byKey.GetValueOrDefault(key, program), dest, overwrite: true);
                lock (downloaded) downloaded[Path.GetFileName(dest)] = dest;
                return true;
            },
            ProbeHook = path => Path.GetFileName(path).StartsWith("media-overlay-", StringComparison.Ordinal) ? ProbeOf(Downloaded(downloaded, path)) : ProbeOf(program),
            RealSource = key => byKey.GetValueOrDefault(key, program)
        };
        foreach (OverlaySpec overlay in overlays)
        {
            ProjectWorkspaceFile file = MediaOverlayRenderTests.ProjectFile(overlay.Id, overlay.Name, overlay.Mime);
            byKey[file.StorageKey] = overlay.FixturePath;
            fixture.ProjectFiles.Add(file);
        }

        using FamilyRenderFixture owner = fixture;
        PlanToRenderRun run = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));
        run.Plan.Status.Should().Be(StepStatus.Completed, run.Plan.Output + run.Diagnostics + string.Join("\n", fixture.PlannerLog));
        run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        string kept = Path.Combine(root, "delivered.mp4");
        File.Copy(run.Delivered!, kept);
        return new Rendered(run, kept, root);
    }

    private static string Downloaded(Dictionary<string, string> downloaded, string path)
    {
        lock (downloaded) return File.Exists(path) ? path : downloaded[Path.GetFileName(path)];
    }

    private static MediaProbeResult ProbeOf(string path)
    {
        string text = Run("ffprobe", "-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,width,height", "-of", "json", path).Out;
        using JsonDocument doc = JsonDocument.Parse(text);
        int width = 0, height = 0;
        bool audio = false;
        bool image = false;
        foreach (JsonElement s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            if (s.GetProperty("codec_type").GetString() == "audio") audio = true;
            else if (width == 0)
            {
                (width, height) = (s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32());
                image = s.GetProperty("codec_name").GetString() == "png";
            }
        }

        double duration = image ? 0 : double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
        return image
            ? new MediaProbeResult(0, 0, 0, width, height, "png", null, null)
            : new MediaProbeResult(duration, 30, 1, width, height, "h264", audio ? "aac" : null, audio ? 48000 : null);
    }

    private static OverlaySpec Card(Guid id) => new(id, "card.png", "image/png", Path.Combine(Fixtures, "card.png"));

    private static VideoMediaOverlay Over(Guid id, MediaOverlayForm form, double start, double end) =>
        new(new InsertContentRef(InsertContentRef.ProjectFileKind, ProjectFileId: id), Form: form, StartSec: start, EndSec: end);

    [FfmpegFact]
    public async Task A_card_and_a_half_opacity_inset_composite_onto_the_real_program()
    {
        // Given a muted card at 1-3 s and a mixed 50% inset at 2-6 s
        (Guid cardId, Guid insetId) = (Guid.NewGuid(), Guid.NewGuid());
        OverlaySpec inset = new(insetId, "inset.mp4", "video/mp4", Path.Combine(Fixtures, "inset.mp4"));

        // When the program is planned and rendered
        using Rendered rendered = await RenderAsync([Card(cardId), inset],
        [
            Over(cardId, MediaOverlayForm.Card, 1, 3) with { CardAudio = MediaOverlayCardAudio.Mute },
            Over(insetId, MediaOverlayForm.PictureInPicture, 2, 6) with
            {
                Anchor = MediaOverlayAnchor.BottomRight, Size = MediaOverlaySize.Medium, OpacityPercent = 50,
                Border = MediaOverlayBorder.Light, Audio = MediaOverlayAudio.Mixed, Volume = MediaOverlayVolume.Balanced
            }
        ]);

        // Then the plan reports both overlays
        JsonElement node = rendered.Run.PlanOutput.GetProperty("mediaOverlays");
        node.GetProperty("appliedCount").GetInt32().Should().Be(2);
        JsonElement card = rendered.Item(0);
        card.GetProperty("form").GetString().Should().Be("Card");
        card.GetProperty("cardAudio").GetString().Should().Be("Mute");
        card.GetProperty("endedEarly").GetBoolean().Should().BeFalse();
        JsonElement pip = rendered.Item(1);
        pip.GetProperty("opacityPercent").GetInt32().Should().Be(50);
        pip.GetProperty("audio").GetString().Should().Be("Mixed");
        pip.GetProperty("audioLevel").GetString().Should().Be("Balanced");
        pip.GetProperty("border").GetString().Should().Be("Light");

        // And the card fills the frame only inside its span
        string film = rendered.Delivered;
        AssertColour(Pixel(film, 1.5, CanvasWidth / 2, CanvasHeight / 2), 0, 255, 0, 30, "the card at 1.5 s");
        AssertColour(Pixel(film, 0.5, CanvasWidth / 2, CanvasHeight / 2), 0, 0, 255, 30, "the film before the card");

        // And the inset is half red over the blue film, bordered
        JsonElement box = pip.GetProperty("box");
        int boxY = box.GetProperty("y").GetInt32();
        int sampleX = box.GetProperty("x").GetInt32() + box.GetProperty("w").GetInt32() / 2;
        int sampleY = boxY + box.GetProperty("h").GetInt32() / 2;
        AssertColour(Pixel(film, 4.5, sampleX, sampleY), 0xD0 / 2, 0x20 / 2, (0x20 + 255) / 2, 45, "the inset at 50% over blue");
        (int R, int G, int B) border = Pixel(film, 4.5, sampleX, boxY - 1);
        border.G.Should().BeGreaterThan(60, $"the white border shows above the inset (got {border})");
        border.B.Should().BeGreaterThan(120, $"the border sits over the blue film (got {border})");
        border.R.Should().BeGreaterThan(60, $"the white border lifts the red channel (got {border})");

        // And the muted card silences the program only under it
        MeanVolumeDb(film, 0.3, 0.4, LowPass).Should().BeGreaterThan(-40);
        MeanVolumeDb(film, 1.5, 0.4, LowPass).Should().BeLessThan(-60, "CardAudio=Mute silences the program");
        MeanVolumeDb(film, 3.5, 0.4, LowPass).Should().BeGreaterThan(-40);

        // And the mixed inset's tone is in its span at Balanced
        MeanVolumeDb(film, 0.3, 0.4, HighPass).Should().BeLessThan(-45);
        double inside = MeanVolumeDb(film, 4.0, 0.4, HighPass);
        inside.Should().BeGreaterThan(-38, "the mixed overlay audio is present");
        inside.Should().BeLessThan(-18, "the mixed overlay is gained to Balanced");
    }

    [FfmpegFact]
    public async Task A_play_once_inset_ends_early_and_the_film_shows_after_it()
    {
        // Given a 0.5 s red clip played once over 1-4 s
        Guid insetId = Guid.NewGuid();
        string clipRoot = Path.Combine(Path.GetTempPath(), "play-once-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(clipRoot);
        try
        {
            string clip = Path.Combine(clipRoot, "playonce.mp4");
            Ff("-f", "lavfi", "-i", "color=c=red:s=320x240:r=30:d=0.5", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "28", clip);

            // When the program is planned and rendered
            using Rendered rendered = await RenderAsync([new OverlaySpec(insetId, "inset.mp4", "video/mp4", clip)],
            [
                Over(insetId, MediaOverlayForm.PictureInPicture, 1, 4) with
                {
                    Anchor = MediaOverlayAnchor.BottomRight, Size = MediaOverlaySize.Medium, Loop = MediaOverlayLoop.PlayOnce, Audio = MediaOverlayAudio.Muted
                }
            ]);

            // Then the plan says it ended early
            JsonElement item = rendered.Item(0);
            item.GetProperty("endedEarly").GetBoolean().Should().BeTrue();
            item.GetProperty("contentDurationSec").GetDouble().Should().BeApproximately(0.5, 0.01);

            // And the film shows through after the clip ends
            JsonElement box = item.GetProperty("box");
            int sampleX = box.GetProperty("x").GetInt32() + box.GetProperty("w").GetInt32() / 2;
            int sampleY = box.GetProperty("y").GetInt32() + box.GetProperty("h").GetInt32() / 2;
            AssertColour(Pixel(rendered.Delivered, 1.2, sampleX, sampleY), 255, 0, 0, 35, "the red clip at 1.2 s");
            AssertColour(Pixel(rendered.Delivered, 2.5, sampleX, sampleY), 0, 0, 255, 30, "the film after the clip");
            AssertColour(Pixel(rendered.Delivered, 3.8, sampleX, sampleY), 0, 0, 255, 30, "the film near the window end");
        }
        finally
        {
            try { Directory.Delete(clipRoot, recursive: true); } catch (IOException) { }
        }
    }

    [FfmpegFact]
    public async Task A_card_with_CardAudio_Keep_leaves_the_program_audio_audible()
    {
        // Given a card at 1-3 s that keeps the program audio
        Guid cardId = Guid.NewGuid();

        // When the program is planned and rendered
        using Rendered rendered = await RenderAsync([Card(cardId)],
            [Over(cardId, MediaOverlayForm.Card, 1, 3) with { CardAudio = MediaOverlayCardAudio.Keep }]);

        // Then the program tone plays under the card at its level
        rendered.Item(0).GetProperty("cardAudio").GetString().Should().Be("Keep");
        double before = MeanVolumeDb(rendered.Delivered, 0.3, 0.4, LowPass);
        double inside = MeanVolumeDb(rendered.Delivered, 1.5, 0.4, LowPass);
        before.Should().BeGreaterThan(-40);
        inside.Should().BeGreaterThan(-40, "CardAudio=Keep leaves the program audible");
        Math.Abs(inside - before).Should().BeLessThan(6);
    }

    private static void AssertColour((int R, int G, int B) actual, int r, int g, int b, int tolerance, string because)
    {
        Math.Abs(actual.R - r).Should().BeLessThanOrEqualTo(tolerance, $"red, {because} (got {actual})");
        Math.Abs(actual.G - g).Should().BeLessThanOrEqualTo(tolerance, $"green, {because} (got {actual})");
        Math.Abs(actual.B - b).Should().BeLessThanOrEqualTo(tolerance, $"blue, {because} (got {actual})");
    }

    internal static (int R, int G, int B) Pixel(string file, double atSec, int x, int y)
    {
        string raw = Path.Combine(Path.GetDirectoryName(file)!, $"frame-{Guid.NewGuid():N}.rgb");
        Ff("-i", file, "-ss", atSec.ToString(CultureInfo.InvariantCulture), "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", raw);
        byte[] frame = File.ReadAllBytes(raw);
        frame.Length.Should().Be(CanvasWidth * CanvasHeight * 3);
        int index = (y * CanvasWidth + x) * 3;
        return (frame[index], frame[index + 1], frame[index + 2]);
    }

    internal static double MeanVolumeDb(string file, double atSec, double durationSec, string filter)
    {
        string err = Run("ffmpeg", "-nostdin", "-hide_banner", "-loglevel", "info", "-ss", atSec.ToString(CultureInfo.InvariantCulture),
            "-t", durationSec.ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", filter, "-f", "null", "-").Err;
        Match match = Regex.Match(err, @"mean_volume:\s*(-?[0-9.]+|-inf)\s*dB");
        match.Success.Should().BeTrue(err);
        return match.Groups[1].Value == "-inf" ? double.NegativeInfinity : double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    internal static void Ff(params string[] args) => Run("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", .. args]);

    private static (string Out, string Err) Run(string exe, params string[] args)
    {
        ProcessStartInfo psi = new(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        Task<string> stderr = p.StandardError.ReadToEndAsync();
        string stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, stderr.Result);
        return (stdout, stderr.Result);
    }
}
