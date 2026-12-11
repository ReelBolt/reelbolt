using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineSettingsReaderTests
{
    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void No_settings_is_valid_and_leaves_the_defaults_to_the_caller()
    {
        TimelineSettingsReader.TryReadSettings(null, out EditTimelineSettings? settings, out string? problem).Should().BeTrue();
        settings.Should().BeNull();
        problem.Should().BeNull();
        TimelineSettingsReader.TryReadSettings(Json("null"), out settings, out _).Should().BeTrue();
        settings.Should().BeNull();
    }

    [Fact]
    public void Full_settings_become_the_timeline_settings_with_the_reduced_rate_and_fit_by_default()
    {
        TimelineSettingsReader.TryReadSettings(Json("{\"width\":1920,\"height\":1080,\"fps\":29.97}"), out EditTimelineSettings? settings, out _).Should().BeTrue();

        settings.Should().Be(new EditTimelineSettings(1920, 1080, new Rational(2997, 100), 48000, new Rational(1, 1), AspectPolicy.Fit, 0));
    }

    [Fact]
    public void Keys_and_the_aspect_policy_are_read_case_insensitively()
    {
        TimelineSettingsReader.TryReadSettings(Json("{\"Width\":1080,\"HEIGHT\":1920,\"Fps\":30,\"AspectPolicy\":\"Fill\"}"), out EditTimelineSettings? settings, out _).Should().BeTrue();

        settings!.Rate.Should().Be(new Rational(30, 1));
        settings.AspectPolicy.Should().Be(AspectPolicy.Fill);
    }

    [Fact]
    public void A_plain_object_argument_is_serialised_and_read_like_json()
    {
        TimelineSettingsReader.TryReadSettings(new { width = 640, height = 360, fps = 24 }, out EditTimelineSettings? settings, out _).Should().BeTrue();

        (settings!.Width, settings.Height, settings.Rate).Should().Be((640, 360, new Rational(24, 1)));
    }

    [Theory]
    [InlineData("[1]", "settings must be an object with width, height and fps")]
    [InlineData("\"x\"", "settings must be an object with width, height and fps")]
    [InlineData("{\"width\":1,\"height\":1}", "settings needs a numeric width, height and fps")]
    [InlineData("{\"width\":\"1\",\"height\":1,\"fps\":30}", "settings needs a numeric width, height and fps")]
    [InlineData("{\"width\":1.5,\"height\":1,\"fps\":30}", "width and height must be whole numbers")]
    [InlineData("{\"width\":1,\"height\":3000000000,\"fps\":30}", "width and height must be whole numbers")]
    [InlineData("{\"width\":1,\"height\":1,\"fps\":30,\"aspectPolicy\":\"zoom\"}", "aspectPolicy must be fit, fill or stretch")]
    [InlineData("{\"width\":1,\"height\":1,\"fps\":30,\"aspectPolicy\":3}", "aspectPolicy must be fit, fill or stretch")]
    [InlineData("{\"width\":1,\"height\":1,\"fps\":0}", "fps must be above 0 and at most 120")]
    [InlineData("{\"width\":1,\"height\":1,\"fps\":121}", "fps must be above 0 and at most 120")]
    public void Bad_settings_are_refused_with_the_reason_the_hosted_tool_gives(string json, string expected)
    {
        TimelineSettingsReader.TryReadSettings(Json(json), out EditTimelineSettings? settings, out string? problem).Should().BeFalse();

        settings.Should().BeNull();
        problem.Should().Be(expected);
    }

    [Fact]
    public void An_argument_that_cannot_be_serialised_is_refused()
    {
        TimelineSettingsReader.TryReadSettings(new Action(() => { }), out _, out string? problem).Should().BeFalse();
        problem.Should().Be("settings must be an object with width, height and fps");
    }

    [Theory]
    [InlineData(30, 30, 1)]
    [InlineData(23.976, 2997, 125)]
    [InlineData(120, 120, 1)]
    [InlineData(0.001, 1, 1000)]
    public void The_frame_rate_is_a_reduced_thousandths_fraction(double fps, int num, int den) =>
        TimelineSettingsReader.RateFromFps(fps).Should().Be(new Rational(num, den));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(120.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0.0001)]
    public void A_frame_rate_out_of_range_is_none(double fps) =>
        TimelineSettingsReader.RateFromFps(fps).Should().BeNull();
}
