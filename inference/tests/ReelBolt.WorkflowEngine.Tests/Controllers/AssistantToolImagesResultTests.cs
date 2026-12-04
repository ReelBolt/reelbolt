using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Controllers.Dto;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Controllers;

/// <summary>F11: the tool-call result carries frames as MCP image blocks next to the text block, and nothing else.</summary>
public class AssistantToolImagesResultTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void A_result_with_frames_serializes_text_then_image_blocks_without_unused_members()
    {
        AssistantToolCallResultDto dto = AssistantToolCallResultDto.TextWithImages("{}", [([1, 2, 3], "image/jpeg")]);

        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(dto, Web));
        JsonElement[] content = [.. doc.RootElement.GetProperty("content").EnumerateArray()];

        content.Should().HaveCount(2);
        content[0].GetProperty("type").GetString().Should().Be("text");
        content[0].TryGetProperty("data", out _).Should().BeFalse();
        content[1].GetProperty("type").GetString().Should().Be("image");
        content[1].GetProperty("data").GetString().Should().Be("AQID");
        content[1].GetProperty("mimeType").GetString().Should().Be("image/jpeg");
        content[1].TryGetProperty("text", out _).Should().BeFalse();
    }

    [Fact]
    public void A_plain_text_result_is_unchanged()
    {
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(AssistantToolCallResultDto.TextResult("hi"), Web));

        JsonElement block = doc.RootElement.GetProperty("content")[0];
        block.GetProperty("text").GetString().Should().Be("hi");
        block.TryGetProperty("data", out _).Should().BeFalse();
        block.TryGetProperty("mimeType", out _).Should().BeFalse();
    }
}
