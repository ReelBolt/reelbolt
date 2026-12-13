using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Interchange;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Editing;

/// <summary>C2: the parity fields (intent, annotations, speed ramp, border, title box, flash/tint opacity, insert surface, dense keys, duck, program) round-trip, flatten, export to OTIO and validate; an old document stays byte-identical.</summary>
public class EditTimelineParityFieldsTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly AssetRef AssetA = new(AssetRefKind.ProjectFile, Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), null);
    private static readonly ItemIntent Intent = new("ramp", "e7", "ramp on e7");

    private static EditTimelineValidationContext Context() =>
        new(ProjectId, new Dictionary<AssetRef, long>(), new Dictionary<Guid, Guid> { [AssetA.ProjectFileId!.Value] = ProjectId }, new Dictionary<Guid, Guid>());

    private static QuadCorners Quad() => new(new QuadPoint(.1, .1), new QuadPoint(.9, .1), new QuadPoint(.9, .9), new QuadPoint(.1, .9));

    private static Keyframed<QuadCorners> QuadKeys(int n) => new(Quad(), Enumerable.Range(0, n).Select(i => new Keyframe<QuadCorners>(i, Quad(), InterpKind.Linear)).ToList());

    private static MediaClip Media() =>
        new(Guid.NewGuid(), "clip", 0, 100, AssetA, PlaybackRate: 0.625, SpeedRamp: new SpeedRamp(1, 0.25, "easeInOut"), Border: new ClipBorder(0.01, "#FFFFFF", 0.02), Purpose: "cutaway", Overlay: new MediaOverlay("pictureInPicture")) { Intent = Intent };

    private static EditTimeline Full(IReadOnlyList<Track>? tracks = null, IReadOnlyList<EditAnnotation>? annotations = null) => new(
        Guid.NewGuid(), ProjectId, "parity",
        new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0, new ProgramIntent("streaming", "dissolve", "duckDialogue", "deep", "fast", 12, "crossfade", new ProgramGrade("warm", "subtle", "lifted", "softened"))),
        tracks ??
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
            [
                Media(),
                new TitleClip(Guid.NewGuid(), "t", 100, 200, "Hi", Box: new TitleBox(), SizePolicy: "fitWidth", LegibilityFloor: 0.04) { Intent = new ItemIntent("title") },
                new GeneratorClip(Guid.NewGuid(), "flash", 200, 210, "flash", Opacity: new Keyframed<double>(1, [new Keyframe<double>(0, 1, InterpKind.Linear), new Keyframe<double>(8, 0, InterpKind.EaseOutQuad)])),
                new InsertClip(Guid.NewGuid(), "ins", 210, 300, AssetA, QuadKeys(100), Surface: new InsertSurface("mesh", 2, 2, [new QuadPoint(0, 0), new QuadPoint(1, 0), new QuadPoint(0, 1), new QuadPoint(1, 1)]), Reflections: new InsertReflections(0.3, 0.2), Plates: [new InsertPlate(AssetA, QuadKeys(2))]),
                new Transition(Guid.NewGuid(), "x", 300, 310, "dissolve", AudioRamp: "crossfade"),
            ],
            Duck: new Keyframed<double>(0, [new Keyframe<double>(0, -12, InterpKind.Linear)])),
        ],
        [],
        annotations: annotations ?? [new EditAnnotation(Guid.NewGuid(), "removed", new AnnotationAnchor("s3", 0, 10, 50), "filler", "editor")]);

    [Fact]
    public void An_insert_matte_plate_dominance_is_validated_in_its_measured_range()
    {
        Track Of(Item item) => new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [item]);
        InsertClip Insert(int? dominance) => new(Guid.NewGuid(), "i", 0, 10, AssetA, QuadKeys(2), Matte: new ChromaKeyer("#00FF00", 0.3, 0, 0, dominance));

        EditTimelineValidator.Validate(Full([Of(Insert(200))]), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Full([Of(Insert(null))]), Context()).Violations.Should().BeEmpty();
        foreach (int bad in new[] { -1, 256 })
        {
            EditTimelineValidator.Validate(Full([Of(Insert(bad))]), Context()).Violations
                .Should().Contain(v => v.Path == "tracks[0].items[0].matte.plateDominance", bad.ToString());
        }
    }

    [Fact]
    public void A_keyer_without_plate_dominance_writes_no_member_and_one_with_it_writes_the_value()
    {
        string absent = JsonSerializer.Serialize(new ChromaKeyer("#00FF00", 0.3, 0, 0), EditTimelineJson.Options);
        absent.Should().NotContain("plateDominance");
        string present = JsonSerializer.Serialize(new ChromaKeyer("#00FF00", 0.3, 0.1, 0, 200), EditTimelineJson.Options);
        present.Should().Contain("\"plateDominance\":200");
    }

    [Fact]
    public void The_schema_declares_the_insert_matte_plate_dominance_range()
    {
        string schema = File.ReadAllText(Path.Combine(SchemaRoot(), "EditTimeline.schema.json"));
        using JsonDocument doc = JsonDocument.Parse(schema);
        JsonElement dominance = doc.RootElement.GetProperty("$defs").GetProperty("ChromaKeyer").GetProperty("properties").GetProperty("plateDominance");
        dominance.GetProperty("type").GetString().Should().Be("integer");
        dominance.GetProperty("minimum").GetInt32().Should().Be(0);
        dominance.GetProperty("maximum").GetInt32().Should().Be(255);
    }

    private static string SchemaRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "inference", "src", "ReelBolt.Engine.Core", "Editing"))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir!, "inference", "src", "ReelBolt.Engine.Core", "Editing");
    }

    [Fact]
    public void Every_parity_field_is_valid_and_round_trips_through_json()
    {
        EditTimeline doc = Full();
        EditTimelineValidator.Validate(doc, Context()).Violations.Should().BeEmpty();

        string json = JsonSerializer.Serialize(doc, EditTimelineJson.Options);
        EditTimeline back = JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options)!;
        JsonSerializer.Serialize(back, EditTimelineJson.Options).Should().Be(json);
        back.Annotations.Should().HaveCount(1);
        back.Settings.Program!.Loudness.Should().Be("streaming");
        ((MediaClip)back.Tracks[0].Items[0]).SpeedRamp!.ToRate.Should().Be(0.25);
        ((MediaClip)back.Tracks[0].Items[0]).Overlay!.Form.Should().Be("pictureInPicture");
        ((InsertClip)back.Tracks[0].Items[3]).Plates.Should().HaveCount(1);
        ((Transition)back.Tracks[0].Items[4]).AudioRamp.Should().Be("crossfade");
        back.Settings.Program!.DuckDepth.Should().Be("deep");
        back.Settings.Program.Grade!.Look.Should().Be("warm");
        back.Tracks[0].Items[0].Intent!.AnchorId.Should().Be("e7");
        back.Tracks[0].Duck!.Keys.Should().HaveCount(1);
    }

    [Fact]
    public void A_document_without_the_fields_serialises_without_their_keys()
    {
        EditTimeline old = new(Guid.NewGuid(), ProjectId, "old",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "c", 0, 10, AssetA), new TitleClip(Guid.NewGuid(), "t", 10, 20, "x"), new GeneratorClip(Guid.NewGuid(), "g", 20, 30, "color"), new InsertClip(Guid.NewGuid(), "i", 30, 40)])],
            []);
        string json = JsonSerializer.Serialize(old, EditTimelineJson.Options);
        foreach (string key in new[] { "intent", "speedRamp", "border", "box", "sizePolicy", "legibilityFloor", "opacity\":", "purpose", "overlay", "plates", "audioRamp", "voiceOverMode", "surface", "reflections", "duck", "annotations", "program" })
        {
            json.Should().NotContain("\"" + key.TrimEnd(':', '"') + "\"", key);
        }
    }

    [Fact]
    public void Otio_export_restores_every_parity_field()
    {
        EditTimeline doc = Full();
        using JsonDocument parsed = JsonDocument.Parse(TimelineInterchange.WriteOtio(doc));
        TimelineInterchange.OtioImportResult restored = TimelineInterchange.ReadOtio(parsed.RootElement, ProjectId, Guid.NewGuid(), "r", u => TimelineInterchange.TryParseAssetUrl(u));
        restored.Succeeded.Should().BeTrue(string.Join("; ", restored.Errors));
        EditTimeline back = restored.Document!;
        back.Annotations.Should().HaveCount(1);
        back.Settings.Program!.Transition.Should().Be("dissolve");
        back.Tracks[0].Duck.Should().NotBeNull();
        ((InsertClip)back.Tracks[0].Items[3]).Surface!.Kind.Should().Be("mesh");
        ((MediaClip)back.Tracks[0].Items[0]).Border!.Width.Should().Be(0.01);
    }

    [Fact]
    public void The_flattener_carries_the_fields_through_a_compound_clip()
    {
        Guid seq = Guid.NewGuid();
        Track inner = new(Guid.NewGuid(), TrackKind.Video, "in", null, 64, false, true, false, false, null, Full().Tracks[0].Items.Select(i => i).ToList());
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "c",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [new CompoundClip(Guid.NewGuid(), "cc", 0, 300, seq)])],
            [], sequences: [new EditSequence(seq, "s", [inner])]);
        List<Item> flat = TimelineFlattener.Flatten(doc).Tracks.SelectMany(t => t.Items).ToList();
        ((MediaClip)flat.Single(i => i is MediaClip)).SpeedRamp.Should().NotBeNull();
        flat.OfType<MediaClip>().Single().Border.Should().NotBeNull();
        flat.OfType<MediaClip>().Single().Intent!.Kind.Should().Be("ramp");
        flat.OfType<TitleClip>().Single().Box.Should().NotBeNull();
        flat.OfType<TitleClip>().Single().SizePolicy.Should().Be("fitWidth");
        flat.OfType<GeneratorClip>().Single().Opacity!.Keys.Should().HaveCount(2);
        flat.OfType<InsertClip>().Single().Surface!.Columns.Should().Be(2);
        flat.OfType<InsertClip>().Single().Reflections.Should().NotBeNull();
    }

    [Fact]
    public void The_flattener_shifts_keys_by_the_compound_offset()
    {
        Guid seq = Guid.NewGuid();
        QuadCorners q = Quad();
        Track inner = new(Guid.NewGuid(), TrackKind.Video, "in", null, 64, false, true, false, false, null,
        [
            new GeneratorClip(Guid.NewGuid(), "flash", 0, 20, "flash", Opacity: new Keyframed<double>(1, [new Keyframe<double>(0, 1, InterpKind.Linear), new Keyframe<double>(8, 0, InterpKind.Linear)])),
            new InsertClip(Guid.NewGuid(), "ins", 20, 40, Plates: [new InsertPlate(null, new Keyframed<QuadCorners>(q, [new Keyframe<QuadCorners>(20, q, InterpKind.Linear), new Keyframe<QuadCorners>(25, q, InterpKind.Linear)]))]),
        ]);
        EditTimeline doc = new(Guid.NewGuid(), ProjectId, "c",
            new EditTimelineSettings(320, 180, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [new CompoundClip(Guid.NewGuid(), "cc", 100, 140, seq)])],
            [], sequences: [new EditSequence(seq, "s", [inner])]);
        List<Item> flat = TimelineFlattener.Flatten(doc).Tracks.SelectMany(t => t.Items).ToList();
        flat.OfType<GeneratorClip>().Single().Opacity!.Keys!.Select(k => k.Frame).Should().Equal(100, 108);
        flat.OfType<InsertClip>().Single().Plates![0].Quad!.Keys!.Select(k => k.Frame).Should().Equal(120, 125);
    }

    [Fact]
    public void The_insert_quad_cap_stays_256_and_only_plate_quads_and_duck_keys_go_to_4096()
    {
        Track Of(Item item) => new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [item]);
        static InsertClip WithPlate(Keyframed<QuadCorners>? quad) => new(Guid.NewGuid(), "i", 0, 10, AssetA, Plates: [new InsertPlate(AssetA, quad)]);
        EditTimelineValidator.Validate(Full([Of(new InsertClip(Guid.NewGuid(), "i", 0, 10, AssetA, QuadKeys(256)))]), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Full([Of(new InsertClip(Guid.NewGuid(), "i", 0, 10, AssetA, QuadKeys(257)))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].quad.keys");
        EditTimelineValidator.Validate(Full([Of(WithPlate(QuadKeys(4096)))]), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Full([Of(WithPlate(QuadKeys(4097)))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys");
        EditTimelineValidator.Validate(Full([Of(WithPlate(null))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys");
        EditTimelineValidator.Validate(Full([Of(WithPlate(new Keyframed<QuadCorners>(Quad(), [])))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys");
        Keyframed<QuadCorners> outOfOrder = new(Quad(), [new Keyframe<QuadCorners>(5, Quad(), InterpKind.Linear), new Keyframe<QuadCorners>(5, Quad(), InterpKind.Linear)]);
        EditTimelineValidator.Validate(Full([Of(WithPlate(outOfOrder))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys[1].frame");
        QuadCorners wild = new(new QuadPoint(9, 0), Quad().TopRight, Quad().BottomRight, Quad().BottomLeft);
        EditTimelineValidator.Validate(Full([Of(WithPlate(new Keyframed<QuadCorners>(Quad(), [new Keyframe<QuadCorners>(0, wild, InterpKind.Linear)])))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys[0].value");
        Keyframed<double> many = new(1, Enumerable.Range(0, 257).Select(i => new Keyframe<double>(i, 1, InterpKind.Linear)).ToList());
        EditTimelineValidator.Validate(Full([Of(new GeneratorClip(Guid.NewGuid(), "g", 0, 300, "flash", Opacity: many))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].opacity.keys");
    }

    [Fact]
    public void Free_text_refuses_control_and_bidi_characters_and_ids_follow_the_link_id_rule()
    {
        EditTimeline Doc(EditAnnotation a) => Full(null, [a]);
        AnnotationAnchor anchor = new("s3");
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "bad\0text")), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].text");
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "bad\u202Etext")), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].text");
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "ok", "ro\u0085le")), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].byRole");
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", new AnnotationAnchor("a b"), "ok")), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].anchor.offeredId");
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "ok")), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "two\nlines\tand a tab")), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Doc(new EditAnnotation(Guid.NewGuid(), "note", anchor, "carriage\rreturn")), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].text");
    }

    [Fact]
    public void Clip_copy_helpers_keep_every_new_field()
    {
        MediaClip full = new(Guid.NewGuid(), "c", 0, 100, AssetA, 10, 0.625, SpeedRamp: new SpeedRamp(1, 0.25, "easeInOut"), Border: new ClipBorder(0.01), Purpose: "cutaway", Overlay: new MediaOverlay("card"), BlendMode: "screen") { Intent = Intent };
        string[] moved = ["recordIn", "sourceIn", "inputProfile", "fadeInFrames", "fadeOutFrames"];
        static System.Text.Json.Nodes.JsonObject Plain(MediaClip c, string[] drop)
        {
            var node = (System.Text.Json.Nodes.JsonObject)System.Text.Json.JsonSerializer.SerializeToNode<Item>(c, EditTimelineJson.Options)!;
            foreach (string key in drop) node.Remove(key);
            return node;
        }

        object[] results =
        [
            typeof(EditTimelineSeeder).GetMethod("WithRange", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [full, 5L, 15L])!,
            typeof(LineageSeeder).GetMethod("WithInputProfile", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [full, "appleLog"])!,
            typeof(LineageSeeder).GetMethod("WithFades", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [full, 3L, 4L])!,
        ];
        foreach (object r in results)
        {
            Plain((MediaClip)r, moved).ToJsonString().Should().Be(Plain(full, moved).ToJsonString());
        }
    }

    [Fact]
    public void A_speed_ramp_must_average_to_playback_rate()
    {
        Track Of(Item item) => new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [item]);
        MediaClip Ramp(double rate, string easing, double from, double to) => new(Guid.NewGuid(), "c", 0, 100, AssetA, PlaybackRate: rate, SpeedRamp: new SpeedRamp(from, to, easing));
        EditTimelineValidator.Validate(Full([Of(Ramp(2, "easeIn", 1, 4))]), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Full([Of(Ramp(3, "easeOut", 1, 4))]), Context()).Violations.Should().BeEmpty();
        EditTimelineValidator.Validate(Full([Of(Ramp(1, "linear", 1, 4))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].playbackRate");
    }

    [Fact]
    public void Windowed_region_effects_are_kept_by_the_render_and_gated_by_the_window_stage()
    {
        ShapeMask mask = new("segmentation");
        RegionClipEffect plain = new("blur", 0.5, mask);
        RegionClipEffect windowed = new("glow", 0.5, mask, true, "e1", null);
        MediaClip clip = new(Guid.NewGuid(), "c", 0, 100, AssetA, RegionEffects: [plain, windowed]);
        ReelBolt.WorkflowEngine.Services.Video.TimelineRender.RegionFilterGraphBuilder.EnabledRegionEffects(clip).Select(e => e.Effect).Should().Equal("blur", "glow");
    }

    [Fact]
    public void Zero_width_and_tag_characters_and_unknown_plate_interp_are_refused()
    {
        EditTimeline Doc(string text) => Full(null, [new EditAnnotation(Guid.NewGuid(), "note", new AnnotationAnchor("s3"), text)]);
        EditTimelineValidator.Validate(Doc("hid\u200Bden"), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].text");
        EditTimelineValidator.Validate(Doc("tag" + char.ConvertFromUtf32(0xE0041)), Context()).Violations.Should().Contain(v => v.Path == "annotations[0].text");
        Keyframed<QuadCorners> bad = new(Quad(), [new Keyframe<QuadCorners>(0, Quad(), (InterpKind)99)]);
        Track plate = new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [new InsertClip(Guid.NewGuid(), "i", 0, 10, AssetA, Plates: [new InsertPlate(AssetA, bad)])]);
        EditTimelineValidator.Validate(Full([plate]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].plates[0].quad.keys[0].interp");
    }

    [Fact]
    public void Plate_assets_are_collected_as_media_sources()
    {
        Guid other = Guid.NewGuid();
        AssetRef plateAsset = new(AssetRefKind.ProjectFile, other, null);
        EditTimeline doc = Full([new Track(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null,
            [new InsertClip(Guid.NewGuid(), "i", 0, 10, AssetA, Plates: [new InsertPlate(plateAsset, QuadKeys(2))])])]);
        TimelineAssetReferences.MediaSources(doc).Should().Contain(plateAsset);
    }

    [Fact]
    public void Bad_values_are_refused_at_their_path()
    {
        Track Of(Item item) => new(Guid.NewGuid(), TrackKind.Video, "V", null, 64, false, true, false, false, null, [item]);
        EditTimelineValidator.Validate(Full([Of(new MediaClip(Guid.NewGuid(), "c", 0, 10, AssetA, Hold: true, SpeedRamp: new SpeedRamp(1, 2)))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].speedRamp");
        EditTimelineValidator.Validate(Full([Of(new InsertClip(Guid.NewGuid(), "i", 0, 10, AssetA, Surface: new InsertSurface("mesh", 3, 3, [new QuadPoint(0, 0)])))]), Context()).Violations.Should().Contain(v => v.Path == "tracks[0].items[0].surface.points");
    }
}
