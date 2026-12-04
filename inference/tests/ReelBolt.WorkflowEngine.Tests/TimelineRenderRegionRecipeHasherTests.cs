#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>#1725: the region cache key names the caption font FILE (path, size, mtime), not its name, and the post-clamp rate and effect amount.</summary>
public sealed class TimelineRenderRegionRecipeHasherTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);

    private readonly string _work = Path.Combine(Path.GetTempPath(), "tl-hash-" + Guid.NewGuid().ToString("N"));

    public TimelineRenderRegionRecipeHasherTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static EditTimelineSettings Settings => new(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static ResolvedRenderTarget Target =>
        TimelineRenderPresets.Resolve(new TimelineRenderStepConfig(Guid.NewGuid(), Preset: TimelineRenderPreset.Master), Settings);

    private static readonly Dictionary<AssetRef, LocalAsset> Assets = new()
    {
        [AssetA] = new LocalAsset("/tmp/a.mp4", "a", new MediaProbeResult(2, 30, 1, 320, 180, "h264", null, null)),
    };

    private static MediaClip Clip(double rate = 1.0, IReadOnlyList<ClipEffect>? effects = null) =>
        new(Guid.NewGuid(), "c", 0, 30, AssetA, 0, PlaybackRate: rate, Effects: effects);

    private static Caption Cap(string? font) =>
        new(Guid.NewGuid(), "cap", 0, 30, "Hi", "en", true, null, Font: font);

    private static EditTimeline Doc(params Item[] items) =>
        new(Guid.NewGuid(), ProjectId, "doc", Settings,
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, items)], [], null, null);

    private static string Hash(EditTimeline doc, string? fontsDir = null) =>
        RegionRecipeHasher.Hash(SegmentPlanner.Plan(doc, null).Regions[0], Target, Assets, "f", captionFontsDir: fontsDir);

    [Fact]
    public void A_font_swap_under_the_same_name_changes_the_region_key()
    {
        string fontsDir = Path.Combine(_work, "fonts");
        Directory.CreateDirectory(fontsDir);
        string fontFile = Path.Combine(fontsDir, "Montserrat-Bold.ttf");
        File.WriteAllBytes(fontFile, [0x00, 0x01, 0x02, 0x03]);
        EditTimeline doc = Doc(Clip(), Cap("Montserrat"));
        string first = Hash(doc, fontsDir);

        File.WriteAllBytes(fontFile, [0x10, 0x11, 0x12, 0x13, 0x14, 0x15]);
        File.SetLastWriteTimeUtc(fontFile, File.GetLastWriteTimeUtc(fontFile).AddMinutes(5));
        string second = Hash(doc, fontsDir);

        second.Should().NotBe(first, "the region key hashes the font file's identity, so a swapped font is a cache miss");
    }

    [Fact]
    public void A_named_caption_font_without_a_bundled_file_still_keys_by_its_name()
    {
        EditTimeline named = Doc(Clip(), Cap("Montserrat"));
        EditTimeline unnamed = Doc(Clip(), Cap(null));

        Hash(named, Path.Combine(_work, "absent")).Should().NotBe(Hash(unnamed),
            "a named font whose bundled file is absent renders with the host font but stays distinguishable by name");
    }

    [Fact]
    public void A_low_rate_that_clamps_to_the_floor_keys_the_same_as_another()
    {
        Hash(Doc(Clip(0.01))).Should().Be(Hash(Doc(Clip(0.05))), "both clamp to the same playback rate");
    }

    [Fact]
    public void A_high_rate_that_clamps_to_the_ceiling_keys_the_same_as_another()
    {
        Hash(Doc(Clip(20))).Should().Be(Hash(Doc(Clip(50))), "both clamp to the same playback rate");
    }

    [Fact]
    public void An_effect_amount_that_clamps_to_the_same_value_keys_the_same()
    {
        Hash(Doc(Clip(effects: [new ClipEffect("blur", 3.0)])))
            .Should().Be(Hash(Doc(Clip(effects: [new ClipEffect("blur", 5.0)]))), "both clamp to MaxBlurAmount");
        Hash(Doc(Clip(effects: [new ClipEffect("sharpen", 2.0)])))
            .Should().Be(Hash(Doc(Clip(effects: [new ClipEffect("sharpen", 9.0)]))), "both clamp to 1");
    }

    [Fact]
    public void Different_clamped_amounts_still_key_differently()
    {
        Hash(Doc(Clip(effects: [new ClipEffect("blur", 1.0)])))
            .Should().NotBe(Hash(Doc(Clip(effects: [new ClipEffect("blur", 2.0)]))));
    }

    [Fact]
    public void The_renderer_version_is_bumped_for_the_font_file_identity()
    {
        RendererVersionPin.AssertAtLeast(20);
    }
}
