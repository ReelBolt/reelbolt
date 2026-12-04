using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class SpeedRampExpanderTests
{
    private static readonly AssetRef Asset = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly Guid ClipId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static MediaClip Ramped(long recordIn, long recordOut, SpeedRamp ramp, bool reverse = false, long fadeOut = 0) =>
        new(ClipId, "ramped", recordIn, recordOut, Asset, 100, (ramp.FromRate + ramp.ToRate) / 2, true, null, null, null, null, reverse, false, 0, fadeOut, SpeedRamp: ramp);

    private static EditTimeline Doc(params Item[] items) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "d", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, items)], [], null, null);

    private static List<MediaClip> Clips(EditTimeline d) => d.Tracks[0].Items.OfType<MediaClip>().ToList();

    [Fact]
    public void Document_without_ramp_is_returned_unchanged()
    {
        EditTimeline doc = Doc(new MediaClip(ClipId, "c", 0, 30, Asset));
        SpeedRampExpander.Expand(doc).Should().BeSameAs(doc);
    }

    [Fact]
    public void Linear_ramp_blades_into_contiguous_pieces_with_rising_rates_and_continuous_source()
    {
        EditTimeline doc = Doc(Ramped(10, 90, new SpeedRamp(1, 4)), new MediaClip(Guid.NewGuid(), "after", 90, 120, Asset));
        List<MediaClip> clips = Clips(SpeedRampExpander.Expand(doc));

        clips.Count.Should().BeGreaterThan(2);
        clips[0].RecordIn.Should().Be(10);
        clips[^2].RecordOut.Should().Be(90);
        for (int i = 1; i < clips.Count - 1; i++)
        {
            clips[i].RecordIn.Should().Be(clips[i - 1].RecordOut);
            clips[i].PlaybackRate.Should().BeGreaterThan(clips[i - 1].PlaybackRate);
            // The next piece reads where the previous one stopped (within a rounded frame).
            double stop = clips[i - 1].SourceIn + (clips[i - 1].RecordOut - clips[i - 1].RecordIn) * clips[i - 1].PlaybackRate;
            Math.Abs(clips[i].SourceIn - stop).Should().BeLessThanOrEqualTo(1.0);
        }

        // Total source consumed is the integral of a linear 1..4 ramp: 80 frames * mean 2.5 = 200.
        double consumed = clips.Take(clips.Count - 1).Sum(c => (c.RecordOut - c.RecordIn) * c.PlaybackRate);
        consumed.Should().BeApproximately(200, 0.5);
        clips[^1].RecordIn.Should().Be(90, "everything after the ramp rides along untouched");
        clips.All(c => c.SpeedRamp is null || c.Name == "after").Should().BeTrue();
    }

    [Fact]
    public void Constant_ramp_is_one_piece_and_fade_out_lands_on_the_last_piece()
    {
        List<MediaClip> flat = Clips(SpeedRampExpander.Expand(Doc(Ramped(0, 60, new SpeedRamp(2, 2)))));
        flat.Should().ContainSingle().Which.PlaybackRate.Should().Be(2);

        List<MediaClip> faded = Clips(SpeedRampExpander.Expand(Doc(Ramped(0, 60, new SpeedRamp(1, 2), fadeOut: 6))));
        faded[^1].FadeOutFrames.Should().Be(6);
        faded.Take(faded.Count - 1).All(c => c.FadeOutFrames == 0).Should().BeTrue();
    }

    [Fact]
    public void Reversed_ramp_reads_back_from_the_end_and_ids_are_deterministic()
    {
        EditTimeline doc = Doc(Ramped(0, 60, new SpeedRamp(1, 3), reverse: true));
        List<MediaClip> a = Clips(SpeedRampExpander.Expand(doc));
        List<MediaClip> b = Clips(SpeedRampExpander.Expand(doc));
        a.Select(c => c.Id).Should().Equal(b.Select(c => c.Id));
        a.Select(c => c.Id).Distinct().Count().Should().Be(a.Count);
        // Reversed: the first output piece reads the highest source, the last the lowest (sourceIn).
        a[0].SourceIn.Should().BeGreaterThan(a[^1].SourceIn);
        a[^1].SourceIn.Should().Be(100);
    }

    [Fact]
    public void A_short_clip_with_a_long_fade_in_still_blades_without_overlapping_pieces()
    {
        MediaClip clip = new(ClipId, "short", 0, 16, Asset, 100, 2.0, true, null, null, null, null, false, false, 11, 0, SpeedRamp: new SpeedRamp(1, 3));
        List<MediaClip> pieces = Clips(SpeedRampExpander.Expand(Doc(clip)));

        pieces.Should().HaveCountGreaterThan(1);
        pieces[0].FadeInFrames.Should().Be(11);
        pieces.Zip(pieces.Skip(1)).All(p => p.First.RecordOut == p.Second.RecordIn && p.First.RecordOut > p.First.RecordIn).Should().BeTrue();
        pieces[^1].RecordOut.Should().Be(16);
    }

    [Fact]
    public void Rates_are_clamped_to_the_renderers_range_before_the_source_position_accumulates()
    {
        List<MediaClip> pieces = Clips(SpeedRampExpander.Expand(Doc(Ramped(0, 60, new SpeedRamp(16, 16.0001)))));
        pieces.All(c => c.PlaybackRate <= RegionFilterGraphBuilder.MaxPlaybackRate + 1e-9).Should().BeTrue();
        // The second piece starts exactly where the first piece's CLAMPED rate stops reading.
        double stop = pieces[0].SourceIn + (pieces[0].RecordOut - pieces[0].RecordIn) * pieces[0].PlaybackRate;
        Math.Abs(pieces[1].SourceIn - stop).Should().BeLessThanOrEqualTo(1.0);
    }

    [Fact]
    public void A_set_playback_rate_is_the_mean_the_curve_is_scaled_to()
    {
        MediaClip clip = new(ClipId, "mean", 0, 60, Asset, 0, 3.0, true, null, null, null, null, false, false, 0, 0, SpeedRamp: new SpeedRamp(1, 3));
        List<MediaClip> pieces = Clips(SpeedRampExpander.Expand(Doc(clip)));
        pieces.Sum(c => (c.RecordOut - c.RecordIn) * c.PlaybackRate).Should().BeApproximately(180, 1.0, "60 frames at a mean rate of 3");
    }

    [Fact]
    public void Pieces_keep_every_other_property_of_the_clip_including_purpose_and_overlay()
    {
        MediaClip clip = new(ClipId, "full", 0, 60, Asset, 100, 2.0, true, null, null, null, null, false, false, 0, 0,
            SpeedRamp: new SpeedRamp(1, 3), Border: new ClipBorder(0.01), Purpose: "hero", Overlay: new MediaOverlay("card", "topLeft", 0.25, 0.9, "mute"));
        List<MediaClip> pieces = Clips(SpeedRampExpander.Expand(Doc(clip)));

        string[] varies = [nameof(MediaClip.Id), nameof(MediaClip.RecordIn), nameof(MediaClip.RecordOut), nameof(MediaClip.SourceIn), nameof(MediaClip.PlaybackRate),
            nameof(MediaClip.FadeInFrames), nameof(MediaClip.FadeOutFrames), nameof(MediaClip.SpeedRamp)];
        foreach (System.Reflection.PropertyInfo prop in typeof(MediaClip).GetProperties().Where(p => p.GetIndexParameters().Length == 0 && !varies.Contains(p.Name) && p.Name != "EqualityContract"))
        {
            foreach (MediaClip piece in pieces)
                prop.GetValue(piece).Should().BeEquivalentTo(prop.GetValue(clip), $"property {prop.Name} must survive the blade");
        }
    }

    [Fact]
    public void Whips_stay_only_on_the_pieces_that_keep_the_original_edges()
    {
        MediaClip clip = new(ClipId, "ramped", 0, 60, Asset, 100, 2.5, true, null, null, null, null, false, false, 0, 0,
            SpeedRamp: new SpeedRamp(1, 4),
            Whips:
            [
                new ClipWhip(ClipWhip.SideIn, 5, -0.5, -0.1, 14, ClipWhip.EasingLinear),
                new ClipWhip(ClipWhip.SideOut, 5, 0.1, 0.5, 14, ClipWhip.EasingLinear)
            ]);
        List<MediaClip> pieces = Clips(SpeedRampExpander.Expand(Doc(clip)));

        pieces.Count.Should().BeGreaterThan(2);
        pieces[0].Whips.Should().ContainSingle().Which.Side.Should().Be(ClipWhip.SideIn);
        pieces[^1].Whips.Should().ContainSingle().Which.Side.Should().Be(ClipWhip.SideOut);
        pieces.Skip(1).Take(pieces.Count - 2).Should().OnlyContain(p => p.Whips == null,
            "a ramp's new interior cut is not the compile's cut and must not carry a whip");
    }

    [Fact]
    public void Renderer_version_names_this_slice()
    {
        RegionRecipeHasher.RendererVersion.Should().MatchRegex(@"^timeline-render-region-v\d+$");
        int.Parse(RegionRecipeHasher.RendererVersion[(RegionRecipeHasher.RendererVersion.LastIndexOf('v') + 1)..]).Should().BeGreaterThanOrEqualTo(9, "S13 owns v9; later slices only move it up");
    }
}
