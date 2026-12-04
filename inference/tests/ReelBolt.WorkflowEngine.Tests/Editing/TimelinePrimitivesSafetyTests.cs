using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Editing;

/// <summary>
/// The primitives never throw (Security conditions on S02): an unexpected failure is an Internal refusal, an item the port does
/// not model is UnsupportedItem, and a frame computation that leaves the 64-bit range is an Overflow refusal.
/// </summary>
public class TimelinePrimitivesSafetyTests
{
    private const string V = "11111111-2222-4333-8444-555555555501";
    private const string C1 = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee01";
    private const string C3 = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee03";

    private readonly TimelinePrimitives _sut = new();

    [Fact]
    public void An_unexpected_failure_is_an_Internal_refusal_not_an_exception()
    {
        PrimitiveResult result = _sut.AddKeyframes(Document(), C3, false, "gainDb", new ThrowingKeys());

        result.Applied.Should().BeFalse();
        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.Internal);
    }

    [Fact]
    public void A_compound_clip_insert_is_refused_as_unsupported()
    {
        JsonObject compound = Clip("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee08", 250, 270);
        compound["type"] = "compoundClip";
        compound["sequenceId"] = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee09";
        compound.Remove("assetRef");

        PrimitiveResult result = _sut.InsertClip(Document(), V, compound);

        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.UnsupportedItem);
    }

    [Fact]
    public void A_ripple_that_overflows_the_frame_range_is_an_Overflow_refusal()
    {
        // The last clip ends at long.MaxValue; inserting flush before it must shift it past the range.
        JsonObject doc = DocumentNode();
        JsonObject last = doc["tracks"]![0]!["items"]![2]!.AsObject();
        last["recordOut"] = long.MaxValue;
        EditTimeline timeline = JsonSerializer.Deserialize<EditTimeline>(doc.ToJsonString(), EditTimelineJson.Options)!;

        PrimitiveResult result = _sut.InsertClip(timeline, V, Clip("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee08", 100, 120));

        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.Overflow);
    }

    [Fact]
    public void Fades_whose_sum_overflows_are_an_Overflow_refusal()
    {
        JsonObject item = Clip("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeee08", 250, 270);
        item["fadeInFrames"] = long.MaxValue;
        item["fadeOutFrames"] = 5;

        PrimitiveResult result = _sut.InsertClip(Document(), V, item);

        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.Overflow);
    }

    [Fact]
    public void A_transition_whose_frames_overflow_is_an_Overflow_refusal()
    {
        JsonObject transition = new() { ["id"] = "bbbbbbbb-bbbb-4ccc-8ddd-eeeeeeeeee01", ["name"] = "T", ["transitionType"] = "dissolve" };

        PrimitiveResult result = _sut.AddTransition(Document(), C1, transition, long.MaxValue, long.MaxValue);

        result.Applied.Should().BeFalse();
        result.Refusal!.Reason.Should().Be(PrimitiveRefusalReason.Overflow);
    }

    [Fact]
    public void A_ripple_shifts_a_flash_generator_opacity_keys_with_the_clip()
    {
        JsonObject flash = JsonNode.Parse("""
            {"id":"g1","type":"generatorClip","name":"Flash","recordIn":10,"recordOut":20,
             "opacity":{"value":1,"keys":[{"frame":10,"value":1,"interp":"linear"},{"frame":18,"value":0,"interp":"easeOutQuad"}]}}
            """)!.AsObject();

        TimelinePrimitives.ShiftItem(flash, 5);

        flash["recordIn"]!.GetValue<long>().Should().Be(15);
        flash["opacity"]!["keys"]!.AsArray().Select(k => k!["frame"]!.GetValue<long>()).Should().Equal(15, 23);
    }

    [Fact]
    public void A_ripple_shifts_every_insert_plate_quad_key_with_the_clip()
    {
        JsonObject insert = JsonNode.Parse("""
            {"id":"i1","type":"insertClip","name":"Insert","recordIn":0,"recordOut":100,
             "quad":{"value":{},"keys":[{"frame":0,"value":{},"interp":"linear"}]},
             "plates":[{"quad":{"value":{},"keys":[{"frame":0,"value":{},"interp":"linear"},{"frame":1,"value":{},"interp":"linear"}]}},
                       {"quad":{"value":{},"keys":[{"frame":4,"value":{},"interp":"linear"}]}}]}
            """)!.AsObject();

        TimelinePrimitives.ShiftItem(insert, 7);

        insert["quad"]!["keys"]![0]!["frame"]!.GetValue<long>().Should().Be(7);
        insert["plates"]![0]!["quad"]!["keys"]!.AsArray().Select(k => k!["frame"]!.GetValue<long>()).Should().Equal(7, 8);
        insert["plates"]![1]!["quad"]!["keys"]![0]!["frame"]!.GetValue<long>().Should().Be(11);
    }

    private static JsonObject Clip(string id, long recordIn, long recordOut) => new()
    {
        ["id"] = id,
        ["type"] = "mediaClip",
        ["name"] = "Clip",
        ["recordIn"] = recordIn,
        ["recordOut"] = recordOut,
        ["assetRef"] = new JsonObject { ["kind"] = "projectFile", ["projectFileId"] = "7d3c2b1a-0f9e-4d8c-b7a6-5f4e3d2c1b01" },
        ["sourceIn"] = 0,
        ["playbackRate"] = 1,
        ["enabled"] = true,
    };

    private static EditTimeline Document() => JsonSerializer.Deserialize<EditTimeline>(DocumentNode().ToJsonString(), EditTimelineJson.Options)!;

    private static JsonObject DocumentNode()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "web/lib/editing/__fixtures__/contract/primitive-ripple-remove.json");
            if (File.Exists(candidate))
            {
                return JsonNode.Parse(File.ReadAllText(candidate))!["document"]!.AsObject();
            }
        }

        throw new FileNotFoundException("primitive-ripple-remove.json not found above the test output directory");
    }

    private sealed class ThrowingKeys : IReadOnlyList<KeyframeSpec>
    {
        public int Count => 1;

        public KeyframeSpec this[int index] => throw new NotSupportedException("boom");

        public IEnumerator<KeyframeSpec> GetEnumerator() => throw new NotSupportedException("boom");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
