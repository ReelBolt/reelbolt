using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S13: glow/flash as timeline region effects mirror the compile's argv, and the fromId/toId window gates them like RegionEffectWindows.</summary>
public class TimelineRenderGlowWindowTests
{
    private static readonly Guid Analysis = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly EditTimelineSettings Settings = new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a|100", new MediaProbeResult(10, 30, 1, 320, 180, "h264", "aac", 48000)),
    };

    private static readonly Dictionary<SegmentationMaskRef, LocalSegmentationMask> Masks = new()
    {
        [new SegmentationMaskRef(Analysis, "g1")] = new LocalSegmentationMask("/tmp/g1.mkv", "aa"),
    };

    private static ShapeMask Seg() => new(ShapeMask.SegmentationKind, Invert: false, AnalysisStepResultId: Analysis, TrackIds: ["g1"], FeatherPx: 0);

    private static RegionClipEffect Fx(string word, string? from = null, string? to = null) => new(word, 1, Seg(), true, from, to);

    private static MediaClip Clip(params RegionClipEffect[] fx) =>
        new(Guid.Parse("11111111-1111-4111-8111-111111111111"), "clip", 0, 60, AssetA, 30, 1.0, true, null,
            null, null, null, false, false, 0, 0, null, null, RegionEffects: fx);

    private static EditTimeline Doc(params Item[] items) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "doc", Settings,
            [new Track(Guid.Parse("22222222-0000-4000-8000-000000000000"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, items)],
            [], null, null, null);

    private static ResolvedRenderTarget Target() =>
        TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);

    private static string Graph(EditTimeline doc)
    {
        RenderRegion region = SegmentPlanner.Plan(RegionEffectWindowResolver.Resolve(doc), null).Regions[0];
        RegionFilterGraphBuilder.RegionArgv argv = RegionFilterGraphBuilder.Build(region, Target(), Assets, "/s/r.mp4", "/f.ttf", n => $"/s/t{n}.txt", 2, segmentationMasks: Masks);
        return argv.Args[argv.Args.ToList().IndexOf("-filter_complex") + 1];
    }

    [Theory]
    [InlineData("glow", RegionEffect.Glow)]
    [InlineData("flash", RegionEffect.Flash)]
    public void Glow_and_flash_use_the_compiles_exact_effect_chain(string word, RegionEffect effect)
    {
        Graph(Doc(Clip(Fx(word)))).Should().Contain(RegionEffectFilterBuilder.BuildEffectChain("[l0rp]", "[l0re0mh]", "[l0re0o]", 0, effect, 320, 180, 1, "30/1", 2.0));
    }

    [Fact]
    public void A_window_between_two_items_gates_the_effect_like_the_compiles_overlay_enable()
    {
        Guid a = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
        Guid b = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000001");
        MediaClip from = new(a, "from", 15, 20, AssetA, Provenance: new Provenance(ProvenanceOrigin.Analyzed, OfferedId: "e1"));
        MediaClip to = new(b, "to", 45, 50, AssetA, Provenance: new Provenance(ProvenanceOrigin.Analyzed, OfferedId: "e2"));
        EditTimeline doc = Doc(Clip(Fx("glow", "e1", "e2")));
        doc = doc with { Tracks = [.. doc.Tracks, new Track(Guid.Parse("33333333-0000-4000-8000-000000000000"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [from, to])] };
        string graph = Graph(doc);
        RegionEffectWindow window = new(0.5, 1.5);
        graph.Should().Contain(window.Wrap("[l0rp]", "[l0re0o]", 0, (i, o) => RegionEffectFilterBuilder.BuildEffectChain(i, "[l0re0mh]", o, 0, RegionEffect.Glow, 320, 180, 1, "30/1", 2.0)));
    }

    [Fact]
    public void An_unplaceable_id_holds_the_effect_off()
    {
        string graph = Graph(Doc(Clip(Fx("glow", "nope", null))));
        graph.Should().Contain("enable='0'");
    }

    [Fact]
    public void Windows_enter_the_hash_and_an_unwindowed_effect_hashes_as_before()
    {
        string H(RegionClipEffect e)
        {
            RenderRegion r = SegmentPlanner.Plan(RegionEffectWindowResolver.Resolve(Doc(Clip(e))), null).Regions[0];
            return RegionRecipeHasher.Hash(r, Target(), Assets, "f", null, Masks);
        }

        H(Fx("glow", "nope")).Should().NotBe(H(Fx("glow")));
        H(Fx("glow")).Should().Be(H(Fx("glow")));
    }

    [Fact]
    public void An_unwindowed_effect_renders_without_a_gate_and_the_resolver_is_identity()
    {
        EditTimeline doc = Doc(Clip(Fx("glow")));
        RegionEffectWindowResolver.Resolve(doc).Should().BeSameAs(doc);
        Graph(doc).Should().NotContain("rew0").And.NotContain("enable=");
    }

    [Fact]
    public void An_opacity_less_generator_renders_and_hashes_exactly_as_before()
    {
        GeneratorClip bars = new(Guid.Parse("77777777-7777-4777-8777-777777777777"), "bars", 0, 30, "color", new Dictionary<string, object> { ["color"] = "#FF0000" });
        TransformFilterBuilder.BuildGenerator(bars, new TransformFilterBuilder.LayerContext(Target(), 0, 30))
            .Should().Be(TransformFilterBuilder.BuildGenerator(new TransformFilterBuilder.LayerContext(Target(), 0, 30)));
    }

    [Fact]
    public void A_marker_without_a_name_is_skipped_not_a_crash()
    {
        EditTimeline doc = Doc(Clip(Fx("glow", "e1")));
        doc = doc with { Markers = [new Marker(Guid.NewGuid(), 10, null!, null, null, null), new Marker(Guid.NewGuid(), 20, "", null, null, null), new Marker(Guid.NewGuid(), 30, "e1", null, null, null)] };
        Action resolve = () => RegionEffectWindowResolver.Resolve(doc);
        resolve.Should().NotThrow();
        ((MediaClip)RegionEffectWindowResolver.Resolve(doc).Tracks[0].Items[0]).RegionEffects![0].FromId.Should().Be("frame:30");
    }

    [Fact]
    public void A_windowed_effect_is_enabled_only_between_its_two_event_instants_and_an_unwindowed_one_always()
    {
        MediaClip from = new(Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002"), "from", 15, 20, AssetA, Provenance: new Provenance(ProvenanceOrigin.Analyzed, OfferedId: "e1"));
        MediaClip to = new(Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002"), "to", 45, 50, AssetA, Provenance: new Provenance(ProvenanceOrigin.Analyzed, OfferedId: "e2"));
        EditTimeline doc = Doc(Clip(Fx("glow", "e1", "e2"), Fx("blur")));
        doc = doc with { Tracks = [.. doc.Tracks, new Track(Guid.Parse("33333333-0000-4000-8000-000000000002"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [from, to])] };

        string graph = Graph(doc);
        // 15 frames = 0.5 s and 45 frames = 1.5 s at 30 fps, with the compile's 0.001 s early-open gate.
        graph.Should().Contain("overlay=x=0:y=0:format=yuv420:enable='gte(t,0.499)*lt(t,1.499)'");
        graph.Split("enable='gte(t,").Length.Should().Be(2, "only the windowed effect is gated; the plain one has no enable at all");
    }
}
