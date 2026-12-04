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
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The music level against the compile, with real ffmpeg on a tone. The compile path is the music branch of <see cref="MusicMixFilterBuilder"/>
/// at the level it was told (an absolute bed level: no lift, no limiter, no zero-length fades). The timeline path is the compile's kept plan
/// through the fold (the music clip's own gain) and the timeline's own mix. The mean level (dB) is compared in the middle of the program.
/// </summary>
public class MusicGainParityRealFfmpegTests
{
    private const int W = 320, H = 180;
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid MusicFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);
    private static readonly AssetRef Music = new(AssetRefKind.ProjectFile, MusicFile, null);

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

    private static (double Compile, double Timeline) Levels(double compileDb, double? timelineDb, bool plan = true)
    {
        string dir = Directory.CreateTempSubdirectory("n3-music-").FullName;
        try
        {
            string film = Path.Combine(dir, "film.mp4"), music = Path.Combine(dir, "music.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", $"color=c=0x404040:s={W}x{H}:r=30:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-y", film]);
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2,volume=-6dB", "-c:a", "pcm_s16le", "-y", music]);

            double bed = Math.Round(Math.Pow(10, compileDb / 20.0), 5);
            ResolvedMusic resolved = new("m", MusicFile, "m", music, 2, 2, 2, false, bed, bed, 0.3, 0, 0, [], Limit: false, SkipZeroFades: true);
            string compile = Path.Combine(dir, "compile.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(["-i", music, "-filter_complex", MusicMixFilterBuilder.BuildMusicBranch(0, resolved), "-map", "[amus]", "-ar", "48000", "-ac", "2", "-y", compile]);

            VideoAnalysisMedia media = new(2, 30, 1, W, H, "h264", null);
            VideoAnalysisArtifact artifact = new(
                2, media, [new("s1", 0, 2)], [], [], [], [],
                new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
                Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
            FootageAnchors anchors = new(artifact);
            anchors.AddAsset("m", new AnchorAsset(Music, 2));
            if (plan && timelineDb is { } db) anchors.SetProgramPlan(new AnchorProgramPlan(db, null, []));
            ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
            TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioTranslator.Translate(Author, resolved, null).Actions]);
            EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target, anchors.Settings);
            Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 60, Film)]);
            TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed with { Tracks = [video] }, [batch]);
            fold.Dropped.Should().BeEmpty();
            MediaProbeResult probe = new(2, 30, 1, W, H, "h264", null, null);
            MediaProbeResult audioProbe = new(2, 0, 1, 0, 0, null, "pcm_s16le", null);
            Dictionary<AssetRef, LocalAsset> assets = new()
            {
                [Film] = new LocalAsset(film, "film|1", probe),
                [Music] = new LocalAsset(music, "music|1", audioProbe),
            };
            ResolvedRenderTarget render = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), fold.Document.Settings);
            string timeline = Path.Combine(dir, "timeline.wav");
            MediaOverlayParityRealFfmpegTests.Ffmpeg(AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(fold.Document, null), render, assets, timeline, 2, fold.Document.Tracks, fold.Document.Buses));
            return (MeanDb(compile, 0.3, 1.7), MeanDb(timeline, 0.3, 1.7));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData(-3.0)]
    [InlineData(-12.0)]
    [InlineData(-23.5)]
    public void The_music_plays_at_the_level_the_compile_was_told(double db)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double c, double t) = Levels(db, db);
        t.Should().BeApproximately(c, 0.3, "the timeline's music sits where the compile's does");
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(1.0)]
    public void A_music_clip_one_decibel_off_is_seen_as_different(double offset)
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double c, double t) = Levels(-12, -12 + offset);
        Math.Abs(t - c).Should().BeGreaterThan(0.7);
    }

    [Fact]
    public void A_timeline_that_was_not_given_the_level_is_seen_as_different()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;
        (double c, double t) = Levels(-12, null);
        Math.Abs(t - c).Should().BeGreaterThan(3);
    }
}
