using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;
using static ReelBolt.Engine.Core.Tests.Agentic.TimelineActionTestKit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineActionCapTests
{
    [Fact]
    public void The_cap_is_two_hundred_units_and_answers_one_refusal_code()
    {
        TimelineActionCap.MaxActionsPerChangeSet.Should().Be(200);
        TimelineActionCap.ActionCapCode.Should().Be("action_cap");
    }

    [Fact]
    public void A_list_tool_spends_one_unit_per_id_and_never_less_than_one()
    {
        TimelineActionCap.Units(Action(TimelineActionKind.KeepSpans, "l1", "l2", "l3")).Should().Be(3);
        TimelineActionCap.Units(Action(TimelineActionKind.KeepSpans)).Should().Be(1);
    }

    [Fact]
    public void Every_other_kind_spends_one_unit_whatever_its_ids()
    {
        TimelineActionCap.Units(Action(TimelineActionKind.RemoveItem, "c1", "c2", "c3")).Should().Be(1);
        TimelineActionCap.Units(Action(TimelineActionKind.AddNote)).Should().Be(1);
    }

    [Fact]
    public void The_layer_cap_error_is_rewritten_to_the_mcp_code_and_other_fields_are_kept()
    {
        string answer = new JsonObject { ["ok"] = false, ["error"] = "too_many_actions", ["max"] = 200 }.ToJsonString();

        JsonObject result = JsonNode.Parse(TimelineActionCap.NormalizeCap(answer))!.AsObject();

        result["error"]!.GetValue<string>().Should().Be("action_cap");
        result["ok"]!.GetValue<bool>().Should().BeFalse();
        result["max"]!.GetValue<int>().Should().Be(200);
    }

    [Theory]
    [InlineData("{\"ok\":true}")]
    [InlineData("{\"ok\":false,\"error\":\"busy\"}")]
    [InlineData("{\"ok\":false,\"error\":\"too_many_actions_extra\"}")]
    [InlineData("[\"too_many_actions\"]")]
    [InlineData("too_many_actions but not json")]
    [InlineData("{\"error\":")]
    public void Anything_else_is_returned_unchanged(string text) =>
        TimelineActionCap.NormalizeCap(text).Should().Be(text);
}
