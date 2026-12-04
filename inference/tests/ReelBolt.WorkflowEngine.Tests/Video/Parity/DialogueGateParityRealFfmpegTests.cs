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
/// The film's own sound under the spoken lines against the compile, with real ffmpeg on a tone (the dialogue bed alone, no voice clip). The
/// compile path is its own <see cref="DialogueGate"/> volume filter; the timeline path is the compile's kept gate through the fold (duck keys
/// on the cut's sound track) and the timeline's own mix. The mean level (dB) is compared outside the windows, inside a duck, inside a mute,
/// in the middle of a ramp and on each edge of a window.
/// </summary>
public class DialogueGateParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private const int Seconds = 5;
    private const double Fps = 30;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static Guid TrackId(string name) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:" + name)));

    private static readonly AnchorWindow Duck = new(1.0, 2.0);
    private static readonly AnchorWindow Mute = new(3.0, 3.6);

    private static AnchorDialogueGate Gate(double db = -12, int ramp = 300, double shift = 0, string mode = "DuckDialogue") =>
        new(mode, db, ramp, [new(Duck.StartSec + shift, Duck.EndSec + shift)], [Mute]);

    private static DialogueGate Compile(AnchorDialogueGate g) => new(
        [.. g.DuckWindows.Select(w => (w.StartSec, w.EndSec))], [.. g.MuteWindows.Select(w => (w.StartSec, w.EndSec))],
        Math.Pow(10, g.DuckGainDb / 20.0), g.RampMs / 1000.0, g.Mode);

    /// <summary>The mean level of each probe window of the compile's film sound and of the timeline's, for the gate each was given.</summary>
    private static (double[] Compile, double[] Timeline) Levels(AnchorDialogueGate compileGate, AnchorDialogueGate? timelineGate, (double From, double To)[] probes)
    {
        string dir = Directory.CreateTempSubdirectory("gate-parity-").FullName;
        try
        {
            string film = Path.Combine(dir, "film.mp4");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d={Seconds}", "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={Seconds}",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-y", film]);
            string compile = Path.Combine(dir, "compile.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", film, "-vn", "-af", Compile(compileGate).BuildVolumeFilter(), "-ar", "48000", "-ac", "2", "-c:a", "pcm_s16le", "-y", compile]);

            VideoAnalysisMedia media = new(Seconds, 30, 1, W, H, "h264", "aac");
            VideoAnalysisArtifact artifact = new(
                Seconds, media, [new("s1", 0, Seconds)], [], [], [], [],
                new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
                Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
            FootageAnchors anchors = new(artifact);
            if (timelineGate is not null) anchors.SetVoiceMix(new AnchorVoiceMix([], timelineGate));
            ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
            VideoCompileStepConfig config = System.Text.Json.JsonSerializer.Deserialize<VideoCompileStepConfig>("{\"voiceoverMode\":\"DuckDialogue\"}", VideoCompileParityInventory.ConfigJson)!;
            TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioParityTranslator.Translate(Author, config, null).Actions]);
            EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
            long frames = (long)(Seconds * Fps);
            Track Make(string name, TrackKind kind, Guid clip) => new(TrackId(name), kind, name, null, 64, false, true, false, false, null, [new MediaClip(clip, "film", 0, frames, Film)]);
            TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(
                seed with { Tracks = [Make("V1", TrackKind.Video, Guid.Parse("10000000-0000-4000-8000-000000000001")), Make("A1", TrackKind.Audio, Guid.Parse("10000000-0000-4000-8000-000000000002"))] }, [batch]);
            fold.Dropped.Should().BeEmpty();
            Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(film, "film|1", new MediaProbeResult(Seconds, 30, 1, W, H, "h264", "aac", null)) };
            ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
            string timeline = Path.Combine(dir, "timeline.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(fold.Document, null), render, assets, timeline, Seconds, fold.Document.Tracks, fold.Document.Buses));
            return ([.. probes.Select(p => Mean(compile, p))], [.. probes.Select(p => Mean(timeline, p))]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static double Mean(string file, (double From, double To) p) => MeasureDb(file, p.From, p.To);

    private static double MeasureDb(string file, double from, double to)
    {
        System.Diagnostics.ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    // outside every window, the middle of the duck, the middle of the mute, the middle of the duck's ramp in, the middle of its ramp out
    private static readonly (double, double)[] Probes = [(0.2, 0.8), (1.4, 1.6), (3.2, 3.4), (1.12, 1.18), (1.82, 1.88), (2.5, 2.9), (3.29, 3.31)];

    [Theory]
    [InlineData(-12.0, 300)]
    [InlineData(-6.0, 100)]
    [InlineData(-20.0, 0)]
    public void The_sound_under_a_voice_is_ducked_and_silenced_as_the_compile_does(double db, int ramp)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] t) = Levels(Gate(db, ramp), Gate(db, ramp), Probes);
        for (int i = 0; i < Probes.Length - 1; i++)
            t[i].Should().BeApproximately(c[i], 1.5, $"probe {Probes[i]}");
        t[6].Should().BeLessThan(-45, "a mute window is silent at its middle (known difference: the render floors the sound at -60 dB, the compile reaches exact silence, both far below the voice)");
        c[6].Should().BeLessThan(-45);
    }

    [Fact]
    public void A_duck_one_decibel_off_or_a_ramp_that_is_a_different_length_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] same) = Levels(Gate(-12, 300), Gate(-12, 300), Probes);
        (_, double[] depth) = Levels(Gate(-12, 300), Gate(-9, 300), Probes);
        (_, double[] ramp) = Levels(Gate(-12, 300), Gate(-12, 100), Probes);
        Math.Abs(depth[1] - c[1]).Should().BeGreaterThan(2, "the duck depth is measured");
        Math.Abs(ramp[3] - c[3]).Should().BeGreaterThan(Math.Abs(same[3] - c[3]) + 2, "the ramp length is measured in the middle of the ramp");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_window_one_frame_off_is_seen_as_different_on_its_edge(int frames)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] same) = Levels(Gate(-12, 300), Gate(-12, 300), Probes);
        (_, double[] off) = Levels(Gate(-12, 300), Gate(-12, 300, shift: frames / Fps), Probes);
        double sameError = Math.Abs(same[3] - c[3]);
        Math.Abs(off[3] - c[3]).Should().BeGreaterThan(sameError + 0.4, "a ramp edge moved by a frame moves the level in the middle of the ramp");
    }

    [Fact]
    public void A_timeline_that_was_not_given_the_gate_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double[] c, double[] t) = Levels(Gate(), null, Probes);
        Math.Abs(t[6] - c[6]).Should().BeGreaterThan(20, "without the kept gate the cut's sound plays through the mute");
    }

    [Fact]
    public void A_wrong_mode_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        // The compile silenced the window; a timeline that only ducked it plays it at the duck level.
        AnchorDialogueGate muted = new("ReplaceDialogue", -12, 300, [], [Duck]);
        AnchorDialogueGate ducked = new("DuckDialogue", -12, 300, [Duck], []);
        (double[] c, double[] t) = Levels(muted, ducked, Probes);
        Math.Abs(t[1] - c[1]).Should().BeGreaterThan(20);
    }
}
