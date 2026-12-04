#nullable enable
using System;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The sound-effect cues a timeline-edition compile resolved, kept in its output and laid by the fold at the compile's level, length and fade.</summary>
public class SoundMixKeptDataTests
{
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid SfxFile = Guid.Parse("cccccccc-0000-4000-8000-000000000003");
    private static readonly VideoCompileStepConfig Defaults = new(1, new ExtractInputRef(ExtractInputSource.Previous), 0);

    private static ResolvedSfxCue Cue(double clipSec, double gainDb, double? at = null) =>
        new("x1", "e1", SfxFile, "hit", "p", at ?? 1.0, Math.Min(clipSec, Defaults.MaxSfxCueSeconds), Math.Round(Math.Pow(10, gainDb / 20.0), 5), Defaults.SfxFadeOutMs / 1000.0, "OnCut");

    private static MediaClip FoldCue(ResolvedSfxCue cue, double clipSec, bool keep)
    {
        VideoAnalysisMedia media = new(8, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 8)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)],
            Events: [new VideoAnalysisRenderEvent("e1", "hit", "hit", 30, 1.0, SourceIndex: 0)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddAsset("x1", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, SfxFile, null), clipSec));
        if (keep) anchors.SetSoundMix(VideoCompileStepExecutor.BuildSoundMix([cue])!);
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [.. AudioTranslator.Translate(Author, null, [cue]).Actions]);
        Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 240, new AssetRef(AssetRefKind.ProjectFile, FilmFile, null))]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings) with { Tracks = [video] }, [batch]);
        fold.Dropped.Should().BeEmpty();
        return fold.Document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Single(c => c.Intent?.Kind == "sfx");
    }

    [Fact]
    public void The_fold_accepts_the_production_timing_word_OnCut() =>
        FoldCue(Cue(6, Defaults.SfxNormalDb), 6, keep: true).RecordIn.Should().Be(30);

    [Fact]
    public void A_kept_cue_starts_at_the_compile_resolved_moment_including_lead_or_lag()
    {
        MediaClip clip = FoldCue(Cue(6, Defaults.SfxNormalDb, at: 1.5), 6, keep: true);
        clip.RecordIn.Should().Be(45);
    }

    [Fact]
    public void A_kept_cue_keeps_the_compile_level_length_and_fade()
    {
        ResolvedSfxCue cue = Cue(6, Defaults.SfxNormalDb);
        MediaClip clip = FoldCue(cue, 6, keep: true);
        clip.GainDb!.Value.Should().BeApproximately(Defaults.SfxNormalDb, 0.01);
        (clip.RecordOut - clip.RecordIn).Should().Be((long)Math.Round(Defaults.MaxSfxCueSeconds * 30));
        clip.FadeOutFrames.Should().Be((long)Math.Round(Defaults.SfxFadeOutMs / 1000.0 * 30, MidpointRounding.AwayFromZero));
    }

    [Fact]
    public void A_strong_cue_keeps_its_own_level()
    {
        MediaClip clip = FoldCue(Cue(2, Defaults.SfxStrongDb), 2, keep: true);
        clip.GainDb!.Value.Should().BeApproximately(Defaults.SfxStrongDb, 0.01);
        (clip.RecordOut - clip.RecordIn).Should().Be(60);
    }

    [Fact]
    public void Without_the_kept_cue_the_fold_lays_the_unadjusted_clip()
    {
        MediaClip clip = FoldCue(Cue(6, Defaults.SfxNormalDb), 6, keep: false);
        clip.GainDb.Should().BeNull();
        clip.FadeOutFrames.Should().Be(0);
    }

    [Fact]
    public void The_compile_keeps_its_cues_and_they_read_back_unchanged()
    {
        AnchorSoundMix? mix = VideoCompileStepExecutor.BuildSoundMix([Cue(6, Defaults.SfxNormalDb)]);
        JsonObject output = [];
        RunTimelineSoundMix.Write(output, mix!);
        RunTimelineSoundMix.Read(output.ToJsonString())!.Sfx.Should().BeEquivalentTo(mix!.Sfx);
        VideoCompileStepExecutor.BuildSoundMix([]).Should().BeNull();
        JsonObject none = [];
        RunTimelineSoundMix.Write(none, new AnchorSoundMix([]));
        none.Should().BeEmpty();
    }

    private static readonly Guid MusicFile = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private static AnchorMusicBed Bed(bool loop, params AnchorWindow[] lifts) =>
        new("m", -20, -30, 0.25, 1.5, 2, 8, loop, 0, lifts);

    private static MediaClip[] FoldBed(AnchorMusicBed? bed, double trackSec)
    {
        VideoAnalysisMedia media = new(8, 30, 1, 320, 180, "h264", null);
        VideoAnalysisArtifact artifact = new(
            2, media, [new("s1", 0, 8)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
        FootageAnchors anchors = new(artifact);
        anchors.AddAsset("m", new AnchorAsset(new AssetRef(AssetRefKind.ProjectFile, MusicFile, null), trackSec));
        if (bed is not null) anchors.SetSoundMix(new AnchorSoundMix([], bed));
        ShadowTimelineTarget target = new(Guid.NewGuid(), Guid.NewGuid(), Author.Step, Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, [TranslatorSupport.Make(Author, TimelineActionKind.PlaceMusic, ["m"], TranslatorSupport.WordsOf(("fit", "loop")))]);
        Track video = new(new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("track:V1"))), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
            [new MediaClip(Guid.Parse("10000000-0000-4000-8000-000000000001"), "film", 0, 240, new AssetRef(AssetRefKind.ProjectFile, FilmFile, null))]);
        TimelineFoldResult fold = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings) with { Tracks = [video] }, [batch]);
        fold.Dropped.Should().BeEmpty();
        return [.. fold.Document.Tracks.Where(t => t.Name.StartsWith("Music")).SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn)];
    }

    [Fact]
    public void A_kept_bed_with_no_lift_window_plays_at_the_dipped_level_with_its_fades()
    {
        MediaClip clip = FoldBed(Bed(false), 8).Single();
        clip.GainDb!.Value.Should().BeApproximately(-30, 0.01);
        clip.GainDb.Keys.Should().BeNullOrEmpty();
        clip.FadeInFrames.Should().Be(45);
        clip.FadeOutFrames.Should().Be(60);
        clip.RecordOut.Should().Be(240);
    }

    [Fact]
    public void A_kept_bed_rises_to_the_bed_level_over_a_lift_window()
    {
        MediaClip clip = FoldBed(Bed(false, new AnchorWindow(2, 4)), 8).Single();
        clip.GainDb!.Keys!.Max(k => k.Value).Should().BeApproximately(-20, 0.01);
        clip.GainDb.Keys!.Single(k => k.Frame == 0).Value.Should().BeApproximately(-30, 0.01);
        clip.GainDb.Keys!.Single(k => k.Frame == 68).Value.Should().BeApproximately(-20, 0.01);
        clip.GainDb.Keys!.Single(k => k.Frame == 60).Value.Should().BeApproximately(-30, 0.01);
    }

    [Fact]
    public void A_looping_bed_repeats_the_track_and_fades_at_the_two_ends_only()
    {
        MediaClip[] clips = FoldBed(Bed(true), 5);
        clips.Select(c => (c.RecordIn, c.RecordOut)).Should().Equal((0, 150), (150, 240));
        clips[0].FadeInFrames.Should().Be(45);
        clips[0].FadeOutFrames.Should().Be(0);
        clips[1].FadeInFrames.Should().Be(0);
        clips[1].FadeOutFrames.Should().Be(60);
    }

    [Fact]
    public void Without_the_kept_bed_the_fold_lays_the_plain_clip()
    {
        MediaClip clip = FoldBed(null, 5).Single();
        (clip.GainDb, clip.FadeInFrames, clip.FadeOutFrames).Should().Be(((Keyframed<double>?)null, 0L, 0L));
    }

    [Fact]
    public void The_compile_keeps_its_bed_and_it_reads_back_unchanged()
    {
        ResolvedMusic music = new("m", MusicFile, "m", "p", 5, 8, 8, true, 0.1, 0.0316, 0.25, 1.5, 2, [new MusicLiftWindow(2, 4)]);
        AnchorSoundMix mix = VideoCompileStepExecutor.BuildSoundMix([], music)!;
        mix.Music!.BedGainDb.Should().BeApproximately(-20, 0.01);
        mix.Music.DuckGainDb.Should().BeApproximately(-30, 0.01);
        JsonObject output = [];
        RunTimelineSoundMix.Write(output, mix);
        RunTimelineSoundMix.Read(output.ToJsonString())!.Music.Should().BeEquivalentTo(mix.Music);
    }
}
