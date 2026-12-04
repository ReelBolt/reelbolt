#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using Xunit.Abstractions;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// A covered recipe at its default music and sound-effect settings (none set in the config): the compile's music and sound-effect
/// branches at the values the compile resolves from the defaults, against the run timeline the fold builds from the same resolved data
/// and the timeline's own mix. Real ffmpeg on tones; a second compile of the same input is the noise floor.
/// </summary>
public class DefaultAudioParityRealFfmpegTests(ITestOutputHelper output)
{
    private const int W = 320, H = 180;
    private const double Program = 8;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid MusicFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly Guid SfxFile = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static readonly AssetRef Music = new(AssetRefKind.ProjectFile, MusicFile, null);
    private static readonly AssetRef Sfx = new(AssetRefKind.ProjectFile, SfxFile, null);
    private static readonly VideoCompileStepConfig Defaults = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

    private static double MeanDb(string file, double from, double to)
    {
        ProcessStartInfo psi = new("ffmpeg") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in new[] { "-hide_banner", "-nostdin", "-loglevel", "info", "-ss", from.ToString(CultureInfo.InvariantCulture), "-t", (to - from).ToString(CultureInfo.InvariantCulture), "-i", file, "-vn", "-af", "volumedetect", "-f", "null", "-" })
            psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Match m = Regex.Match(err, @"mean_volume:\s*(-?[\d.]+|-inf)\s*dB");
        m.Success.Should().BeTrue(err);
        return m.Groups[1].Value == "-inf" ? -91 : double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static ResolvedMusic DefaultMusic(string path, double trackSec, IReadOnlyList<MusicLiftWindow>? lifts = null)
    {
        double bedDb = Defaults.MusicBedBalancedDb;
        double bed = Math.Round(Math.Pow(10, bedDb / 20.0), 5);
        double duck = Math.Round(Math.Pow(10, (bedDb + Defaults.MusicDuckNormalDb) / 20.0), 5);
        return new ResolvedMusic("m", MusicFile, "m", path, trackSec, Program, Program, trackSec < Program, bed, duck,
            Defaults.MusicDuckRampMs / 1000.0, Defaults.MusicFadeInMs / 1000.0, Defaults.MusicFadeOutMs / 1000.0, lifts ?? []);
    }

    private static ResolvedSfxCue DefaultCue(string path, double clipSec, double at) =>
        new("x1", "e1", SfxFile, "hit", path, at, Math.Min(clipSec, Defaults.MaxSfxCueSeconds),
            Math.Round(Math.Pow(10, Defaults.SfxNormalDb / 20.0), 5), Defaults.SfxFadeOutMs / 1000.0, "OnCut");

    private sealed record Run(string Dir, string Film, string Music, string Sfx);

    private static Run Media(double musicSec, double sfxSec)
    {
        string dir = Directory.CreateTempSubdirectory("n15-defaults-").FullName;
        string film = Path.Combine(dir, "film.mp4"), music = Path.Combine(dir, "music.wav"), sfx = Path.Combine(dir, "sfx.wav");
        string d = Program.ToString(CultureInfo.InvariantCulture);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d={d}", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={musicSec.ToString(CultureInfo.InvariantCulture)},volume=-6dB", "-c:a", "pcm_s16le", "-y", music]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"sine=frequency=1000:sample_rate=48000:duration={sfxSec.ToString(CultureInfo.InvariantCulture)},volume=-6dB", "-c:a", "pcm_s16le", "-y", sfx]);
        return new Run(dir, film, music, sfx);
    }

    private static string Compile(Run run, ResolvedMusic? music, ResolvedSfxCue? cue, string name)
    {
        string outFile = Path.Combine(run.Dir, name);
        if (music is not null)
        {
            List<string> args = music.LoopInput ? ["-stream_loop", "-1", "-i", run.Music] : ["-i", run.Music];
            MediaOverlayParityRealFfmpegTests.Ffmpeg([.. args, "-filter_complex", MusicMixFilterBuilder.BuildMusicBranch(0, music), "-map", "[amus]", "-ar", "48000", "-ac", "2", "-t", Program.ToString(CultureInfo.InvariantCulture), "-y", outFile]);
        }
        else
        {
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", run.Sfx, "-filter_complex", SfxMixFilterBuilder.BuildCueBranch(0, 0, cue!) + ";[sfx0]apad=whole_dur=" + Program.ToString(CultureInfo.InvariantCulture) + "[o]", "-map", "[o]", "-ar", "48000", "-ac", "2", "-y", outFile]);
        }

        return outFile;
    }

    private static string Timeline(Run run, ResolvedMusic? music, ResolvedSfxCue? cue, double musicSec, double sfxSec, double? planGainDb)
    {
        VideoAnalysisMedia media = new(Program, 30, 1, W, H, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, Program)], [], [], [], [],
            new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)],
            Events: cue is null ? null : [new VideoAnalysisRenderEvent("e1", "hit", "hit", (int)Math.Round(cue.OutputStartSec * 30), cue.OutputStartSec, SourceIndex: 0)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddAsset("m", new AnchorAsset(Music, musicSec));
        anchors.AddAsset("x1", new AnchorAsset(Sfx, sfxSec));
        if (planGainDb is { } db) anchors.SetProgramPlan(new AnchorProgramPlan(db, null, []));
        if (VideoCompileStepExecutor.BuildSoundMix(cue is null ? [] : [cue], music) is { } mix) anchors.SetSoundMix(mix);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioTranslator.Translate(Author, music, cue is null ? null : [cue]).Actions]);
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
        long frames = (long)(Program * 30);
        Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, frames, Film)]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed with { Tracks = [video] }, [batch]);
        fold.Dropped.Should().BeEmpty();
        MediaProbeResult probe = new(Program, 30, 1, W, H, "h264", null, null);
        Dictionary<AssetRef, LocalAsset> assets = new()
        {
            [Film] = new LocalAsset(run.Film, "film|1", probe),
            [Music] = new LocalAsset(run.Music, "music|1", new MediaProbeResult(musicSec, 0, 1, 0, 0, null, "pcm_s16le", null)),
            [Sfx] = new LocalAsset(run.Sfx, "sfx|1", new MediaProbeResult(sfxSec, 0, 1, 0, 0, null, "pcm_s16le", null)),
        };
        ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
        string timeline = Path.Combine(run.Dir, "timeline.wav");
        MediaOverlayParityRealFfmpegTests.Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(fold.Document, null), render, assets, timeline, 2, fold.Document.Tracks, fold.Document.Buses));
        return timeline;
    }

    private void Report(string what, string a, string b, string t, params (double From, double To)[] windows)
    {
        foreach ((double from, double to) in windows)
        {
            double ca = MeanDb(a, from, to), cb = MeanDb(b, from, to), tl = MeanDb(t, from, to);
            output.WriteLine(FormattableString.Invariant($"{what} {from:0.0}-{to:0.0}s: compile {ca:0.00} dB, compile again {cb:0.00} dB, timeline {tl:0.00} dB, timeline - compile {tl - ca:+0.00;-0.00} dB"));
        }
    }

    [Fact]
    public void Default_music_bed_on_the_timeline_against_the_compile()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Run run = Media(musicSec: 5, sfxSec: 1);
        try
        {
            ResolvedMusic music = DefaultMusic(run.Music, 5, [new MusicLiftWindow(2.0, 2.6)]);
            string a = Compile(run, music, null, "c1.wav"), b = Compile(run, music, null, "c2.wav");
            string t = Timeline(run, music, null, 5, 1, planGainDb: null);
            Report("music", a, b, t, (0.0, 0.5), (2.0, 3.5), (3.0, 3.5), (5.5, 6.5), (7.6, 8.0));
            MeanDb(a, 2, 3.5).Should().BeApproximately(MeanDb(b, 2, 3.5), 0.05, "two compiles agree");
            MeanDb(t, 2, 3.5).Should().BeApproximately(MeanDb(a, 2, 3.5), 1.0, "the timeline plays the default bed where the compile does");
            MeanDb(a, 2.1, 2.5).Should().BeGreaterThan(MeanDb(a, 3.0, 3.5) + 4, "the compile lifts the bed under the speech window");
            MeanDb(t, 2.1, 2.5).Should().BeApproximately(MeanDb(a, 2.1, 2.5), 0.05, "the timeline lifts the bed under the speech window");
            MeanDb(t, 3.0, 3.5).Should().BeApproximately(MeanDb(a, 3.0, 3.5), 0.05, "the timeline ducks the bed outside speech");
            MeanDb(t, 0, 0.5).Should().BeLessThan(MeanDb(t, 2, 3.5) - 10, "the timeline fades the bed in");
            MeanDb(a, 0, 0.5).Should().BeLessThan(MeanDb(a, 2, 3.5) - 10, "the compile fades the bed in");
            MeanDb(t, 0, 0.5).Should().BeApproximately(MeanDb(a, 0, 0.5), 0.05, "the timeline's fade-in matches afade at the two-compile baseline");
            MeanDb(t, 7.6, 8.0).Should().BeApproximately(MeanDb(a, 7.6, 8.0), 0.05, "the timeline's fade-out matches afade at the two-compile baseline");
            MeanDb(t, 7.6, 8.0).Should().BeLessThan(MeanDb(t, 2, 3.5) - 15, "the timeline fades the bed out");
            MeanDb(a, 7.6, 8.0).Should().BeLessThan(MeanDb(a, 2, 3.5) - 15, "the compile fades the bed out");
            MeanDb(t, 5.5, 6.5).Should().BeApproximately(MeanDb(a, 5.5, 6.5), 1.0, "the track loops where the compile loops it");
        }
        finally
        {
            Directory.Delete(run.Dir, true);
        }
    }

    [Fact]
    public void Default_sound_effect_on_the_timeline_against_the_compile()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        Run run = Media(musicSec: 1, sfxSec: 6);
        try
        {
            ResolvedSfxCue cue = DefaultCue(run.Sfx, 6, 1.0);
            string a = Compile(run, null, cue, "c1.wav"), b = Compile(run, null, cue, "c2.wav");
            string t = Timeline(run, null, cue, 1, 6, planGainDb: null);
            Report("sfx", a, b, t, (1.5, 3.5), (4.2, 4.8), (4.88, 5.0));
            MeanDb(a, 1.5, 3.5).Should().BeApproximately(MeanDb(b, 1.5, 3.5), 0.05, "two compiles agree");
            MeanDb(t, 1.5, 3.5).Should().BeApproximately(MeanDb(a, 1.5, 3.5), 1.0, "the timeline plays the default cue level");
            MeanDb(t, 4.2, 4.8).Should().BeApproximately(MeanDb(a, 4.2, 4.8), 1.0, "the timeline plays the default cue length");
            MeanDb(a, 4.88, 5.0).Should().BeLessThan(MeanDb(a, 1.5, 3.5) - 3, "the compile fades the cue out");
            MeanDb(t, 4.88, 5.0).Should().BeApproximately(MeanDb(a, 4.88, 5.0), 0.05, "the timeline fades the cue out as the compile does");
        }
        finally
        {
            Directory.Delete(run.Dir, true);
        }
    }
}
