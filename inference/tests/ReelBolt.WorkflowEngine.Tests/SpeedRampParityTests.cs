using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S13: ramps keep every later item on its frame (as the render plan does), old documents hash as before, a flash renders as a tinted generator.</summary>
public class SpeedRampParityTests
{
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    private static ResolvedRenderTarget Target() =>
        TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);

    private static Track Track(TrackKind kind, string n, params Item[] items) =>
        new(Guid.Parse($"{n}{n}{n}{n}{n}{n}{n}{n}-0000-4000-8000-000000000000"), kind, n, null, 64, false, true, false, false, null, items);

    private static EditTimeline Doc(params Track[] tracks) => new(Guid.NewGuid(), Guid.NewGuid(), "d", Settings, tracks, [], null, null);

    private static MediaClip Clip(string id, long a, long b, SpeedRamp? ramp = null) =>
        new(Guid.Parse($"{id}{id}{id}{id}{id}{id}{id}{id}-{id}{id}{id}{id}-4{id}{id}{id}-8{id}{id}{id}-{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}{id}"), "c" + id, a, b, AssetA, SpeedRamp: ramp);

    [Fact]
    public void A_ramp_ripples_captions_sfx_overlays_and_music_through_the_same_mapping_as_the_compile()
    {
        Caption caption = new(Guid.NewGuid(), "cap", 200, 230, "hello", "en");
        MediaClip sfx = Clip("3", 210, 240);
        MediaClip overlay = Clip("4", 100, 160);
        MediaClip music = Clip("5", 0, 300);
        EditTimeline doc = Doc(
            Track(TrackKind.Video, "1", Clip("1", 0, 300)),
            Track(TrackKind.Video, "2", overlay),
            Track(TrackKind.Video, "6", caption),
            Track(TrackKind.Audio, "7", sfx),
            Track(TrackKind.Audio, "8", music));

        // A slow-mo window of 1 s at the 3 s mark of a 10 s program, exactly as SpeedRampPlanner places it.
        SpeedRampRequest request = new("e1", SpeedRampKind.SlowMo, SpeedRampStrength.Normal, SpeedRampSpan.Medium);
        List<RampWindow> windows = SpeedRampPlanner.Windows(request, 3.0, 10.0);
        RampTimeline timeline = RampTimeline.Build(10.0, windows);
        EditTimeline rippled = RampRipple.Apply(doc, timeline);

        long Map(long frame) => (long)Math.Round(timeline.MapToOutput(frame / 30.0) * 30);
        Item Find(string name) => rippled.Tracks.SelectMany(t => t.Items).First(i => i.Name == name);

        Find("cap").RecordIn.Should().Be(230, "after the window: shifted by the 30 frames the ramp adds");
        Find("cap").RecordOut.Should().Be(260);
        Find("c3").RecordIn.Should().Be(240);
        List<Item> overlayPieces = rippled.Tracks.SelectMany(t => t.Items).Where(i => i.Name == "c4").ToList();
        overlayPieces.Min(i => i.RecordIn).Should().Be(Map(100), "an overlay that starts inside the window maps through it");
        overlayPieces.Max(i => i.RecordOut).Should().Be(Map(160));
        // Music across the window is cut into rate pieces that tile the retimed program.
        List<MediaClip> bed = rippled.Tracks.Single(t => t.Name == "8").Items.Cast<MediaClip>().ToList();
        bed.Select(c => (c.RecordIn, c.RecordOut)).Should().Equal((0L, 90L), (90L, 150L), (150L, 330L));
        bed.Select(c => c.PlaybackRate).Should().Equal(1.0, 0.5, 1.0);

        // The planner and the expander then see the shifted frames.
        RenderPlan plan = SegmentPlanner.Plan(SpeedRampExpander.Expand(rippled), null);
        plan.RangeEndFrame.Should().Be(330);
        plan.AudioClips.Where(a => a.Clip.Name == "c3").Should().ContainSingle().Which.StartFrame.Should().Be(240);
    }

    [Fact]
    public void Old_documents_hash_identically_through_the_expander()
    {
        EditTimeline doc = Doc(Track(TrackKind.Video, "1", Clip("1", 0, 60), Clip("2", 60, 90)));
        string[] direct = SegmentPlanner.Plan(doc, null).Regions.Select(r => RegionRecipeHasher.Hash(r, Target(), Assets, "f")).ToArray();
        string[] viaExpander = SegmentPlanner.Plan(SpeedRampExpander.Expand(doc), null).Regions.Select(r => RegionRecipeHasher.Hash(r, Target(), Assets, "f")).ToArray();
        viaExpander.Should().Equal(direct);
    }

    [Fact]
    public void A_flash_is_a_colour_generator_whose_opacity_keys_become_alpha_and_changes_the_hash()
    {
        Guid id = Guid.Parse("77777777-7777-4777-8777-777777777777");
        Dictionary<string, object> cfg = new() { ["color"] = "#FFFFFF" };
        GeneratorClip Flash(Keyframed<double>? op) => new(id, "flash", 0, 6, "color", cfg, true, null, op);
        Keyframed<double> keys = new(0, [new Keyframe<double>(0, 0.8, InterpKind.Linear), new Keyframe<double>(6, 0, InterpKind.Linear)]);

        RenderRegion Region(GeneratorClip g) => SegmentPlanner.Plan(Doc(Track(TrackKind.Video, "1", Clip("1", 0, 30)), Track(TrackKind.Video, "2", g)), null).Regions[0];
        RenderRegion with = Region(Flash(keys));
        RenderRegion without = Region(Flash(null));

        string graph = string.Join(" ", RegionFilterGraphBuilder.Build(with, Target(), Assets, "/s/r.mp4", "/f.ttf", n => $"/s/t{n}.txt", 2).Args);
        graph.Should().Contain("color=c=#FFFFFF").And.Contain("geq=").And.Contain("alpha(X,Y)*clip(");
        string plain = string.Join(" ", RegionFilterGraphBuilder.Build(without, Target(), Assets, "/s/r.mp4", "/f.ttf", n => $"/s/t{n}.txt", 2).Args);
        plain.Should().NotContain("geq=");
        RegionRecipeHasher.Hash(with, Target(), Assets, "f").Should().NotBe(RegionRecipeHasher.Hash(without, Target(), Assets, "f"));
    }
}
