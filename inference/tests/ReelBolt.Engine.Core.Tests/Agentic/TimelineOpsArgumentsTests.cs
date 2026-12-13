using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineOpsArgumentsTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static List<JsonObject> Ops(params string[] json) => [.. json.Select(j => JsonNode.Parse(j)!.AsObject())];

    [Fact]
    public void The_catalogue_has_thirty_four_ops_and_the_cap_is_the_change_set_cap()
    {
        TimelineOpsArguments.OpTypes.Should().HaveCount(34).And.Contain(["insert", "setBus", "addMarker"]);
        TimelineOpsArguments.MaxOpsPerCall.Should().Be(TimelineActionCap.MaxActionsPerChangeSet);
    }

    [Fact]
    public void An_array_of_op_objects_is_read_as_json_objects_from_an_element_a_node_or_a_plain_value()
    {
        TimelineOpsArguments.TryReadOps(Json("[{\"type\":\"addMarker\"}]"), 1000, out List<JsonObject>? fromElement, out _, out _).Should().BeTrue();
        TimelineOpsArguments.TryReadOps(JsonNode.Parse("[{\"type\":\"lift\"}]"), 1000, out List<JsonObject>? fromNode, out _, out _).Should().BeTrue();
        TimelineOpsArguments.TryReadOps(new[] { new { type = "join" } }, 1000, out List<JsonObject>? fromValue, out _, out _).Should().BeTrue();

        fromElement!.Single()["type"]!.GetValue<string>().Should().Be("addMarker");
        fromNode!.Single()["type"]!.GetValue<string>().Should().Be("lift");
        fromValue!.Single()["type"]!.GetValue<string>().Should().Be("join");
    }

    [Fact]
    public void A_missing_ops_argument_is_required()
    {
        TimelineOpsArguments.TryReadOps(null, 1000, out List<JsonObject>? ops, out string? error, out bool tooLarge).Should().BeFalse();

        ops.Should().BeNull();
        error.Should().Be("ops is required: an array of edit ops");
        tooLarge.Should().BeFalse();
    }

    [Fact]
    public void An_argument_over_the_byte_limit_is_too_large_and_one_at_the_limit_is_not()
    {
        string text = "[{\"type\":\"addMarker\"}]";

        TimelineOpsArguments.TryReadOps(Json(text), text.Length - 1, out _, out string? error, out bool tooLarge).Should().BeFalse();
        tooLarge.Should().BeTrue();
        error.Should().BeNull();
        TimelineOpsArguments.TryReadOps(Json(text), text.Length, out _, out _, out bool atLimit).Should().BeTrue();
        atLimit.Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"type\":\"lift\"}", "ops must be an array of edit ops")]
    [InlineData("[{\"type\":\"lift\"},3]", "ops[1] must be an op object")]
    [InlineData("[\"lift\"]", "ops[0] must be an op object")]
    public void A_malformed_ops_argument_says_where(string json, string expected)
    {
        TimelineOpsArguments.TryReadOps(Json(json), 1000, out List<JsonObject>? ops, out string? error, out _).Should().BeFalse();

        ops.Should().BeNull();
        error.Should().Be(expected);
    }

    [Fact]
    public void Check_passes_a_batch_of_known_ops()
    {
        TimelineOpsArguments.Check(Ops("{\"type\":\"addMarker\"}", "{\"type\":\"lift\"}")).Should().BeNull();
    }

    [Fact]
    public void Check_refuses_an_empty_batch()
    {
        TimelineOpsArguments.Check([]).Should().Be(new TimelineOpsRefusal("invalid_argument", "NO_OPS", "ops must carry at least one edit op"));
    }

    [Fact]
    public void Check_refuses_a_batch_over_the_cap_before_looking_at_the_types()
    {
        List<JsonObject> ops = [.. Enumerable.Repeat("{\"nope\":1}", 201).Select(j => JsonNode.Parse(j)!.AsObject())];

        TimelineOpsArguments.Check(ops).Should().Be(
            new TimelineOpsRefusal("action_cap", "ACTION_CAP", "at most 200 edit ops may be applied in one call, found 201"));
        TimelineOpsArguments.Check([.. ops.Take(200).Select(_ => JsonNode.Parse("{\"type\":\"lift\"}")!.AsObject())]).Should().BeNull();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":5}")]
    [InlineData("{\"type\":\"\"}")]
    public void Check_refuses_an_op_with_no_string_type_and_names_its_index(string bad)
    {
        TimelineOpsArguments.Check(Ops("{\"type\":\"lift\"}", bad)).Should().Be(
            new TimelineOpsRefusal("invalid_argument", "INVALID_ARGUMENT", "ops[1] must be an object with a string type", "ops[1]"));
    }

    [Fact]
    public void Check_refuses_an_op_outside_the_catalogue()
    {
        TimelineOpsArguments.Check(Ops("{\"type\":\"explode\"}")).Should().Be(
            new TimelineOpsRefusal("invalid_argument", "UNKNOWN_OP", "'explode' is not a member of the closed 34-op catalogue", "ops[0]"));
    }

    [Fact]
    public void The_stale_answer_carries_both_revisions_and_the_conflict_status()
    {
        JsonObject o = JsonNode.Parse(TimelineOpsAnswers.OpsStale(7, 5))!.AsObject();

        o["error"]!.GetValue<string>().Should().Be("conflict");
        o["status"]!.GetValue<int>().Should().Be(409);
        o["code"]!.GetValue<string>().Should().Be("STALE_REVISION");
        o["currentRevision"]!.GetValue<int>().Should().Be(7);
        o["baseRevision"]!.GetValue<int>().Should().Be(5);
        o["message"]!.GetValue<string>().Should().Be("The timeline is at revision 7, not the 5 this edit was made from. Re-read it, then retry.");
    }

    [Fact]
    public void The_too_large_answer_fences_its_detail_and_names_the_limit()
    {
        JsonObject o = JsonNode.Parse(TimelineOpsAnswers.OpsTooLarge("OPS_TOO_LARGE", "big", "opsBytes", 4096))!.AsObject();

        o["status"]!.GetValue<int>().Should().Be(413);
        o["error"]!.GetValue<string>().Should().Be("too_large");
        o["code"]!.GetValue<string>().Should().Be("OPS_TOO_LARGE");
        o["detail"]!.GetValue<string>().Should().Be("<untrusted>big</untrusted>");
        o["opsBytes"]!.GetValue<int>().Should().Be(4096);
    }

    [Fact]
    public void The_coded_failure_has_a_path_only_when_given()
    {
        JsonNode.Parse(TimelineOpsAnswers.OpsFail("conflict", "CHANGE_SET_BUSY", "moved"))!.AsObject().ContainsKey("path").Should().BeFalse();
        JsonNode.Parse(TimelineOpsAnswers.OpsFail("invalid_argument", "X", "d", "ops[2]"))!["path"]!.GetValue<string>().Should().Be("ops[2]");
        TimelineOpsAnswers.OpsFail(new TimelineOpsRefusal("e", "C", "d", "p")).Should().Be(TimelineOpsAnswers.OpsFail("e", "C", "d", "p"));
    }
}
