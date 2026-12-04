using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Editing;

/// <summary>
/// Golden cases mirroring <c>web/lib/editing/engine/__tests__/apply.test.ts</c> and <c>apply.contract.test.ts</c>
/// for the ops the staged MCP tools emit: one per op, the apply/inverse round trip, and every refusal.
/// Fixture ids are Guids because the server document model requires them.
/// </summary>
public class TimelineOpsApplierTests
{
    private readonly EditTimelineOpsApplier _sut = new();

    private static Guid G(int n) => Guid.Parse($"00000000-0000-4000-8000-{n:x12}");

    private static readonly Guid DOC = G(9001);
    private static readonly Guid PROJECT = G(9002);
    private static readonly Guid FILE = G(9003);
    private static readonly Guid V = G(100);
    private static readonly Guid A = G(200);
    private static readonly Guid SOLO = G(300);
    private static readonly Guid EMPTY = G(400);
    private static readonly Guid V1 = G(1);
    private static readonly Guid V2 = G(2);
    private static readonly Guid V3 = G(3);
    private static readonly Guid A1 = G(4);
    private static readonly Guid A2 = G(5);
    private static readonly Guid S1 = G(6);
    private static readonly Guid M1 = G(7);
    private static readonly Guid M2 = G(8);
    private static readonly Guid FRESH = G(77);

    private static string Id(Guid id) => id.ToString();

    private static JsonObject Op(string type, params (string Key, object? Value)[] fields)
    {
        JsonObject op = new() { ["type"] = type };
        foreach ((string key, object? value) in fields) op[key] = value switch
        {
            null => null,
            JsonNode node => node.DeepClone(),
            string s => JsonValue.Create(s),
            long l => JsonValue.Create(l),
            int i => JsonValue.Create(i),
            double d => JsonValue.Create(d),
            bool b => JsonValue.Create(b),
            _ => JsonValue.Create(value.ToString()),
        };
        return op;
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static MediaClip Media(Guid id, long recordIn, long recordOut, long sourceIn = 0, double playbackRate = 1)
        => new(id, id.ToString(), recordIn, recordOut, new AssetRef(AssetRefKind.ProjectFile, FILE), SourceIn: sourceIn, PlaybackRate: playbackRate);

    private static TitleClip Title(Guid id, long recordIn, long recordOut, string text = "title")
        => new(id, id.ToString(), recordIn, recordOut, text);

    private static Caption CaptionItem(Guid id, long recordIn, long recordOut, string text = "caption")
        => new(id, id.ToString(), recordIn, recordOut, text);

    private static Marker Mark(Guid id, long frame, string? name = null)
        => new(id, frame, name ?? id.ToString(), null, null, null);

    private static Track TrackOf(Guid id, TrackKind kind, params Item[] items)
        => new(id, kind, id.ToString(), null, 64, false, true, false, false, null, items);

    private static EditTimelineSettings Settings() => new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private static EditTimeline Timeline(params Track[] tracks) => new(DOC, PROJECT, "Engine fixture", Settings(), tracks, []);

    private static EditTimeline BaseDoc() => new(
        DOC,
        PROJECT,
        "Engine fixture",
        Settings(),
        [
            TrackOf(V, TrackKind.Video, Title(V1, 0, 10), Media(V2, 10, 20, 5), CaptionItem(V3, 30, 40)),
            TrackOf(A, TrackKind.Audio, Media(A1, 0, 20, 2), Media(A2, 20, 40, 3)),
        ],
        [Mark(M1, 5), Mark(M2, 25)]);

    private static EditTimeline SoloDoc() => Timeline(TrackOf(SOLO, TrackKind.Video, Media(S1, 50, 60, 2)));

    private static EditTimeline EmptyDoc() => Timeline(TrackOf(EMPTY, TrackKind.Video));

    private static string Serialize(EditTimeline doc) => JsonSerializer.Serialize(doc, EditTimelineJson.Options);

    private static (EditTimeline Doc, IReadOnlyList<JsonObject> Inverse) RoundTrip(EditTimeline doc, JsonObject op, int? inverseLength = null)
    {
        string before = Serialize(doc);
        OpApplyResult applied = new EditTimelineOpsApplier().Apply(doc, op);
        applied.Applied.Should().BeTrue(applied.Refusal?.Message);
        Serialize(doc).Should().Be(before);
        if (inverseLength is not null) applied.Inverse!.Should().HaveCount(inverseLength.Value);

        OpBatchResult restored = new EditTimelineOpsApplier().ApplyBatch(applied.Document!, applied.Inverse!);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(before);
        return (applied.Document!, applied.Inverse!);
    }

    private static PrimitiveRefusal ExpectRefused(EditTimeline doc, JsonObject op)
    {
        string before = Serialize(doc);
        OpApplyResult result = new EditTimelineOpsApplier().Apply(doc, op);
        result.Applied.Should().BeFalse();
        result.Refusal.Should().NotBeNull();
        Serialize(doc).Should().Be(before);
        return result.Refusal!;
    }

    private static JsonObject ItemOn(EditTimeline doc, Guid trackId, Guid itemId) =>
        JsonSerializer.SerializeToNode(doc.Tracks.First(t => t.Id == trackId).Items.First(i => i.Id == itemId), EditTimelineJson.Options)!.AsObject();

    private static (long In, long Out) Span(JsonObject item) => (item["recordIn"]!.GetValue<long>(), item["recordOut"]!.GetValue<long>());

    [Fact]
    public void Extract_ripples_following_items_left_when_adjacent()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("extract", ("itemId", Id(V1))), 1);

        inverse[0]["type"]!.GetValue<string>().Should().Be("insert");
        doc.Tracks[0].Items.Select(i => (i.Id, i.RecordIn, i.RecordOut)).Should().Equal(
            (V2, 0L, 10L), (V3, 20L, 30L));
    }

    [Fact]
    public void Extract_leaves_following_items_alone_when_already_gapped()
    {
        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("extract", ("itemId", Id(V2))), 1);
        doc.Tracks[0].Items.Select(i => (i.Id, i.RecordIn, i.RecordOut)).Should().Equal(
            (V1, 0L, 10L), (V3, 30L, 40L));
    }

    [Fact]
    public void Extract_the_last_and_the_only_item()
    {
        RoundTrip(BaseDoc(), Op("extract", ("itemId", Id(V3))));
        (EditTimeline emptied, _) = RoundTrip(SoloDoc(), Op("extract", ("itemId", Id(S1))));
        emptied.Tracks[0].Items.Should().BeEmpty();
    }

    [Fact]
    public void Extract_refuses_an_unknown_id_and_a_locked_track()
    {
        ExpectRefused(BaseDoc(), Op("extract", ("itemId", Id(G(999))))).Message.Should().Contain("unknown item id");
        EditTimeline locked = Timeline(new Track(V, TrackKind.Video, V.ToString(), null, 64, true, true, false, false, null, [Media(V2, 10, 20, 5)]));
        ExpectRefused(locked, Op("extract", ("itemId", Id(V2)))).Message.Should().Contain("locked");
    }

    [Fact]
    public void Trim_ripple_out_moves_the_out_edge_and_shifts_followers()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 5L)));

        inverse[0].ToJsonString().Should().Contain("\"deltaFrames\":-5");
        doc.Tracks[0].Items.Select(i => (i.Id, i.RecordIn, i.RecordOut)).Should().Equal(
            (V1, 0L, 15L), (V2, 15L, 25L), (V3, 35L, 45L));
    }

    [Fact]
    public void Trim_ripple_in_trims_the_head_in_place_and_pulls_followers_earlier()
    {
        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(V2)), ("edge", "in"), ("mode", "ripple"), ("deltaFrames", 3L)));
        JsonObject v2 = ItemOn(doc, V, V2);
        Span(v2).Should().Be((10L, 17L));
        v2["sourceIn"]!.GetValue<long>().Should().Be(8);
        ItemOn(doc, V, V3)["recordIn"]!.GetValue<long>().Should().Be(27);
    }

    [Fact]
    public void Trim_roll_moves_the_shared_boundary_and_the_neighbour_source()
    {
        (EditTimeline outDoc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A1)), ("edge", "out"), ("mode", "roll"), ("deltaFrames", 4L)));
        ItemOn(outDoc, A, A1)["recordOut"]!.GetValue<long>().Should().Be(24);
        JsonObject a2 = ItemOn(outDoc, A, A2);
        Span(a2).Should().Be((24L, 40L));
        a2["sourceIn"]!.GetValue<long>().Should().Be(7);

        (EditTimeline inDoc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A2)), ("edge", "in"), ("mode", "roll"), ("deltaFrames", 5L)));
        JsonObject inbound = ItemOn(inDoc, A, A2);
        Span(inbound).Should().Be((25L, 40L));
        inbound["sourceIn"]!.GetValue<long>().Should().Be(8);
        ItemOn(inDoc, A, A1)["recordOut"]!.GetValue<long>().Should().Be(25);
    }

    [Fact]
    public void Trim_roll_refuses_when_there_is_no_neighbour()
    {
        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "in"), ("mode", "roll"), ("deltaFrames", 2L))).Message.Should().Contain("needs a preceding item");
        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V3)), ("edge", "out"), ("mode", "roll"), ("deltaFrames", 2L))).Message.Should().Contain("needs a following item");
    }

    [Fact]
    public void Trim_slip_changes_only_sourceIn_and_refuses_an_item_without_one()
    {
        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A2)), ("edge", "in"), ("mode", "slip"), ("deltaFrames", 6L)));
        JsonObject a2 = ItemOn(doc, A, A2);
        Span(a2).Should().Be((20L, 40L));
        a2["sourceIn"]!.GetValue<long>().Should().Be(9);

        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "in"), ("mode", "slip"), ("deltaFrames", 2L))).Message.Should().Contain("carries none");
    }

    [Fact]
    public void Trim_slide_moves_the_whole_span_and_translates_the_neighbour()
    {
        (EditTimeline outDoc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A1)), ("edge", "out"), ("mode", "slide"), ("deltaFrames", 5L)));
        JsonObject a1 = ItemOn(outDoc, A, A1);
        Span(a1).Should().Be((5L, 25L));
        a1["sourceIn"]!.GetValue<long>().Should().Be(2);
        JsonObject a2 = ItemOn(outDoc, A, A2);
        Span(a2).Should().Be((25L, 40L));
        a2["sourceIn"]!.GetValue<long>().Should().Be(8);

        (EditTimeline inDoc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A2)), ("edge", "in"), ("mode", "slide"), ("deltaFrames", -5L)));
        Span(ItemOn(inDoc, A, A2)).Should().Be((15L, 35L));
        ItemOn(inDoc, A, A1)["recordOut"]!.GetValue<long>().Should().Be(15);
    }

    [Fact]
    public void Trim_slide_translates_the_neighbour_edge_so_a_gap_survives()
    {
        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(V3)), ("edge", "in"), ("mode", "slide"), ("deltaFrames", -5L)));
        Span(ItemOn(doc, V, V3)).Should().Be((25L, 35L));
        ItemOn(doc, V, V2)["recordOut"]!.GetValue<long>().Should().Be(15);
    }

    [Fact]
    public void Trim_slide_refuses_when_there_is_no_neighbour()
    {
        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V3)), ("edge", "out"), ("mode", "slide"), ("deltaFrames", 2L))).Message.Should().Contain("needs a following item");
        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "in"), ("mode", "slide"), ("deltaFrames", 2L))).Message.Should().Contain("needs a preceding item");
    }

    [Fact]
    public void Trim_clamps_to_the_duration_floor_and_round_trips_on_the_effective_delta()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", -100L)));
        Span(ItemOn(doc, V, V1)).Should().Be((0L, 1L));
        ItemOn(doc, V, V2)["recordIn"]!.GetValue<long>().Should().Be(1);
        inverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(9);
    }

    [Fact]
    public void Trim_clamps_to_the_sourceIn_floor_and_round_trips()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(SoloDoc(), Op("trim", ("itemId", Id(S1)), ("edge", "in"), ("mode", "ripple"), ("deltaFrames", -5L)));
        JsonObject s1 = ItemOn(doc, SOLO, S1);
        Span(s1).Should().Be((50L, 62L));
        s1["sourceIn"]!.GetValue<long>().Should().Be(0);
        inverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(2);
    }

    [Fact]
    public void Trim_clamps_roll_slide_and_slip_requests()
    {
        (EditTimeline rollDoc, IReadOnlyList<JsonObject> rollInverse) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A1)), ("edge", "out"), ("mode", "roll"), ("deltaFrames", -100L)));
        Span(ItemOn(rollDoc, A, A2)).Should().Be((17L, 40L));
        ItemOn(rollDoc, A, A2)["sourceIn"]!.GetValue<long>().Should().Be(0);
        rollInverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(3);

        (EditTimeline slideDoc, IReadOnlyList<JsonObject> slideInverse) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A1)), ("edge", "out"), ("mode", "slide"), ("deltaFrames", -100L)));
        ItemOn(slideDoc, A, A1)["recordIn"]!.GetValue<long>().Should().Be(0);
        slideInverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(0);

        (EditTimeline slipDoc, IReadOnlyList<JsonObject> slipInverse) = RoundTrip(BaseDoc(), Op("trim", ("itemId", Id(A2)), ("edge", "in"), ("mode", "slip"), ("deltaFrames", -100L)));
        ItemOn(slipDoc, A, A2)["sourceIn"]!.GetValue<long>().Should().Be(0);
        slipInverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(3);
    }

    [Fact]
    public void Trim_treats_a_fully_clamped_delta_as_a_no_op()
    {
        EditTimeline atSourceStart = Timeline(TrackOf(SOLO, TrackKind.Video, Media(S1, 50, 60, 0)));
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(atSourceStart, Op("trim", ("itemId", Id(S1)), ("edge", "in"), ("mode", "ripple"), ("deltaFrames", -5L)));
        Serialize(doc).Should().Be(Serialize(atSourceStart));
        inverse[0]["deltaFrames"]!.GetValue<long>().Should().Be(0);
    }

    [Fact]
    public void Trim_refuses_an_unknown_item_a_locked_track_and_a_non_integer_delta()
    {
        ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(G(999))), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 1L))).Message.Should().Contain("unknown item id");
        EditTimeline locked = Timeline(new Track(V, TrackKind.Video, V.ToString(), null, 64, true, true, false, false, null, [Media(V2, 10, 20, 5)]));
        ExpectRefused(locked, Op("trim", ("itemId", Id(V2)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 1L))).Message.Should().Contain("locked");
        JsonObject fractional = Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"));
        fractional["deltaFrames"] = 1.5;
        ExpectRefused(BaseDoc(), fractional).Message.Should().Contain("integer");
    }

    [Fact]
    public void Blade_splits_strictly_inside_and_undoes_with_lift_and_overwrite()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 14L), ("newItemId", Id(FRESH))), 2);

        inverse.Select(o => o["type"]!.GetValue<string>()).Should().Equal("lift", "overwrite");
        inverse[0]["itemId"]!.GetValue<string>().Should().Be(Id(FRESH));
        JsonObject left = ItemOn(doc, V, V2);
        Span(left).Should().Be((10L, 14L));
        left["sourceIn"]!.GetValue<long>().Should().Be(5);
        JsonObject right = ItemOn(doc, V, FRESH);
        Span(right).Should().Be((14L, 20L));
        right["sourceIn"]!.GetValue<long>().Should().Be(9);
        doc.Tracks[0].Items.Select(i => i.Id).Should().Equal(V1, V2, FRESH, V3);
    }

    [Fact]
    public void Blade_the_first_and_last_item_and_an_item_without_a_source_offset()
    {
        RoundTrip(BaseDoc(), Op("blade", ("itemId", Id(V1)), ("atFrame", 4L), ("newItemId", Id(FRESH))));
        RoundTrip(BaseDoc(), Op("blade", ("itemId", Id(V3)), ("atFrame", 35L), ("newItemId", Id(FRESH))));

        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("blade", ("itemId", Id(V1)), ("atFrame", 4L), ("newItemId", Id(FRESH))));
        ItemOn(doc, V, FRESH).ContainsKey("sourceIn").Should().BeFalse();
    }

    [Fact]
    public void Blade_refuses_a_split_outside_the_span_and_a_duplicate_id()
    {
        ExpectRefused(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 10L), ("newItemId", Id(FRESH)))).Message.Should().Contain("strictly inside");
        ExpectRefused(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 20L), ("newItemId", Id(FRESH)))).Message.Should().Contain("strictly inside");
        ExpectRefused(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 14L), ("newItemId", Id(V1)))).Message.Should().Contain("already in use");
    }

    [Fact]
    public void Blade_at_a_2x_rate_starts_the_right_half_twice_as_far_into_the_source()
    {
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, Media(V1, 0, 100, 100, 2)));
        (EditTimeline after, _) = RoundTrip(doc, Op("blade", ("itemId", Id(V1)), ("atFrame", 20L), ("newItemId", Id(FRESH))));
        ItemOn(after, V, V1)["sourceIn"]!.GetValue<long>().Should().Be(100);
        ItemOn(after, V, FRESH)["sourceIn"]!.GetValue<long>().Should().Be(140);
    }

    [Fact]
    public void Blade_on_a_reversed_or_held_clip_keeps_the_source_it_showed()
    {
        MediaClip reversed = new(V1, "v1", 0, 100, new AssetRef(AssetRefKind.ProjectFile, FILE), SourceIn: 100, PlaybackRate: 1.5, Reverse: true);
        (EditTimeline revDoc, _) = RoundTrip(Timeline(TrackOf(V, TrackKind.Video, reversed)), Op("blade", ("itemId", Id(V1)), ("atFrame", 20L), ("newItemId", Id(FRESH))));
        ItemOn(revDoc, V, V1)["sourceIn"]!.GetValue<long>().Should().Be(220);
        ItemOn(revDoc, V, FRESH)["sourceIn"]!.GetValue<long>().Should().Be(100);

        MediaClip held = new(V1, "v1", 0, 100, new AssetRef(AssetRefKind.ProjectFile, FILE), SourceIn: 100, Hold: true);
        (EditTimeline heldDoc, _) = RoundTrip(Timeline(TrackOf(V, TrackKind.Video, held)), Op("blade", ("itemId", Id(V1)), ("atFrame", 40L), ("newItemId", Id(FRESH))));
        ItemOn(heldDoc, V, V1)["sourceIn"]!.GetValue<long>().Should().Be(100);
        ItemOn(heldDoc, V, FRESH)["sourceIn"]!.GetValue<long>().Should().Be(100);
    }

    [Fact]
    public void Blade_does_not_clone_fades_across_the_cut()
    {
        MediaClip faded = new(V1, "v1", 0, 100, new AssetRef(AssetRefKind.ProjectFile, FILE), FadeInFrames: 15, FadeOutFrames: 15);
        (EditTimeline doc, _) = RoundTrip(Timeline(TrackOf(V, TrackKind.Video, faded)), Op("blade", ("itemId", Id(V1)), ("atFrame", 20L), ("newItemId", Id(FRESH))));
        ItemOn(doc, V, V1)["fadeInFrames"]!.GetValue<long>().Should().Be(15);
        ItemOn(doc, V, V1)["fadeOutFrames"]!.GetValue<long>().Should().Be(0);
        ItemOn(doc, V, FRESH)["fadeInFrames"]!.GetValue<long>().Should().Be(0);
        ItemOn(doc, V, FRESH)["fadeOutFrames"]!.GetValue<long>().Should().Be(15);
    }

    [Fact]
    public void Blade_puts_the_right_half_in_the_left_halfs_colour_group()
    {
        ColorGroup group = new(G(300), "Look A", [V1, V2], null);
        EditTimeline doc = new(DOC, PROJECT, "Engine fixture", Settings(), [TrackOf(V, TrackKind.Video, Media(V1, 0, 100), Media(V2, 100, 130))], [], colorGroups: [group]);
        (EditTimeline after, _) = RoundTrip(doc, Op("blade", ("itemId", Id(V1)), ("atFrame", 40L), ("newItemId", Id(FRESH))));
        after.ColorGroups![0].ClipIds.Should().Equal(V1, FRESH, V2);
    }

    [Fact]
    public void SetProperty_sets_an_allowlisted_property_on_every_kind()
    {
        JsonObject[] cases =
        [
            Op("setProperty", ("itemId", Id(V1)), ("key", "name"), ("value", "Renamed")),
            Op("setProperty", ("itemId", Id(V1)), ("key", "enabled"), ("value", false)),
            Op("setProperty", ("itemId", Id(V1)), ("key", "text"), ("value", "Hello")),
            Op("setProperty", ("itemId", Id(V1)), ("key", "fontSize"), ("value", 48L)),
            Op("setProperty", ("itemId", Id(V1)), ("key", "fontFamily"), ("value", "Chakra Petch")),
            Op("setProperty", ("itemId", Id(V1)), ("key", "color"), ("value", "#ff0000")),
            Op("setProperty", ("itemId", Id(V3)), ("key", "text"), ("value", "Subtitle")),
            Op("setProperty", ("itemId", Id(V3)), ("key", "language"), ("value", "it")),
            Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 1.5)),
            Json("""{"type":"setProperty","itemId":"@@V2@@","key":"gainDb","value":{"value":-4,"keys":null}}""".Replace("@@V2@@", Id(V2))),
        ];

        foreach (JsonObject op in cases)
        {
            (_, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), op, 1);
            inverse[0]["type"]!.GetValue<string>().Should().Be("setProperty");
        }

        (EditTimeline applied, _) = RoundTrip(BaseDoc(), cases[3]);
        ItemOn(applied, V, V1)["fontSize"]!.GetValue<double>().Should().Be(48);
    }

    [Fact]
    public void SetProperty_restores_an_absent_key_by_clearing_it_again()
    {
        EditTimeline doc = BaseDoc();
        ItemOn(doc, V, V2).ContainsKey("border").Should().BeFalse();

        JsonObject op = Json("""{"type":"setProperty","itemId":"@@V2@@","key":"border","value":{"width":0.05,"color":"#FFFFFF","radius":0}}""".Replace("@@V2@@", Id(V2)));
        (EditTimeline applied, IReadOnlyList<JsonObject> inverse) = RoundTrip(doc, op);

        inverse[0].ContainsKey("value").Should().BeFalse();
        ItemOn(applied, V, V2)["border"]!["width"]!.GetValue<double>().Should().Be(0.05);
    }

    [Fact]
    public void SetProperty_applies_whips_and_restores_an_absent_key_by_clearing_it_again()
    {
        EditTimeline doc = BaseDoc();
        ItemOn(doc, V, V2).ContainsKey("whips").Should().BeFalse();
        JsonNode whips = JsonNode.Parse("""[{"side":"in","frames":6,"fromOffset":-0.5,"toOffset":0,"blurSigma":14,"easing":"linear"},{"side":"out","frames":8,"fromOffset":0.5,"toOffset":0,"blurSigma":14,"easing":"linear"}]""")!;

        JsonObject op = Op("setProperty", ("itemId", Id(V2)), ("key", "whips"), ("value", whips));
        (EditTimeline applied, IReadOnlyList<JsonObject> inverse) = RoundTrip(doc, op);

        JsonArray written = ItemOn(applied, V, V2)["whips"]!.AsArray();
        written.Count.Should().Be(2);
        written[0]!["side"]!.GetValue<string>().Should().Be("in");
        written[0]!["frames"]!.GetValue<long>().Should().Be(6);
        written[1]!["side"]!.GetValue<string>().Should().Be("out");
        written[1]!["frames"]!.GetValue<long>().Should().Be(8);
        written[1]!["fromOffset"]!.GetValue<double>().Should().Be(0.5);
        written[1]!["blurSigma"]!.GetValue<double>().Should().Be(14);
        inverse[0].ContainsKey("value").Should().BeFalse();
    }

    [Fact]
    public void SetProperty_refuses_whips_outside_the_validator_bounds()
    {
        JsonObject Whip(string body) => Json($$"""{"type":"setProperty","itemId":"@@V2@@","key":"whips","value":[{{body}}]}""".Replace("@@V2@@", Id(V2)));

        ExpectRefused(BaseDoc(), Whip("""{"side":"out","frames":121,"fromOffset":0.5,"toOffset":0,"blurSigma":14,"easing":"linear"}""")).Message.Should().Contain("whip frames must be in [1, 120]");
        ExpectRefused(BaseDoc(), Whip("""{"side":"out","frames":8,"fromOffset":4.5,"toOffset":0,"blurSigma":14,"easing":"linear"}""")).Message.Should().Contain("whip offsets must be finite and within ±4");
        ExpectRefused(BaseDoc(), Whip("""{"side":"out","frames":8,"fromOffset":0.5,"toOffset":0,"blurSigma":129,"easing":"linear"}""")).Message.Should().Contain("whip blurSigma must be in [0, 128]");
        ExpectRefused(BaseDoc(), Whip("""{"side":"out","frames":8,"fromOffset":0.5,"toOffset":0,"blurSigma":14,"easing":"easeIn"}""")).Message.Should().Contain("whip easing 'easeIn' must be linear");
        ExpectRefused(BaseDoc(), Whip("""{"side":"in","frames":6,"fromOffset":-0.5,"toOffset":0,"blurSigma":14,"easing":"linear"},{"side":"in","frames":6,"fromOffset":-0.5,"toOffset":0,"blurSigma":14,"easing":"linear"}""")).Message.Should().Contain("at most one whip per side");
        ExpectRefused(BaseDoc(), Whip("""{"side":"in","frames":6,"fromOffset":-0.5,"toOffset":0,"blurSigma":14,"easing":"linear"},{"side":"out","frames":8,"fromOffset":0.5,"toOffset":0,"blurSigma":14,"easing":"linear"},{"side":"out","frames":8,"fromOffset":0.5,"toOffset":0,"blurSigma":14,"easing":"linear"}""")).Message.Should().Contain("at most 2 whips");
    }

    [Fact]
    public void SetProperty_restores_a_present_key_to_its_previous_value_null_included()
    {
        EditTimeline doc = BaseDoc();
        ItemOn(doc, V, V2)["gainDb"].Should().BeNull();

        JsonObject op = Json("""{"type":"setProperty","itemId":"@@V2@@","key":"gainDb","value":{"value":-2,"keys":null}}""".Replace("@@V2@@", Id(V2)));
        (_, IReadOnlyList<JsonObject> inverse) = RoundTrip(doc, op);
        inverse[0].ContainsKey("value").Should().BeTrue();
        inverse[0]["value"].Should().BeNull();
    }

    [Fact]
    public void SetProperty_refuses_to_clear_a_required_key_naming_it()
    {
        foreach (Guid itemId in new[] { V1, V2, V3 })
        {
            PrimitiveRefusal refusal = ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(itemId)), ("key", "name")));
            refusal.Op.Should().Be("setProperty");
            refusal.Message.Should().Contain("'name'").And.Contain("required");
        }
    }

    [Fact]
    public void SetProperty_still_clears_an_optional_key_and_round_trips_it()
    {
        JsonObject setBorder = Json("""{"type":"setProperty","itemId":"@@V2@@","key":"border","value":{"width":0.05,"color":"#FFFFFF","radius":0}}""".Replace("@@V2@@", Id(V2)));
        (EditTimeline withBorder, _) = RoundTrip(BaseDoc(), setBorder);

        (EditTimeline cleared, IReadOnlyList<JsonObject> inverse) = RoundTrip(withBorder, Op("setProperty", ("itemId", Id(V2)), ("key", "border")));
        ItemOn(cleared, V, V2).ContainsKey("border").Should().BeFalse();
        inverse[0]["value"]!["width"]!.GetValue<double>().Should().Be(0.05);
    }

    [Fact]
    public void SetProperty_refuses_a_key_outside_the_per_kind_allowlist()
    {
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "text"), ("value", "no"))).Message.Should().Contain("not settable on a mediaClip");
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V1)), ("key", "playbackRate"), ("value", 2L))).Message.Should().Contain("not settable on a titleClip");
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V3)), ("key", "fontSize"), ("value", 12L))).Message.Should().Contain("not settable on a caption");
    }

    [Fact]
    public void SetProperty_refuses_a_wrongly_typed_value()
    {
        JsonObject wrongName = Op("setProperty", ("itemId", Id(V1)), ("key", "name"));
        wrongName["value"] = 42;
        ExpectRefused(BaseDoc(), wrongName).Message.Should().Contain("must be a string");

        JsonObject wrongEnabled = Op("setProperty", ("itemId", Id(V1)), ("key", "enabled"), ("value", "yes"));
        ExpectRefused(BaseDoc(), wrongEnabled).Message.Should().Contain("must be a boolean");

        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 0))).Message.Should().Contain("greater than zero");
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "gainDb"), ("value", "loud"))).Message.Should().Contain("keyframed");
    }

    [Fact]
    public void SetProperty_refuses_a_playback_rate_outside_the_render_clamp()
    {
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 0.01))).Message.Should().Contain("0.1");
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 0.05))).Message.Should().Contain("0.1");
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 11))).Message.Should().Contain("10");
        RoundTrip(BaseDoc(), Op("setProperty", ("itemId", Id(V2)), ("key", "playbackRate"), ("value", 10.0)));
    }

    [Fact]
    public void An_insert_of_a_media_clip_with_an_out_of_range_rate_is_refused_not_clamped()
    {
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video));
        JsonObject item = Json($$"""{"id":"{{Id(G(500))}}","type":"mediaClip","name":"x","recordIn":0,"recordOut":10,"assetRef":{"kind":"projectFile","projectFileId":"{{Id(FILE)}}"},"playbackRate":1000,"enabled":true}""");

        PrimitiveRefusal refusal = ExpectRefused(doc, Op("insert", ("trackId", Id(V)), ("item", item)));
        refusal.Reason.Should().Be(PrimitiveRefusalReason.InvalidItem);
        refusal.Message.Should().Contain("playbackRate").And.Contain("0.1");
    }

    [Fact]
    public void SetSequence_with_an_out_of_range_clip_rate_is_refused_not_clamped()
    {
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video));
        Guid sequenceId = G(700);
        JsonObject sequence = Json($$"""
            {"id":"{{Id(sequenceId)}}","name":"S","tracks":[{"id":"{{Id(G(710))}}","kind":"video","name":"V","items":[{"id":"{{Id(G(711))}}","type":"mediaClip","name":"c","recordIn":0,"recordOut":10,"assetRef":{"kind":"projectFile","projectFileId":"{{Id(FILE)}}"},"playbackRate":1000,"enabled":true}]}]}
            """);

        PrimitiveRefusal refusal = ExpectRefused(doc, Op("setSequence", ("sequenceId", Id(sequenceId)), ("sequence", sequence)));
        refusal.Message.Should().Contain("playbackRate").And.Contain("0.1");
    }

    [Fact]
    public void An_op_that_would_strand_a_multicam_cut_is_refused()
    {
        Guid angleA = G(801);
        Guid angleB = G(802);
        var asset = new AssetRef(AssetRefKind.ProjectFile, FILE);
        MulticamClip multicam = new(V2, "mc", 0, 100,
            [new MulticamAngle(angleA, "A", asset), new MulticamAngle(angleB, "B", asset)],
            angleA, [new MulticamCut(50, angleB)]);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, multicam));
        JsonObject outside = Json($$"""{"type":"setProperty","itemId":"{{Id(V2)}}","key":"cuts","value":[{"atFrame":150,"angleId":"{{Id(angleB)}}"}]}""");

        PrimitiveRefusal refusal = ExpectRefused(doc, outside);
        refusal.Message.Should().Contain("structurally invalid");
        refusal.Message.Should().Contain("cuts[0].atFrame");
    }

    [Fact]
    public void SetBus_that_would_cycle_the_routing_is_refused()
    {
        Guid b1 = G(901);
        Guid b2 = G(902);
        var doc = new EditTimeline(DOC, PROJECT, "bus fixture", Settings(), [TrackOf(V, TrackKind.Video, Media(V2, 0, 10))], [], null, null, null, null,
            [new AudioBus(b1, "B1", OutputBusId: b2), new AudioBus(b2, "B2")]);
        JsonObject bus = Json("""{"id":"@@B2@@","name":"B2","outputBusId":"@@B1@@"}""".Replace("@@B2@@", Id(b2)).Replace("@@B1@@", Id(b1)));

        PrimitiveRefusal refusal = ExpectRefused(doc, Op("setBus", ("busId", Id(b2)), ("bus", bus)));
        refusal.Message.Should().Contain("cycle");
    }

    [Fact]
    public void SetProperty_refuses_an_unknown_item_and_a_locked_track()
    {
        ExpectRefused(BaseDoc(), Op("setProperty", ("itemId", Id(G(999))), ("key", "name"), ("value", "x"))).Message.Should().Contain("unknown item id");
        EditTimeline locked = Timeline(new Track(V, TrackKind.Video, V.ToString(), null, 64, true, true, false, false, null, [Title(V1, 0, 10)]));
        ExpectRefused(locked, Op("setProperty", ("itemId", Id(V1)), ("key", "name"), ("value", "x"))).Message.Should().Contain("locked");
    }

    [Fact]
    public void SetProperty_refuses_fades_longer_than_the_clip_reverse_past_1800_and_reverse_with_hold()
    {
        MediaClip faded = new(V1, "v1", 0, 100, new AssetRef(AssetRefKind.ProjectFile, FILE), FadeOutFrames: 50);
        MediaClip longClip = Media(V2, 100, 100 + 1801);
        MediaClip held = new(V3, "v3", 0, 30, new AssetRef(AssetRefKind.ProjectFile, FILE), Hold: true);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, faded, longClip, held));

        ExpectRefused(doc, Op("setProperty", ("itemId", Id(V1)), ("key", "fadeInFrames"), ("value", 60L))).Message.Should().Contain("fades");
        ExpectRefused(doc, Op("setProperty", ("itemId", Id(V2)), ("key", "reverse"), ("value", true))).Message.Should().Contain("1800");
        ExpectRefused(doc, Op("setProperty", ("itemId", Id(V3)), ("key", "reverse"), ("value", true))).Message.Should().Contain("reversed and held");
        RoundTrip(doc, Op("setProperty", ("itemId", Id(V1)), ("key", "fadeInFrames"), ("value", 50L)));
    }

    [Fact]
    public void AddMarker_inserts_in_frame_order_and_undoes_with_removeMarker()
    {
        JsonObject marker = Json("""{"id":"@@M@@","frame":15,"name":"m3","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("addMarker", ("marker", marker)), 1);

        inverse[0]["type"]!.GetValue<string>().Should().Be("removeMarker");
        doc.Markers.Select(m => m.Frame).Should().Equal(5L, 15L, 25L);
    }

    [Fact]
    public void AddMarker_inserts_before_the_first_and_after_the_last()
    {
        JsonObject first = Json("""{"id":"@@M@@","frame":0,"name":"m0","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        RoundTrip(BaseDoc(), Op("addMarker", ("marker", first))).Doc.Markers[0].Id.Should().Be(FRESH);

        JsonObject last = Json("""{"id":"@@M@@","frame":90,"name":"m9","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        RoundTrip(BaseDoc(), Op("addMarker", ("marker", last))).Doc.Markers[^1].Id.Should().Be(FRESH);
    }

    [Fact]
    public void AddMarker_refuses_a_duplicate_id_and_a_malformed_marker()
    {
        JsonObject duplicate = Json("""{"id":"@@M@@","frame":15,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(M1)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", duplicate))).Message.Should().Contain("already in use");

        JsonObject badFrame = Json("""{"id":"@@M@@","frame":-1,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", badFrame))).Message.Should().Contain("non-negative integer");
    }

    [Fact]
    public void SetMarker_patches_fields_and_is_exactly_self_inverse()
    {
        JsonObject patch = Json("""{"name":"Intro","color":"#00ff00"}""");
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("setMarker", ("markerId", Id(M1)), ("patch", patch)));

        inverse[0]["type"]!.GetValue<string>().Should().Be("setMarker");
        doc.Markers[0].Name.Should().Be("Intro");
        doc.Markers[0].Color.Should().Be("#00ff00");
    }

    [Fact]
    public void SetMarker_moves_a_frame_within_its_slot_and_restores_it()
    {
        (EditTimeline doc, _) = RoundTrip(BaseDoc(), Op("setMarker", ("markerId", Id(M1)), ("patch", Json("""{"frame":8}"""))));
        doc.Markers.Select(m => m.Frame).Should().Equal(8L, 25L);
    }

    [Fact]
    public void SetMarker_refuses_a_patch_that_breaks_the_marker_shape()
    {
        PrimitiveRefusal refusal = ExpectRefused(BaseDoc(), Op("setMarker", ("markerId", Id(M1)), ("patch", Json("""{"name":null}"""))));
        refusal.Op.Should().Be("setMarker");
        refusal.Message.Should().Contain("markers[0].name");
    }

    [Fact]
    public void SetMarker_refuses_a_frame_that_crosses_a_neighbour_a_changed_id_and_an_unknown_marker()
    {
        ExpectRefused(BaseDoc(), Op("setMarker", ("markerId", Id(M1)), ("patch", Json("""{"frame":30}""")))).Message.Should().Contain("break the marker frame ordering");
        ExpectRefused(BaseDoc(), Op("setMarker", ("markerId", Id(M1)), ("patch", Json("""{"id":"@@M@@","name":"x"}""".Replace("@@M@@", Id(FRESH)))))).Message.Should().Contain("must keep the marker id");
        ExpectRefused(BaseDoc(), Op("setMarker", ("markerId", Id(G(999))), ("patch", Json("""{"name":"x"}""")))).Message.Should().Contain("unknown marker id");
    }

    [Fact]
    public void RemoveMarker_removes_and_undoes_by_adding_it_back_in_its_slot()
    {
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("removeMarker", ("markerId", Id(M1))), 1);
        inverse[0]["type"]!.GetValue<string>().Should().Be("addMarker");
        doc.Markers.Select(m => m.Id).Should().Equal(M2);

        EditTimeline tied = new(DOC, PROJECT, "Engine fixture", Settings(), [TrackOf(V, TrackKind.Video)], [Mark(M1, 5), Mark(M2, 5), Mark(G(9), 9)]);
        (_, IReadOnlyList<JsonObject> tiedInverse) = RoundTrip(tied, Op("removeMarker", ("markerId", Id(M1))), 1);
        tiedInverse[0]["index"]!.GetValue<long>().Should().Be(0);
    }

    [Fact]
    public void RemoveMarker_refuses_an_unknown_marker()
    {
        ExpectRefused(BaseDoc(), Op("removeMarker", ("markerId", Id(G(999))))).Message.Should().Contain("unknown marker id");
    }

    [Fact]
    public void AddMarker_refuses_an_explicit_index_that_breaks_the_frame_ordering()
    {
        JsonObject tooLate = Json("""{"id":"@@M@@","frame":99,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", tooLate), ("index", 0L))).Message.Should().Contain("breaking the frame ordering");

        JsonObject tooEarly = Json("""{"id":"@@M@@","frame":0,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", tooEarly), ("index", 2L))).Message.Should().Contain("breaking the frame ordering");

        JsonObject outOfRange = Json("""{"id":"@@M@@","frame":15,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", outOfRange), ("index", 9L))).Message.Should().Contain("0..2");
    }

    [Fact]
    public void AddMarker_accepts_an_explicit_index_that_keeps_the_ordering()
    {
        EditTimeline doc = new(DOC, PROJECT, "Engine fixture", Settings(), [TrackOf(V, TrackKind.Video)], [Mark(M1, 5), Mark(M2, 5)]);
        JsonObject marker = Json("""{"id":"@@M@@","frame":5,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        (EditTimeline applied, _) = RoundTrip(doc, Op("addMarker", ("marker", marker), ("index", 0L)));
        applied.Markers.Select(m => m.Id).Should().Equal(FRESH, M1, M2);
    }

    [Fact]
    public void PlaceOnTop_refuses_a_title_on_an_audio_track()
    {
        JsonObject item = Json("""{"id":"@@M@@","type":"titleClip","name":"t","recordIn":40,"recordOut":50,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("placeOnTop", ("trackId", Id(A)), ("item", item))).Message.Should().Contain("audio track");
    }

    [Fact]
    public void PlaceOnTop_places_in_a_free_span_and_undoes_with_lift()
    {
        JsonObject item = Json("""{"id":"@@M@@","type":"titleClip","name":"t","recordIn":20,"recordOut":30,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""".Replace("@@M@@", Id(FRESH)));
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("placeOnTop", ("trackId", Id(V)), ("item", item)));
        inverse[0]["type"]!.GetValue<string>().Should().Be("lift");
        doc.Tracks[0].Items.Should().Contain(i => i.Id == FRESH);
    }

    [Fact]
    public void AddTrack_inserts_a_track_and_undoes_with_removeTrack()
    {
        JsonObject track = Json("""{"id":"@@M@@","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""".Replace("@@M@@", Id(FRESH)));
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("addTrack", ("index", 2L), ("track", track)));
        inverse[0]["type"]!.GetValue<string>().Should().Be("removeTrack");
        doc.Tracks.Should().HaveCount(3);
        doc.Tracks[2].Id.Should().Be(FRESH);
    }

    [Fact]
    public void ApplyBatch_returns_the_final_document_and_each_inverse_program()
    {
        EditTimeline doc = BaseDoc();
        string before = Serialize(doc);
        List<JsonObject> program =
        [
            Op("setProperty", ("itemId", Id(V1)), ("key", "name"), ("value", "Opening")),
            Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 2L)),
            Op("addMarker", ("marker", Json("""{"id":"@@M@@","frame":12,"name":"beat","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH))))),
        ];

        OpBatchResult batch = _sut.ApplyBatch(doc, program);

        batch.Applied.Should().BeTrue(batch.Refusal?.Message);
        batch.Inverses!.Should().HaveCount(3);
        Serialize(doc).Should().Be(before);

        OpBatchResult restored = _sut.ApplyBatch(batch.Document!, batch.UndoProgram);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(before);
    }

    [Fact]
    public void ApplyCuts_compiles_keep_spans_into_blade_and_extract_and_undoes()
    {
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, Media(V1, 0, 300, 0)));
        string before = Serialize(doc);

        int minted = 500;
        OpApplyResult cut = _sut.ApplyCuts(doc, [new EditProposalCut(V1, 2.0, 3.0)], 30, () => G(minted++));

        cut.Applied.Should().BeTrue(cut.Refusal?.Message);
        ItemOn(cut.Document!, V, V1).Should().NotBeNull();
        cut.Document!.Tracks[0].Items.Select(i => (i.RecordIn, i.RecordOut)).Should().Equal((0L, 60L), (60L, 270L));

        OpBatchResult restored = _sut.ApplyBatch(cut.Document!, cut.Inverse!);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(before);
    }

    [Fact]
    public void Blade_refuses_a_non_canonical_spelling_of_an_existing_item_id()
    {
        string upper = V1.ToString().ToUpperInvariant();
        ExpectRefused(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 14L), ("newItemId", upper))).Message.Should().Contain("already in use");
    }

    [Fact]
    public void Blade_normalises_a_non_canonical_new_item_id_so_the_inverse_finds_it()
    {
        string upper = FRESH.ToString().ToUpperInvariant();
        (EditTimeline doc, IReadOnlyList<JsonObject> inverse) = RoundTrip(BaseDoc(), Op("blade", ("itemId", Id(V2)), ("atFrame", 14L), ("newItemId", upper)), 2);
        doc.Tracks[0].Items.Should().Contain(i => i.Id == FRESH);
        inverse[0]["itemId"]!.GetValue<string>().Should().Be(Id(FRESH));
    }

    [Fact]
    public void AddTrack_refuses_a_non_canonical_spelling_of_an_existing_track_id()
    {
        string upper = V.ToString().ToUpperInvariant();
        JsonObject track = Json("""{"id":"@@M@@","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""".Replace("@@M@@", upper));
        ExpectRefused(BaseDoc(), Op("addTrack", ("index", 2L), ("track", track))).Message.Should().Contain("already in use");
    }

    [Fact]
    public void Trim_refuses_a_delta_that_overflows_the_frame_range()
    {
        PrimitiveRefusal refusal = ExpectRefused(BaseDoc(), Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", long.MaxValue)));
        refusal.Reason.Should().Be(PrimitiveRefusalReason.Overflow);
    }

    [Fact]
    public void AddMarker_refuses_an_index_that_truncates_into_range()
    {
        JsonObject marker = Json("""{"id":"@@M@@","frame":15,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addMarker", ("marker", marker), ("index", 1L << 32))).Message.Should().Contain("0..2");
    }

    [Fact]
    public void AddTrack_refuses_an_index_that_truncates_into_range()
    {
        JsonObject track = Json("""{"id":"@@M@@","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""".Replace("@@M@@", Id(FRESH)));
        ExpectRefused(BaseDoc(), Op("addTrack", ("index", 1L << 32), ("track", track))).Message.Should().Contain("between 0 and");
    }

    [Fact]
    public void Blade_on_a_transition_is_a_typed_refusal()
    {
        Guid t = G(20);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, Media(V1, 0, 30), new Transition(t, "T", 30, 40, "dissolve"), Media(V2, 40, 60)));
        PrimitiveRefusal refusal = ExpectRefused(doc, Op("blade", ("itemId", Id(t)), ("atFrame", 35L), ("newItemId", Id(FRESH))));
        refusal.Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
        refusal.Message.Should().Contain("transition");
    }

    [Fact]
    public void Blade_next_to_a_transition_is_a_typed_refusal()
    {
        Guid t = G(20);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, Media(V1, 0, 30), new Transition(t, "T", 30, 40, "dissolve"), Media(V2, 40, 60)));
        ExpectRefused(doc, Op("blade", ("itemId", Id(V1)), ("atFrame", 15L), ("newItemId", Id(FRESH)))).Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
        ExpectRefused(doc, Op("blade", ("itemId", Id(V2)), ("atFrame", 50L), ("newItemId", Id(FRESH)))).Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
    }

    [Fact]
    public void Blade_and_trim_on_a_multicam_clip_are_typed_refusals()
    {
        Guid mc = G(30);
        Guid angle = G(31);
        MulticamClip clip = new(mc, "mc", 0, 30, [new MulticamAngle(angle, "A", new AssetRef(AssetRefKind.ProjectFile, FILE))], angle);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, clip));

        ExpectRefused(doc, Op("blade", ("itemId", Id(mc)), ("atFrame", 10L), ("newItemId", Id(FRESH)))).Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
        ExpectRefused(doc, Op("trim", ("itemId", Id(mc)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 5L))).Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
    }

    [Fact]
    public void ApplyCuts_refuses_a_cut_whose_clip_is_gone()
    {
        OpApplyResult result = _sut.ApplyCuts(BaseDoc(), [new EditProposalCut(G(999), 1.0, 2.0)], 30, () => FRESH);
        result.Applied.Should().BeFalse();
        result.Refusal!.Message.Should().Contain("no longer on the timeline");
    }

    [Fact]
    public void ApplyCuts_refuses_a_cut_only_partly_in_one_clip()
    {
        MediaClip left = new(V1, "v1", 0, 150, new AssetRef(AssetRefKind.ProjectFile, FILE), SourceIn: 0);
        MediaClip right = new(FRESH, "v1b", 150, 300, new AssetRef(AssetRefKind.ProjectFile, FILE), SourceIn: 150);
        EditTimeline doc = Timeline(TrackOf(V, TrackKind.Video, left, right));

        OpApplyResult result = _sut.ApplyCuts(doc, [new EditProposalCut(V1, 4.0, 6.0)], 30, () => G(600));
        result.Applied.Should().BeFalse();
        result.Refusal!.Message.Should().Contain("no longer all in one clip");
    }

    [Fact]
    public void Every_covered_op_returns_an_inverse_that_replays_exactly()
    {
        JsonObject[] ops =
        [
            Op("extract", ("itemId", Id(V2))),
            Op("trim", ("itemId", Id(V1)), ("edge", "out"), ("mode", "ripple"), ("deltaFrames", 4L)),
            Op("blade", ("itemId", Id(V2)), ("atFrame", 14L), ("newItemId", Id(FRESH))),
            Op("setProperty", ("itemId", Id(V1)), ("key", "name"), ("value", "Renamed")),
            Op("addMarker", ("marker", Json("""{"id":"@@M@@","frame":12,"name":"m","color":null,"note":null,"durationFrames":null}""".Replace("@@M@@", Id(G(500)))))),
            Op("setMarker", ("markerId", Id(M1)), ("patch", Json("""{"name":"Intro"}"""))),
            Op("removeMarker", ("markerId", Id(M2))),
            Op("placeOnTop", ("trackId", Id(V)), ("item", Json("""{"id":"@@M@@","type":"titleClip","name":"t","recordIn":20,"recordOut":30,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""".Replace("@@M@@", Id(G(501)))))),
            Op("addTrack", ("index", 2L), ("track", Json("""{"id":"@@M@@","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""".Replace("@@M@@", Id(G(502)))))) ,
        ];

        foreach (JsonObject op in ops)
        {
            string before = Serialize(BaseDoc());
            OpApplyResult result = _sut.Apply(BaseDoc(), op);
            result.Applied.Should().BeTrue(result.Refusal?.Message);
            OpBatchResult restored = _sut.ApplyBatch(result.Document!, result.Inverse!);
            restored.Applied.Should().BeTrue(restored.Refusal?.Message);
            Serialize(restored.Document!).Should().Be(before);
        }
    }

    [Fact]
    public void An_unsupported_op_is_a_typed_refusal_not_an_exception()
    {
        OpApplyResult result = _sut.Apply(BaseDoc(), Op("insertUnsupported"));
        result.Applied.Should().BeFalse();
        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.UnsupportedOp);
    }

    [Fact]
    public void ApplyBatch_creates_a_track_and_adds_items_to_it_in_the_same_batch()
    {
        Guid newTrack = G(503);
        Guid itemId = G(504);
        JsonObject track = Json($$"""{"id":"{{Id(newTrack)}}","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""");
        JsonObject item = Json($$"""{"id":"{{Id(itemId)}}","type":"titleClip","name":"t","recordIn":0,"recordOut":10,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""");
        List<JsonObject> program =
        [
            Op("addTrack", ("index", 2L), ("track", track)),
            Op("insert", ("trackId", Id(newTrack)), ("index", 0L), ("item", item)),
        ];
        string before = Serialize(BaseDoc());

        OpBatchResult batch = _sut.ApplyBatch(BaseDoc(), program);

        batch.Applied.Should().BeTrue(batch.Refusal?.Message);
        EditTimeline doc = batch.Document!;
        doc.Tracks.Should().HaveCount(3);
        doc.Tracks[2].Id.Should().Be(newTrack);
        doc.Tracks[2].Items.Should().ContainSingle().Which.Id.Should().Be(itemId);

        OpBatchResult restored = _sut.ApplyBatch(doc, batch.UndoProgram);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(before);
    }

    [Fact]
    public void ApplyBatch_creates_a_track_and_appends_items_to_it_in_the_same_batch()
    {
        Guid newTrack = G(505);
        Guid itemId = G(506);
        JsonObject track = Json($$"""{"id":"{{Id(newTrack)}}","kind":"audio","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""");
        JsonObject item = Json($$"""{"id":"{{Id(itemId)}}","type":"mediaClip","name":"a","recordIn":0,"recordOut":10,"assetRef":{"kind":"projectFile","projectFileId":"{{Id(FILE)}}"},"sourceIn":0}""");
        List<JsonObject> program =
        [
            Op("addTrack", ("index", 2L), ("track", track)),
            Op("append", ("trackId", Id(newTrack)), ("item", item)),
        ];
        string before = Serialize(BaseDoc());

        OpBatchResult batch = _sut.ApplyBatch(BaseDoc(), program);

        batch.Applied.Should().BeTrue(batch.Refusal?.Message);
        batch.Document!.Tracks[2].Items.Should().ContainSingle().Which.Id.Should().Be(itemId);

        OpBatchResult restored = _sut.ApplyBatch(batch.Document, batch.UndoProgram);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(before);
    }

    [Fact]
    public void ApplyBatch_names_an_unknown_track_on_an_add_items_op_instead_of_inexactinverse()
    {
        Guid missing = G(507);
        JsonObject track = Json($$"""{"id":"{{Id(G(508))}}","kind":"video","name":"New lane","height":64,"locked":false,"enabled":true,"mute":false,"solo":false,"items":[]}""");
        JsonObject item = Json($$"""{"id":"{{Id(G(509))}}","type":"titleClip","name":"t","recordIn":0,"recordOut":10,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""");
        List<JsonObject> program =
        [
            Op("addTrack", ("index", 2L), ("track", track)),
            Op("insert", ("trackId", Id(missing)), ("index", 0L), ("item", item)),
        ];

        OpBatchResult batch = _sut.ApplyBatch(BaseDoc(), program);

        batch.Applied.Should().BeFalse();
        batch.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.UnknownTrack);
        batch.Refusal.Reason.Should().NotBe(PrimitiveRefusalReason.InexactInverse);
        batch.Refusal.Op.Should().Be("insert");
        batch.Refusal.Message.Should().Contain(Id(missing));
        batch.Refusal.Message.Should().Contain("addTrack");
    }

    [Fact]
    public void ApplyBatch_leaves_the_single_op_insert_path_unchanged()
    {
        Guid newTrack = G(510);
        Guid itemId = G(511);
        EditTimeline withTrack = Timeline(
            TrackOf(V, TrackKind.Video, Title(V1, 0, 10)),
            new Track(newTrack, TrackKind.Video, "New lane", null, 64, false, true, false, false, null, []));
        JsonObject item = Json($$"""{"id":"{{Id(itemId)}}","type":"titleClip","name":"t","recordIn":0,"recordOut":10,"text":"x","fontSize":32,"fontFamily":"Inter","color":"#ffffff","enabled":true}""");

        OpApplyResult result = _sut.Apply(withTrack, Op("insert", ("trackId", Id(newTrack)), ("index", 0L), ("item", item)));

        result.Applied.Should().BeTrue(result.Refusal?.Message);
        result.Document!.Tracks.Should().HaveCount(2);
        result.Document.Tracks[1].Items.Should().ContainSingle().Which.Id.Should().Be(itemId);
        result.Inverse!.Should().ContainSingle().Which["type"]!.GetValue<string>().Should().Be("lift");

        OpBatchResult restored = _sut.ApplyBatch(result.Document, result.Inverse!);
        restored.Applied.Should().BeTrue(restored.Refusal?.Message);
        Serialize(restored.Document!).Should().Be(Serialize(withTrack));
    }
}
