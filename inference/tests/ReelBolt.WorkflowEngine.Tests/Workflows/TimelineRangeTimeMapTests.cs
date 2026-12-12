using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineRangeTimeMapTests
{
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly AssetRef AssetB = new(AssetRefKind.ProjectFile, Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), null);
    private static readonly AssetRef AssetC = new(AssetRefKind.ProjectFile, Guid.Parse("cccccccc-cccc-4ccc-8ccc-cccccccccccc"), null);
    private static readonly Guid ClipA = Guid.Parse("a0000000-0000-4000-8000-000000000001");
    private static readonly Guid ClipB = Guid.Parse("b0000000-0000-4000-8000-000000000002");
    private static readonly Guid ClipC = Guid.Parse("c0000000-0000-4000-8000-000000000003");

    private static Track VideoTrack(params Item[] items) =>
        new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, items);

    private static MediaClip Clip(Guid id, long from, long to, AssetRef asset, long sourceIn = 0, double rate = 1.0, bool reverse = false, bool hold = false) =>
        new(id, "clip", from, to, asset, sourceIn, rate, Reverse: reverse, Hold: hold);

    private static EditTimeline Doc(params Track[] tracks) => DocAt(30, tracks);

    private static EditTimeline DocAt(int fps, params Track[] tracks) => DocWith(fps, null, tracks);

    private static EditTimeline DocWith(int fps, IReadOnlyList<EditSequence>? sequences, params Track[] tracks) =>
        new(1, Guid.NewGuid(), Guid.NewGuid(), "doc",
            new EditTimelineSettings(1920, 1080, new Rational(fps, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0), tracks, [], Sequences: sequences);

    private static EditTimeline Fixture() => Doc(
        VideoTrack(Clip(ClipA, 0, 60, AssetA), Clip(ClipB, 90, 150, AssetB, sourceIn: 30, rate: 2.0)),
        VideoTrack(Clip(ClipC, 30, 80, AssetC, sourceIn: 300)));

    [Fact]
    public void Whole_timeline_golden_covers_speed_change_gap_and_two_tracks()
    {
        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(Fixture(), null);

        map.Version.Should().Be(1);
        map.Fps.Should().Be(30);
        map.InFrame.Should().Be(0);
        map.OutFrame.Should().Be(150);
        map.Segments.Should().Equal(
            new TimelineTimeMapSegment(0, 60, 0, ClipA, AssetA, 0.0, 1.0),
            new TimelineTimeMapSegment(90, 150, 90, ClipB, AssetB, 1.0, 2.0),
            new TimelineTimeMapSegment(30, 80, 30, ClipC, AssetC, 10.0, 1.0));
    }

    [Theory]
    [InlineData(0.5, 15, "a0000000-0000-4000-8000-000000000001", 0.5)]
    [InlineData(1.5, 45, "c0000000-0000-4000-8000-000000000003", 10.5)]
    [InlineData(3.5, 105, "b0000000-0000-4000-8000-000000000002", 2.0)]
    public void Range_seconds_map_to_the_topmost_clip_and_its_source_time(double sec, long frame, string clip, double sourceSec)
    {
        TimelineTimeMapPoint? point = TimelineRangeTimeMapBuilder.Build(Fixture(), null).MapRangeSecToTimeline(sec);

        point.Should().NotBeNull();
        point!.TimelineFrame.Should().Be(frame);
        point.ClipId.Should().Be(Guid.Parse(clip));
        point.SourceSec.Should().BeApproximately(sourceSec, 1e-9);
    }

    [Fact]
    public void A_gap_maps_to_a_timeline_frame_without_a_clip()
    {
        TimelineTimeMapPoint? point = TimelineRangeTimeMapBuilder.Build(Fixture(), null).MapRangeSecToTimeline(2.8);

        point!.TimelineFrame.Should().Be(84);
        point.ClipId.Should().BeNull();
        point.SourceSec.Should().BeNull();
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(5.0)]
    [InlineData(double.NaN)]
    public void Times_outside_the_range_map_to_nothing(double sec)
    {
        TimelineRangeTimeMapBuilder.Build(Fixture(), null).MapRangeSecToTimeline(sec).Should().BeNull();
    }

    [Fact]
    public void A_sub_range_counts_frames_from_its_own_start()
    {
        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(Fixture(), new TimelineRenderRange(45, 100));

        map.InFrame.Should().Be(45);
        map.OutFrame.Should().Be(100);
        map.Segments.Should().Equal(
            new TimelineTimeMapSegment(0, 15, 45, ClipA, AssetA, 1.5, 1.0),
            new TimelineTimeMapSegment(45, 55, 90, ClipB, AssetB, 1.0, 2.0),
            new TimelineTimeMapSegment(0, 35, 45, ClipC, AssetC, 10.5, 1.0));
        TimelineTimeMapPoint point = map.MapRangeSecToTimeline(0.1)!;
        point.TimelineFrame.Should().Be(48);
        point.ClipId.Should().Be(ClipC);
    }

    [Fact]
    public void A_reversed_clip_reads_source_time_backwards()
    {
        EditTimeline document = Doc(VideoTrack(Clip(ClipA, 0, 60, AssetA, sourceIn: 0, reverse: true)));

        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(document, null);

        map.Segments.Should().ContainSingle().Which.Reverse.Should().BeTrue();
        map.MapRangeSecToTimeline(0.0)!.SourceSec.Should().BeApproximately(59.0 / 30, 1e-9);
        map.MapRangeSecToTimeline(1.0)!.SourceSec.Should().BeApproximately(29.0 / 30, 1e-9);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(30)]
    [InlineData(60)]
    public void A_frame_boundary_second_lands_on_that_frame_and_the_clip_that_starts_there(int fps)
    {
        EditTimeline document = DocAt(fps, VideoTrack(Clip(ClipA, 0, 100, AssetA), Clip(ClipB, 100, 200, AssetB)));
        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(document, null);

        for (int frame = 0; frame < 200; frame++)
        {
            Guid expected = frame < 100 ? ClipA : ClipB;
            TimelineTimeMapPoint exact = map.MapRangeSecToTimeline((double)frame / fps)!;
            TimelineTimeMapPoint rounded = map.MapRangeSecToTimeline(Math.Round((double)frame / fps, 3))!;

            exact.TimelineFrame.Should().Be(frame, "frame {0} at {1} fps", frame, fps);
            exact.ClipId.Should().Be(expected, "frame {0} at {1} fps", frame, fps);
            rounded.TimelineFrame.Should().Be(frame, "frame {0} at {1} fps, rounded to the millisecond", frame, fps);
            rounded.ClipId.Should().Be(expected, "frame {0} at {1} fps, rounded to the millisecond", frame, fps);
        }
    }

    [Fact]
    public void A_time_inside_a_frame_stays_on_that_frame()
    {
        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(DocAt(30, VideoTrack(Clip(ClipA, 0, 100, AssetA), Clip(ClipB, 100, 200, AssetB))), null);

        map.MapRangeSecToTimeline(99.5 / 30)!.ClipId.Should().Be(ClipA);
        map.MapRangeSecToTimeline(100.5 / 30)!.ClipId.Should().Be(ClipB);
        map.MapRangeSecToTimeline(200.0 / 30).Should().BeNull();
    }

    [Fact]
    public void Speed_ramp_pieces_carry_the_real_clip_id_and_keep_their_piece_id_apart()
    {
        MediaClip ramped = new(ClipA, "ramp", 0, 300, AssetA, 0, 2.0, SpeedRamp: new SpeedRamp(1.0, 3.0));

        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(Doc(VideoTrack(ramped)), null);

        map.Segments.Count.Should().BeGreaterThan(1);
        map.Segments.Should().OnlyContain(segment => segment.ClipId == ClipA);
        map.Segments[0].PieceId.Should().BeNull();
        map.Segments.Skip(1).Should().OnlyContain(segment => segment.PieceId != null && segment.PieceId != ClipA);
        map.MapRangeSecToTimeline(8.0)!.ClipId.Should().Be(ClipA);
    }

    [Fact]
    public void Clips_expanded_from_a_compound_clip_carry_the_compound_clip_id()
    {
        Guid compoundId = Guid.Parse("d0000000-0000-4000-8000-000000000004");
        Guid sequenceId = Guid.Parse("e0000000-0000-4000-8000-000000000005");
        EditSequence sequence = new(sequenceId, "seq", [VideoTrack(Clip(ClipA, 0, 60, AssetA))]);
        EditTimeline document = DocWith(30, [sequence], VideoTrack(new CompoundClip(compoundId, "compound", 0, 60, sequenceId)));

        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(document, null);

        map.Segments.Should().ContainSingle().Which.ClipId.Should().Be(compoundId);
        map.Segments[0].PieceId.Should().NotBeNull().And.NotBe(compoundId);
        map.MapRangeSecToTimeline(0.5)!.ClipId.Should().Be(compoundId);
    }

    [Fact]
    public void Clips_expanded_from_a_multicam_clip_carry_the_multicam_clip_id()
    {
        Guid multicamId = Guid.Parse("d0000000-0000-4000-8000-000000000006");
        Guid angle1 = Guid.Parse("f0000000-0000-4000-8000-000000000007");
        Guid angle2 = Guid.Parse("f0000000-0000-4000-8000-000000000008");
        MulticamClip multicam = new(multicamId, "multi", 0, 90,
            [new MulticamAngle(angle1, "one", AssetA), new MulticamAngle(angle2, "two", AssetB)], angle1, [new MulticamCut(45, angle2)]);

        TimelineTimeMap map = TimelineRangeTimeMapBuilder.Build(Doc(VideoTrack(multicam)), null);

        map.Segments.Count.Should().Be(2);
        map.Segments.Should().OnlyContain(segment => segment.ClipId == multicamId);
        map.MapRangeSecToTimeline(2.0)!.ClipId.Should().Be(multicamId);
    }

    [Fact]
    public void The_map_is_deterministic_and_serialises_with_the_documented_shape()
    {
        string first = JsonSerializer.Serialize(TimelineRangeTimeMapBuilder.Build(Fixture(), null), EditTimelineJson.Options);
        string again = JsonSerializer.Serialize(TimelineRangeTimeMapBuilder.Build(Fixture(), null), EditTimelineJson.Options);

        again.Should().Be(first);
        using JsonDocument json = JsonDocument.Parse(first);
        json.RootElement.GetProperty("version").GetInt32().Should().Be(1);
        json.RootElement.GetProperty("segments").EnumerateArray().First().EnumerateObject().Select(p => p.Name)
            .Should().Equal("rangeStartFrame", "rangeEndFrame", "timelineStartFrame", "clipId", "assetRef", "sourceStartSec", "rate");
    }

    [Fact]
    public void A_source_info_without_a_time_map_serialises_byte_identically()
    {
        VideoAnalysisSourceInfo info = new(0, "k", new VideoAnalysisMedia(1, 30, 1, 10, 10));

        JsonSerializer.Serialize(info).Should().NotContain("TimeMap").And.NotContain("timeMap");
    }
}
