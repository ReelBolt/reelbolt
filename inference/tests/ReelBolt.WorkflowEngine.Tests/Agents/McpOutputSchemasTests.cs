using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Assistant;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Agents;

/// <summary>F10: the output schemas are loose and fail safe; the structured result is built only from a valid object.</summary>
public class McpOutputSchemasTests
{
    [Fact]
    public void Every_published_schema_is_an_object_that_allows_additional_properties()
    {
        McpOutputSchemas.ToolNames.Should().NotBeEmpty();
        foreach (string name in McpOutputSchemas.ToolNames)
        {
            JsonElement schema = McpOutputSchemas.For(name)!.Value;
            schema.GetProperty("type").GetString().Should().Be("object", name);
            schema.GetProperty("additionalProperties").GetBoolean().Should().BeTrue(name);
            schema.TryGetProperty("required", out _).Should().BeFalse($"{name}: nothing is required, so a refusal still validates");
        }
    }

    [Fact]
    public void A_tool_with_no_schema_and_text_that_is_not_json_give_no_structured_content()
    {
        McpOutputSchemas.TryBuildStructured("ListAgents", "{}", out _).Should().BeFalse();
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "plain words", out _).Should().BeFalse();
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "42", out _).Should().BeFalse();
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "", out _).Should().BeFalse();
    }

    [Fact]
    public void A_result_that_contradicts_its_schema_is_text_only_and_unknown_fields_are_fine()
    {
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "{\"balance\":\"lots\"}", out _).Should().BeFalse("balance is a number");
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "{\"balance\":12.5,\"somethingNew\":[1,2]}", out _).Should().BeTrue();
        McpOutputSchemas.TryBuildStructured("GetCreditBalance", "{\"error\":\"no workspace\"}", out _).Should().BeTrue("a refusal is a valid object");
    }

    [Fact]
    public void A_top_level_array_is_wrapped_as_items_and_its_elements_are_checked()
    {
        McpOutputSchemas.TryBuildStructured("ListProjects", "[{\"id\":\"a\",\"name\":\"X\",\"tags\":[]}]", out System.Text.Json.Nodes.JsonObject ok).Should().BeTrue();
        ok["items"]!.AsArray().Should().HaveCount(1);
        McpOutputSchemas.TryBuildStructured("ListProjects", "[]", out _).Should().BeTrue();
        McpOutputSchemas.TryBuildStructured("ListProjects", "[{\"name\":7}]", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("plain words")]
    [InlineData("42")]
    [InlineData("[1,2]")]
    [InlineData("{\"balance\":\"lots\"}")]
    [InlineData("")]
    public void A_result_that_is_not_valid_still_gets_structured_content_that_conforms_to_the_schema(string text)
    {
        foreach (string tool in McpOutputSchemas.ToolNames)
        {
            System.Text.Json.Nodes.JsonObject structured = McpOutputSchemas.BuildStructured(tool, text)!;

            LooseJsonSchema.IsValid(McpOutputSchemas.For(tool)!.Value, structured).Should().BeTrue(tool);
            // A result the schema accepts is sent as it is; any other is sent as { text }.
            if (!McpOutputSchemas.TryBuildStructured(tool, text, out _))
                structured["text"]!.GetValue<string>().Should().Be(text, tool);
        }
    }

    [Fact]
    public void A_valid_result_is_structured_as_it_is_and_a_tool_with_no_schema_gets_none()
    {
        McpOutputSchemas.BuildStructured("GetCreditBalance", "[1,2]")!["text"]!.GetValue<string>().Should().Be("[1,2]", "only a list tool takes an array");
        McpOutputSchemas.BuildStructured("GetCreditBalance", "{\"balance\":12.5}")!.ToJsonString().Should().Be("{\"balance\":12.5}");
        McpOutputSchemas.BuildStructured("ListProjects", "[]")!["items"]!.AsArray().Should().BeEmpty();
        McpOutputSchemas.BuildStructured("ListAgents", "{}").Should().BeNull();
    }
}
