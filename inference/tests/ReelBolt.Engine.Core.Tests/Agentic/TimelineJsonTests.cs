using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineJsonTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void A_property_is_found_ignoring_case_and_missing_is_null()
    {
        JsonElement o = Json("{\"Width\":5}");

        TimelineJson.Property(o, "width")!.Value.GetInt32().Should().Be(5);
        TimelineJson.Property(o, "height").Should().BeNull();
    }

    [Fact]
    public void A_number_is_read_only_from_a_number_property()
    {
        JsonElement o = Json("{\"a\":2.5,\"b\":\"2\"}");

        TimelineJson.TryNumber(o, "a", out double a).Should().BeTrue();
        a.Should().Be(2.5);
        TimelineJson.TryNumber(o, "b", out double b).Should().BeFalse();
        b.Should().Be(0);
        TimelineJson.TryNumber(o, "c", out _).Should().BeFalse();
    }
}
