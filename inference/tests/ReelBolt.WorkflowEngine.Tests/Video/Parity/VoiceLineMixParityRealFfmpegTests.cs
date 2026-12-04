#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
/// The spoken lines in the mix against the compile, with real ffmpeg on tones: a film sound (440 Hz) ducked under a narration line (880 Hz) and
/// silenced under a pick-up line. The compile path is its own gate and line branch and mix stage (<see cref="VoiceoverMixFilterBuilder"/>); the
/// timeline path is the compile's kept lines and gate through the fold and the timeline's own mix. The mean level is compared per window: film
/// sound alone, ducked under a line, voice alone under a mute, and on the first frames of a line.
/// </summary>
public class VoiceLineMixParityRealFfmpegTests
{
    private const int W = 320, H = 180, Seconds = 5;
    private const double Fps = 30;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid VoiceFile = Guid.Parse("dddddddd-0000-4000-8000-000000000001");
    private static readonly Guid PickupFile = Guid.Parse("dddddddd-0000-4000-8000-000000000002");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static Guid TrackId(string name) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:" + name)));

    // film sound alone, ducked under the narration, voice alone under the pick-up, the first frames of the narration and of the pick-up
    private static readonly (double, double)[] Probes = [(0.2, 0.8), (1.4, 1.6), (3.28, 3.32), (4.2, 4.8), (1.0, 1.06), (3.0, 3.06), (0.94, 1.0)];

    private static (double[] Compile, double[] Timeline) Levels(double timelineShiftSec = 0, bool placeLines = true)
    {
        string dir = Directory.CreateTempSubdirectory("voice-parity-").FullName;
        try
        {
            string film = Path.Combine(dir, "film.mp4"), voice = Path.Combine(dir, "voice.wav"), pickup = Path.Combine(dir, "pickup.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d={Seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={Seconds}",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", film]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=1,volume=12dB", "-c:a", "pcm_s16le", "-y", voice]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=0.6,volume=12dB", "-c:a", "pcm_s16le", "-y", pickup]);

            AnchorDialogueGate gate = new("DuckDialogue", -12, 300, [new(1.0, 2.0)], [new(3.0, 3.6)]);
            ResolvedVoiceoverLine[] lines =
            [
                new("L1", VoiceFile, "k", voice, 1.0, 1.0),
                new("pickup:p1", PickupFile, "k", pickup, 3.0, 0.6)
            ];
            DialogueGate compileGate = new([.. gate.DuckWindows.Select(w => (w.StartSec, w.EndSec))], [.. gate.MuteWindows.Select(w => (w.StartSec, w.EndSec))], Math.Pow(10, -12 / 20.0), 0.3, "DuckDialogue");
            string compile = Path.Combine(dir, "compile.wav");
            string graph = $"[0:a]aformat=sample_rates=48000:channel_layouts=stereo,{compileGate.BuildVolumeFilter()}[abase];"
                + $"{VoiceoverMixFilterBuilder.BuildVoiceoverLineBranch(1, 0, lines[0])};{VoiceoverMixFilterBuilder.BuildVoiceoverLineBranch(2, 1, lines[1])};"
                + VoiceoverMixFilterBuilder.BuildVoiceoverMixStage("[abase]", 2);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", film, "-i", voice, "-i", pickup, "-filter_complex", graph, "-map", "[aout]", "-ar", "48000", "-ac", "2", "-c:a", "pcm_s16le", "-y", compile]);

            VideoAnalysisMedia media = new(Seconds, 30, 1, W, H, "h264", "aac");
            VideoAnalysisArtifact artifact = new(Seconds, media, [new("s1", 0, Seconds)], [], [], [], [],
                new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
                Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
            FootageAnchors anchors = new(artifact);
            anchors.SetVoiceMix(new AnchorVoiceMix([.. lines.Select(l => new AnchorVoiceLine(l.LineId, l.ProjectFileId, l.OutputStartSec + timelineShiftSec, l.PlayDurationSec))], gate));
            ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
            VideoCompileStepConfig config = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{\"enableVoiceover\":true,\"enablePickups\":true,\"voiceoverMode\":\"DuckDialogue\"}", VideoCompileParityInventory.ConfigJson)!;
            List<TimelineAction> actions = [.. (placeLines ? AudioTranslator.Translate(Author, null, null, lines).Actions : []), .. AudioParityTranslator.Translate(Author, config, null).Actions];
            TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
            EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
            long frames = (long)(Seconds * Fps);
            Track Make(string name, TrackKind kind, Guid clip) => new(TrackId(name), kind, name, null, 64, false, true, false, false, null, [new MediaClip(clip, "film", 0, frames, Film)]);
            TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(
                seed with { Tracks = [Make("V1", TrackKind.Video, Guid.Parse("10000000-0000-4000-8000-000000000001")), Make("A1", TrackKind.Audio, Guid.Parse("10000000-0000-4000-8000-000000000002"))] }, [batch]);
            fold.Dropped.Should().BeEmpty();
            AssetRef v = new(AssetRefKind.ProjectFile, VoiceFile), p = new(AssetRefKind.ProjectFile, PickupFile);
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Film] = new LocalAsset(film, "film|1", new MediaProbeResult(Seconds, 30, 1, W, H, "h264", "aac", null)),
                [v] = new LocalAsset(voice, "voice|1", new MediaProbeResult(1, 0, 1, 0, 0, null, "pcm_s16le", null)),
                [p] = new LocalAsset(pickup, "pickup|1", new MediaProbeResult(0.6, 0, 1, 0, 0, null, "pcm_s16le", null)),
            };
            ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
            string timeline = Path.Combine(dir, "timeline.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(fold.Document, null), render, assets, timeline, Seconds, fold.Document.Tracks, fold.Document.Buses));
            return ([.. Probes.Select(q => Mean(compile, q))], [.. Probes.Select(q => Mean(timeline, q))]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static double Mean(string file, (double From, double To) p)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", p.From.ToString(CultureInfo.InvariantCulture), "-t", (p.To - p.From).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi)!;
        string err = proc.StandardError.ReadToEnd();
        proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    public void The_lines_sit_in_the_mix_as_in_the_compile_film_sound_ducked_voice_alone_and_edges()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] t) = Levels();
        for (int i = 0; i < Probes.Length; i++)
            t[i].Should().BeApproximately(c[i], 1.5, $"probe {Probes[i]}");
        c[2].Should().BeGreaterThan(-20, "under the pick-up only the voice is heard");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_line_one_frame_off_is_seen_as_different_on_its_first_frames(int frames)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] same) = Levels();
        (_, double[] off) = Levels(frames / Fps);
        int edge = frames > 0 ? 4 : 6; // a late line misses the first frames of the window; an early one sounds in the frames before it
        Math.Abs(off[edge] - c[edge]).Should().BeGreaterThan(Math.Abs(same[edge] - c[edge]) + 1.5, "the voice starts a frame away from the compile's");
    }

    [Fact]
    public void A_timeline_that_was_not_given_the_lines_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] t) = Levels(placeLines: false);
        Math.Abs(t[2] - c[2]).Should().BeGreaterThan(20, "the voice under the pick-up is missing");
    }
}
