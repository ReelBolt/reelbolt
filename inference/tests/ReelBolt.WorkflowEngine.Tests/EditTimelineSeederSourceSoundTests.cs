using System;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class EditTimelineSeederSourceSoundTests
{
    private static readonly AssetRef Source = new(AssetRefKind.ProjectFile, Guid.Parse("99999999-9999-4999-8999-999999999901"));
    private static readonly AssetRef Effect = new(AssetRefKind.ProjectFile, Guid.Parse("99999999-9999-4999-8999-999999999902"));

    [Theory]
    [InlineData("A1")]
    [InlineData("Camera audio")]
    public void The_source_sound_a_run_wrote_as_its_own_audio_track_is_seeded_once(string trackName)
    {
        // Given a run manifest whose audio track repeats the sound of each picture cut
        EditTimeline timeline = Seed(trackName, Sound("s1", 0, 9, 0), Sound("s2", 9, 17, 20));

        // Then only the camera audio carries it
        Track only = timeline.Tracks.Should().ContainSingle(t => t.Kind == TrackKind.Audio).Which;
        only.Name.Should().Be(EditTimelineSeeder.CameraAudioName);
        only.Items.Select(i => (i.RecordIn, i.RecordOut)).Should().Equal((0L, 270L), (270L, 510L));
    }

    [Fact]
    public void A_level_set_on_the_source_sound_moves_to_the_camera_audio()
    {
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 9, 0) with { BedDbfs = -4 });

        MediaClip first = timeline.Tracks.Single(t => t.Kind == TrackKind.Audio).Items.OfType<MediaClip>().First();
        first.GainDb!.Value.Should().Be(-4);
    }

    [Fact]
    public void Sound_effects_on_the_same_track_are_kept()
    {
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 9, 0), new TimelineItem("fx", 2, 3, SourceIndex: 1, SourceStartSec: 0));

        Track effects = timeline.Tracks.Single(t => t.Name == "SFX");
        effects.Items.OfType<MediaClip>().Should().ContainSingle().Which.AssetRef.Should().Be(Effect);
    }

    [Fact]
    public void Source_sound_running_past_its_picture_keeps_only_the_extra_part()
    {
        // Given the first cut's sound carries one second into the second cut
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 10, 0));

        // Then that second survives, reading the source where the picture left off
        MediaClip tail = timeline.Tracks.Single(t => t.Name == "SFX").Items.OfType<MediaClip>().Single();
        (tail.RecordIn, tail.RecordOut, tail.SourceIn).Should().Be((270L, 300L, 270L));
    }

    [Fact]
    public void Source_sound_with_no_camera_audio_under_it_keeps_its_source_start()
    {
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 9, 40));

        MediaClip moved = timeline.Tracks.Single(t => t.Name == "SFX").Items.OfType<MediaClip>().Single();
        moved.SourceIn.Should().Be(1200);
    }

    [Fact]
    public void Source_sound_with_no_camera_audio_under_it_keeps_its_level()
    {
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 9, 40) with { BedDbfs = -4 });

        MediaClip moved = timeline.Tracks.Single(t => t.Name == "SFX").Items.OfType<MediaClip>().Single();
        moved.GainDb!.Value.Should().Be(-4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-4.0)]
    public void Sound_running_past_its_picture_plays_at_the_same_level_as_the_camera_audio(double? bed)
    {
        EditTimeline timeline = Seed("A1", Sound("s1", 0, 10, 0) with { BedDbfs = bed, GainDb = -6 });

        MediaClip tail = timeline.Tracks.Single(t => t.Name == "SFX").Items.OfType<MediaClip>().Single();
        MediaClip camera = timeline.Tracks.Single(t => t.Name == EditTimelineSeeder.CameraAudioName).Items.OfType<MediaClip>().First();
        (tail.GainDb?.Value, camera.GainDb?.Value).Should().Be((bed, bed));
    }

    private static TimelineItem Sound(string id, double start, double end, double sourceStart) =>
        new(id, start, end, SourceIndex: 0, SourceStartSec: sourceStart);

    private static EditTimeline Seed(string audioTrackName, params TimelineItem[] audio)
    {
        var manifest = new TimelineManifest(
            Version: 1,
            ProjectId: Guid.NewGuid(),
            ExecutionId: Guid.NewGuid(),
            OutputVideo: new TimelineOutputVideo(1920, 1080, 30, 17, "renders/out.mp4"),
            Sources:
            [
                new TimelineSource(0, "sources/a.mp4", 60, 1920, 1080, 30, ProjectFileId: Source.ProjectFileId),
                new TimelineSource(1, "sources/fx.wav", 1, 0, 0, 30, ProjectFileId: Effect.ProjectFileId)
            ],
            Tracks:
            [
                new TimelineTrack("v", "video", "V1", 0,
                [
                    new TimelineItem("c1", 0, 9, SourceIndex: 0, SourceStartSec: 0),
                    new TimelineItem("c2", 9, 17, SourceIndex: 0, SourceStartSec: 20)
                ]),
                new TimelineTrack("a", "music", audioTrackName, 1, audio)
            ]);

        return EditTimelineSeeder.Seed(
            manifest,
            Guid.NewGuid(),
            _ => null,
            sourceHasAudio: key => key == "sources/a.mp4",
            resolveSourceIdentity: source => source.ProjectFileId == Source.ProjectFileId ? Source : Effect);
    }
}
