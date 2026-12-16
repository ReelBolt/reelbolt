using AwesomeAssertions;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiDegradedSummaryTests
{
    private const string Secret = "test-not-a-key";

    [Fact]
    public void A_usable_document_has_no_degraded_summary()
    {
        var config = AiConfig.ParseLenient("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":null,"apiKey":"k"}}}""");

        config.DegradedSummary().Should().BeNull();
    }

    [Theory]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"sora","endpoint":"https://x.example/","model":"m","apiKey":"test-not-a-key"}}}""", "voice: ")]
    [InlineData("""{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"","model":"m","apiKey":"test-not-a-key"}}}""", "video: ")]
    [InlineData("""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"http://example.com/","brokerToken":"test-not-a-key"}}""", "video: ")]
    [InlineData("""{"voice":{"mode":"key","provider":null,"capUsd":null,"keyUnavailable":true}}""", "voice: key ")]
    [InlineData("""{"transcription":{"endpoint":"https://api.example.test/","model":"whisper-1","apiKey":"test-not-a-key","keyUnavailable":true}}""", "transcription: ")]
    public void A_degraded_part_is_named_with_its_reason_and_never_carries_the_key(string document, string expectedPart)
    {
        var config = AiConfig.ParseLenient(document);

        var summary = config.DegradedSummary();

        summary.Should().NotBeNull();
        summary.Should().Contain(expectedPart);
        summary!.Length.Should().BeGreaterThan(expectedPart.Length);
        summary.Should().NotContain(Secret);
        summary.Should().NotContain("not-a-key");
    }
}
