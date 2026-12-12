using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class LocalTimelineToolCatalogTests
{
    [Fact]
    public void The_hosted_only_set_is_closed()
    {
        LocalTimelineToolCatalog.HostedOnly.Should().BeEquivalentTo(
        [
            "AskSpecialist",
            "CreateEditTimelineFromRun",
            "RenderTimeline",
            "GetTimelineRender",
            "FollowSubject",
            "ApplyRegionEffect",
            "PinScreen"
        ]);
        LocalTimelineToolCatalog.IsHostedOnly("ReadTimeline").Should().BeFalse();
        LocalTimelineToolCatalog.IsHostedOnly("ApplyTimelineChanges").Should().BeFalse();
    }

    [Theory]
    [InlineData("AskSpecialist")]
    [InlineData("CreateEditTimelineFromRun")]
    [InlineData("RenderTimeline")]
    [InlineData("GetTimelineRender")]
    [InlineData("FollowSubject")]
    [InlineData("ApplyRegionEffect")]
    [InlineData("PinScreen")]
    public void A_hosted_only_tool_answers_not_available_locally(string tool)
    {
        JsonObject answer = JsonNode.Parse(LocalTimelineToolCatalog.Unavailable(tool))!.AsObject();

        answer["ok"]!.GetValue<bool>().Should().BeFalse();
        answer["error"]!.GetValue<string>().Should().Be("not_available_locally");
        answer["tool"]!.GetValue<string>().Should().Be(tool);
        answer["message"]!.GetValue<string>().Should().Contain(tool);
    }
}
