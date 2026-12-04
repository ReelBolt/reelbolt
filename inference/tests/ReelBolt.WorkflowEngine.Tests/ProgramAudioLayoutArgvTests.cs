#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A document without a sound layout is mixed and delivered exactly as before (stereo, two channels); the layout word changes the mix's channel
/// layout and channel count, and a clip channel map or a track pan keeps the program stereo.
/// </summary>
public class ProgramAudioLayoutArgvTests
{
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000, AudioChannels: 1)),
    };

    private static EditTimeline Document(string? channelMap = null, double pan = 0)
    {
        Track film = new(Guid.Parse("11111111-0000-4000-8000-000000000001"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null,
            [new MediaClip(Guid.Parse("33333333-3333-4333-8333-333333333333"), "m", 0, 60, AssetA, ChannelMap: channelMap)], Pan: pan);
        return new(Guid.Parse("22222222-2222-4222-8222-222222222222"), Guid.NewGuid(), "d", Settings, [film], []);
    }

    private static IReadOnlyList<string> Mix(EditTimeline doc, string? layout)
    {
        ResolvedRenderTarget target = TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);
        return AudioMixBuilder.BuildMixArgs(SegmentPlanner.Plan(doc, null), target, Assets, "/scratch/mix.wav", 1, doc.Tracks, doc.Buses, null, layout);
    }

    private static string ChannelCount(IReadOnlyList<string> args) => args[args.ToList().IndexOf("-ac") + 1];

    private static string Graph(IReadOnlyList<string> args) => args[args.ToList().IndexOf("-filter_complex") + 1];

    [Theory]
    [InlineData(null)]
    [InlineData("stereo")]
    [InlineData("7.1")]
    public void Without_a_layout_word_the_mix_is_the_stereo_mix_it_always_was(string? layout)
    {
        EditTimeline doc = Document();
        IReadOnlyList<string> args = Mix(doc, layout);
        args.Should().Equal(Mix(doc, null));
        Graph(args).Should().Contain("aformat=channel_layouts=stereo,").And.Contain("adelay=0|0,").And.NotContain(":all=1");
        ChannelCount(args).Should().Be("2");
    }

    [Theory]
    [InlineData("mono", "mono", "1")]
    [InlineData("5.1", "5.1", "6")]
    public void A_layout_word_sets_the_channel_layout_and_the_channel_count_of_the_mix(string layout, string name, string channels)
    {
        IReadOnlyList<string> args = Mix(Document(), layout);
        Graph(args).Should().Contain($"aformat=channel_layouts={name},").And.NotContain("channel_layouts=stereo").And.Contain("adelay=0:all=1,").And.NotContain("adelay=0|0");
        ChannelCount(args).Should().Be(channels);
    }

    [Theory]
    [InlineData("left")]
    [InlineData("swap")]
    public void A_clip_channel_map_keeps_the_program_stereo(string channelMap)
    {
        EditTimeline doc = Document(channelMap);
        Mix(doc, "mono").Should().Equal(Mix(doc, null));
    }

    [Fact]
    public void A_track_pan_keeps_the_program_stereo()
    {
        EditTimeline doc = Document(pan: 0.5);
        Mix(doc, "5.1").Should().Equal(Mix(doc, null));
    }

    [Theory]
    [InlineData(1, false, "mono")]
    [InlineData(6, false, "5.1")]
    [InlineData(2, false, "stereo")]
    [InlineData(4, false, "stereo")]
    [InlineData(1, true, "stereo")]
    [InlineData(6, true, "stereo")]
    public void The_shared_rule_keeps_the_source_layout_unless_something_is_mixed_in(int channels, bool mixedIn, string expected) =>
        ProgramAudioLayout.Delivered(channels, mixedIn).Should().Be(expected);

    [Fact]
    public void A_missing_word_has_two_channels_and_the_stereo_name_as_the_final_encode_always_had()
    {
        ProgramAudioLayout.Channels(null).Should().Be(2);
        ProgramAudioLayout.FfmpegName(null).Should().Be("stereo");
        ProgramAudioLayout.Channels("mono").Should().Be(1);
        ProgramAudioLayout.Channels("5.1").Should().Be(6);
    }

    [Fact]
    public void Sources_that_disagree_or_are_unknown_are_stereo()
    {
        ProgramAudioLayout.Delivered([1, 6], false).Should().Be("stereo");
        ProgramAudioLayout.Delivered([1, 1], false).Should().Be("mono");
        ProgramAudioLayout.Delivered([null, null], false).Should().Be("stereo");
        ProgramAudioLayout.Delivered(Array.Empty<int?>(), false).Should().Be("stereo");
    }
}
