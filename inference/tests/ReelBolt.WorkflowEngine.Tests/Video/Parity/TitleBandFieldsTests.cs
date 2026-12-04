#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>The band title fields: absent they serialize as before; the compile's look maps to them; the validator bounds them.</summary>
public class TitleBandFieldsTests
{
    private static readonly VideoCompileStepConfig Config = new(1, new ExtractInputRef(ExtractInputSource.Previous), 1);

    [Fact]
    public void A_title_without_the_new_fields_serializes_byte_for_byte_as_before()
    {
        TitleClip plain = new(Guid.Parse("3c9a1e7b-0000-4000-8000-0000000000d1"), "T", 0, 10, "Hi", Box: new TitleBox());
        string json = JsonSerializer.Serialize<Item>(plain, EditTimelineJson.Options);
        json.Should().NotContain("band").And.NotContain("subtext").And.NotContain("fadeMs").And.NotContain("widthPct").And.NotContain("heightPct");
    }

    [Fact]
    public void A_band_title_round_trips()
    {
        TitleClip band = new(Guid.NewGuid(), "T", 0, 10, "Hi", Box: new TitleBox("#000000", 0.45, 0.02, 70, 20),
            Band: new TitleBand(0, 0.5, 1, 0.5, "bottom", 0.06), Subtext: "sub", FadeMs: 300);
        TitleClip back = (TitleClip)JsonSerializer.Deserialize<Item>(JsonSerializer.Serialize<Item>(band, EditTimelineJson.Options), EditTimelineJson.Options)!;
        back.Band.Should().Be(band.Band);
        back.Box.Should().Be(band.Box);
        (back.Subtext, back.FadeMs).Should().Be(("sub", 300));
    }

    [Fact]
    public void The_compiles_look_maps_colours_box_band_edge_size_and_fade()
    {
        ResolvedOverlay o = new("p1", "LowerThird", "Text", "Sub", 2000, "Strong", 1, 3, new VideoAnalysisRect(0, 0.6, 1, 0.4), "white", PlacementRegion: "LowerThird", Anchor: "Top");
        VideoCompileStepConfig c = Config with { OverlayFontColor = "yellow", OverlayBoxColor = "white@0.4", OverlayBoxWidthPct = 70, OverlayBoxHeightPct = 20, OverlayFadeMs = 450 };
        (string id, ReelBolt.Shared.Workflows.RunTimeline.AnchorTitleLook look) = Single(c, o);
        id.Should().Be("p1");
        look.Color.Should().Be("#FFFF00");
        look.Box.Should().Be(new TitleBox("#FFFFFF", 0.4, 0.02, 70, 20));
        look.Band.Edge.Should().Be("top", "the plan's anchor word wins over the region's own edge");
        look.Band.TextHeight.Should().Be(DrawtextFilterBuilder.ComputeFontSize(1080, 5, "Strong", null, c.ClampedMinOverlayCapHeightPct) / 1080.0);
        (look.Text, look.Subtext, look.FadeMs).Should().Be(("Text", "Sub", 450));
    }

    [Fact]
    public void No_box_is_an_undrawn_box_of_the_same_size_and_an_asset_overlay_has_no_look()
    {
        ResolvedOverlay o = new("p1", "Title", "Text", "", 2000, "Normal", 1, 3, new VideoAnalysisRect(0, 0, 1, 1), "white");
        Single(Config with { OverlayBoxColor = "none", OverlayBoxWidthPct = 50 }, o).Item2.Box.Should().Be(new TitleBox("#000000", 0, 0.02, 50, 16));
        GraphicsTranslator.TitleLooks([o with { RenderedAssetLocalPath = "/x.webm" }], Config, 1920, 1080).Should().BeEmpty();
    }

    private static (string, ReelBolt.Shared.Workflows.RunTimeline.AnchorTitleLook) Single(VideoCompileStepConfig c, ResolvedOverlay o)
    {
        var list = GraphicsTranslator.TitleLooks([o], c, 1920, 1080);
        list.Should().ContainSingle();
        return (list[0].PlacementId, list[0].Look);
    }

    [Theory]
    [InlineData(10, null, "box.widthPct")]
    [InlineData(null, 50, "box.heightPct")]
    public void The_validator_bounds_the_box_percentages(int? w, int? h, string path)
    {
        TitleClip t = new(Guid.NewGuid(), "T", 0, 10, "Hi", Box: new TitleBox(WidthPct: w, HeightPct: h), Band: new TitleBand(0, 0, 1, 1));
        Violations(t).Should().Contain(p => p.EndsWith(path));
    }

    [Fact]
    public void Subtext_and_fade_need_a_band()
    {
        Violations(new TitleClip(Guid.NewGuid(), "T", 0, 10, "Hi", Subtext: "x", FadeMs: 10)).Should().Contain(p => p.EndsWith("subtext")).And.Contain(p => p.EndsWith("fadeMs"));
        Violations(new TitleClip(Guid.NewGuid(), "T", 0, 10, "Hi", Band: new TitleBand(0.5, 0, 0.8, 1, "left"))).Should().Contain(p => p.EndsWith("band.w")).And.Contain(p => p.EndsWith("band.edge"));
    }

    private static TitleClip BandTitle(string text = "Hi", string? subtext = null, string? template = null, string? position = null, ClipTransform? transform = null) =>
        new(Guid.Parse("3c9a1e7b-0000-4000-8000-0000000000e1"), "T", 0, 30, text, Template: template, Position: position, Transform: transform,
            Box: new TitleBox(), Band: new TitleBand(0, 0.6, 1, 0.4, "bottom", 0.05), Subtext: subtext);

    [Fact]
    public void A_band_title_stores_no_template_position_or_transform_and_the_validator_names_each()
    {
        Violations(BandTitle()).Should().BeEmpty();
        Violations(BandTitle(template: "card", position: "topLeft", transform: new ClipTransform(PositionX: new Keyframed<double>(0.1))))
            .Should().Contain(p => p.EndsWith("template")).And.Contain(p => p.EndsWith("position")).And.Contain(p => p.EndsWith("transform"));
        new TitleClip(Guid.NewGuid(), "T", 0, 30, "Hi", Template: "card").Template.Should().Be("card", "a plain title still takes a template");
    }

    [Fact]
    public void A_band_title_whose_text_or_subtext_cleans_to_nothing_is_refused()
    {
        Violations(BandTitle(text: "\U0001F600\U0001F600")).Should().Contain(p => p.EndsWith(".text"));
        Violations(BandTitle(subtext: "\U0001F600")).Should().Contain(p => p.EndsWith("subtext"));
        Violations(BandTitle(text: "Fine", subtext: "Also fine")).Should().BeEmpty();
    }

    [Fact]
    public void Setting_a_template_on_a_band_title_makes_it_a_plain_title()
    {
        (EditTimeline doc, TitleClip band, _) = DocWith(BandTitle(subtext: "sub"));

        PrimitiveResult applied = new TimelinePrimitives().SetProperty(doc, band.Id.ToString(), "template", System.Text.Json.Nodes.JsonNode.Parse("\"card\""));

        applied.Applied.Should().BeTrue(applied.Refusal?.Message);
        TitleClip after = applied.Edit!.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().Single(t => t.Id == band.Id);
        after.Band.Should().BeNull();
        after.Subtext.Should().BeNull();
        after.FadeMs.Should().BeNull();
        after.Template.Should().Be("card");
    }

    [Fact]
    public void Setting_a_position_or_font_size_on_a_band_title_rewrites_its_band()
    {
        (EditTimeline doc, TitleClip band, _) = DocWith(BandTitle());

        TitleBand moved = Band(new TimelinePrimitives().SetProperty(doc, band.Id.ToString(), "position", System.Text.Json.Nodes.JsonNode.Parse("\"topCenter\"")), band.Id);
        moved.Y.Should().Be(0);
        moved.X.Should().Be(0, "the band is full width, so it cannot move sideways");

        TitleBand sized = Band(new TimelinePrimitives().SetProperty(doc, band.Id.ToString(), "fontSize", System.Text.Json.Nodes.JsonNode.Parse("108")), band.Id);
        sized.TextHeight.Should().Be(0.1);
    }

    [Fact]
    public void A_transform_that_rotates_makes_a_band_title_plain_and_one_that_moves_keeps_the_band()
    {
        (EditTimeline doc, TitleClip band, _) = DocWith(BandTitle());
        var primitives = new TimelinePrimitives();

        PrimitiveResult rotated = primitives.SetProperty(doc, band.Id.ToString(), "transform", System.Text.Json.Nodes.JsonNode.Parse("{\"rotation\":{\"value\":10,\"keys\":null}}"));
        rotated.Applied.Should().BeTrue(rotated.Refusal?.Message);
        TitleClip plainNow = rotated.Edit!.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().Single(t => t.Id == band.Id);
        plainNow.Band.Should().BeNull();
        plainNow.Transform.Should().NotBeNull();

        TitleBand moved = Band(primitives.SetProperty(doc, band.Id.ToString(), "transform", System.Text.Json.Nodes.JsonNode.Parse("{\"positionY\":{\"value\":-0.2,\"keys\":null}}")), band.Id);
        moved.Y.Should().BeApproximately(0.4, 1e-9);
    }

    [Fact]
    public void A_band_that_leaves_the_canvas_or_a_subtext_without_a_band_is_refused()
    {
        (EditTimeline doc, TitleClip band, TitleClip plain) = DocWith(BandTitle());
        var primitives = new TimelinePrimitives();

        primitives.SetProperty(doc, band.Id.ToString(), "band", System.Text.Json.Nodes.JsonNode.Parse("{\"x\":0.5,\"y\":0,\"w\":0.6,\"h\":0.3}")).Applied.Should().BeFalse();
        primitives.SetProperty(doc, plain.Id.ToString(), "subtext", System.Text.Json.Nodes.JsonNode.Parse("\"x\"")).Applied.Should().BeFalse();
    }

    [Fact]
    public void The_primitive_refuses_what_the_validator_refuses_on_a_band_title_by_name()
    {
        (EditTimeline doc, TitleClip band, _) = DocWith(BandTitle(subtext: "sub"));
        var primitives = new TimelinePrimitives();
        string id = band.Id.ToString();

        primitives.SetProperty(doc, id, "fadeMs", System.Text.Json.Nodes.JsonNode.Parse("6000")).Applied.Should().BeFalse();
        primitives.SetProperty(doc, id, "subtext", System.Text.Json.Nodes.JsonNode.Parse("\"\\ud83d\\ude00\"")).Applied.Should().BeFalse();
        primitives.SetProperty(doc, id, "band", System.Text.Json.Nodes.JsonNode.Parse("{\"x\":0,\"y\":0,\"w\":1,\"h\":0.4,\"edge\":null}")).Applied.Should().BeFalse();
        primitives.SetProperty(doc, id, "band", System.Text.Json.Nodes.JsonNode.Parse("{\"x\":\"0\",\"y\":0,\"w\":1,\"h\":0.4}")).Refusal!.Reason.Should().Be(PrimitiveRefusalReason.PropertyValueInvalid);
    }

    [Fact]
    public void A_band_edit_on_a_stored_band_that_is_out_of_range_is_a_named_refusal()
    {
        System.Text.Json.Nodes.JsonObject node = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(DocWith(BandTitle()).Doc, EditTimelineJson.Options))!.AsObject();
        node["tracks"]![0]!["items"]![0]!["band"]!["w"] = 3;
        EditTimeline broken = System.Text.Json.JsonSerializer.Deserialize<EditTimeline>(node.ToJsonString(), EditTimelineJson.Options)!;

        PrimitiveResult refused = new TimelinePrimitives().SetProperty(broken, BandTitle().Id.ToString(), "position", System.Text.Json.Nodes.JsonNode.Parse("\"topLeft\""));

        refused.Applied.Should().BeFalse();
        refused.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.PropertyValueInvalid);
    }

    private static TitleBand Band(PrimitiveResult result, Guid id)
    {
        result.Applied.Should().BeTrue(result.Refusal?.Message);
        return result.Edit!.Document.Tracks.SelectMany(t => t.Items).OfType<TitleClip>().Single(t => t.Id == id).Band!;
    }

    private static (EditTimeline Doc, TitleClip Band, TitleClip Plain) DocWith(TitleClip band)
    {
        EditTimelineSettings s = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        TitleClip plain = new(Guid.NewGuid(), "P", 40, 60, "Plain");
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "d", s, [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [band, plain])], [], null, null, null);
        return (doc, band, plain);
    }

    [Fact]
    public void Nesting_a_band_title_in_a_compound_clip_keeps_its_band_subtext_and_fade()
    {
        Guid seq = Guid.Parse("5a5a5a5a-0000-4000-8000-000000000005");
        TitleClip inner = new(Guid.Parse("3c9a1e7b-0000-4000-8000-0000000000e2"), "T", 60, 120, "Hi", Box: new TitleBox("#000000", 0.45, 0.02, 70, 20),
            Band: new TitleBand(0, 0.6, 1, 0.4, "bottom", 0.05), Subtext: "sub", FadeMs: 300);
        EditTimelineSettings s = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        EditSequence sequence = new(seq, "Intro", [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [inner])]);
        CompoundClip compound = new(Guid.NewGuid(), "Intro", 100, 160, seq, SourceIn: 30);
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "d", s, [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [compound])], [], null, null, null, [sequence], null);

        TitleClip flat = TimelineFlattener.Flatten(doc).Tracks.SelectMany(t => t.Items).OfType<TitleClip>().Should().ContainSingle().Subject;
        (flat.Band, flat.Subtext, flat.FadeMs).Should().Be((inner.Band, "sub", 300));
        flat.Box.Should().Be(inner.Box);
    }

    private static IEnumerable<string> Violations(TitleClip t)
    {
        EditTimelineSettings s = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);
        Track track = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [t]);
        EditTimeline doc = new(Guid.NewGuid(), Guid.NewGuid(), "d", s, [track], [], null, null, null);
        return EditTimelineValidator.Validate(doc, new EditTimelineValidationContext(doc.ProjectId, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid>(), new Dictionary<Guid, Guid>()))
            .Violations.Select(v => v.Path);
    }
}
