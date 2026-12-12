using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineStagedSetTests
{
    private static string Fixture()
    {
        TimelineAction first = TimelineActionTestKit.Action(TimelineActionKind.AddNote);
        TimelineAction second = TimelineActionTestKit.Action(TimelineActionKind.RemoveItem, "i1");
        return new JsonObject
        {
            ["mcpActions"] = JsonSerializer.SerializeToNode(new[] { first, second }, TimelineStagedSet.StagedJson),
            ["mcpBound"] = JsonSerializer.SerializeToNode(new[] { new string?[] { null }, new string?[] { "i:11111111-1111-1111-1111-111111111111" } }, TimelineStagedSet.StagedJson),
            ["mcpSeq"] = JsonSerializer.SerializeToNode(new[] { 3, 5 }, TimelineStagedSet.StagedJson),
            ["mcpNextSeq"] = 6,
            ["mcpOps"] = new JsonArray(new JsonArray(new JsonObject { ["type"] = "setProperty" }, new JsonObject { ["type"] = "setProperty" })),
            ["mcpOpsAfterSeq"] = 4,
            ["mcpRevision"] = 4,
            ["mcpWrites"] = JsonSerializer.SerializeToNode(new[] { new DateTime(2026, 12, 9, 9, 58, 0, DateTimeKind.Utc) }, TimelineStagedSet.StagedJson)
        }.ToJsonString();
    }

    [Fact]
    public void Actions_bindings_and_sequences_are_read_back_from_the_stored_json()
    {
        string json = Fixture();

        TimelineStagedSet.StagedActionsOf(json).Select(a => a.Kind).Should().Equal(TimelineActionKind.AddNote, TimelineActionKind.RemoveItem);
        TimelineStagedSet.StagedBoundOf(json).Should().HaveCount(2);
        TimelineStagedSet.StagedSeqOf(json, 2).Should().Equal(3, 5);
        TimelineStagedSet.NextSeqOf(json, [3, 5]).Should().Be(6);
        TimelineStagedSet.OpsAfterSeqOf(json).Should().Be(4);
        List<List<JsonObject>> ops = TimelineStagedSet.StagedOpsOf(json);
        ops.Should().HaveCount(1);
        ops[0].Should().HaveCount(2);
        TimelineStagedSet.RevisionOf(json, TimelineStagedSet.StagedActionsOf(json), ops).Should().Be(4);
    }

    [Fact]
    public void A_sequence_list_of_the_wrong_length_falls_back_to_one_through_n()
    {
        string json = Fixture();

        TimelineStagedSet.StagedSeqOf(json, 3).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void A_set_from_before_the_order_record_puts_its_ops_after_its_actions()
    {
        string json = new JsonObject { ["mcpActions"] = new JsonArray() }.ToJsonString();

        TimelineStagedSet.OpsAfterSeqOf(json).Should().Be(int.MaxValue);
    }

    [Fact]
    public void Write_times_are_read_and_missing_or_broken_json_is_empty()
    {
        TimelineStagedSet.WriteTimes(Fixture()).Should().ContainSingle();
        TimelineStagedSet.WriteTimes(null).Should().BeEmpty();
        TimelineStagedSet.WriteTimes("not json").Should().BeEmpty();
    }

    [Fact]
    public void A_missing_next_sequence_is_one_past_the_highest()
    {
        TimelineStagedSet.NextSeqOf(null, []).Should().Be(1);
        TimelineStagedSet.NextSeqOf(null, [3, 7]).Should().Be(8);
    }
}
