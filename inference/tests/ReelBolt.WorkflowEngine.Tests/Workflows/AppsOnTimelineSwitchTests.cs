using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class AppsOnTimelineSwitchTests
{
    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [AppsOnTimeline.EnabledKey] = value })
            .Build();

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    [InlineData("1", false)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    public void Switch_is_on_only_for_a_readable_true(string? raw, bool expected)
    {
        AppsOnTimeline.IsEnabled(Config(raw)).Should().Be(expected);
    }

    [Theory]
    [InlineData(false, "TIMELINE_SOURCE_DISABLED")]
    [InlineData(true, "TIMELINE_SOURCE_NOT_AVAILABLE")]
    public void Refusal_code_follows_the_switch(bool enabled, string code)
    {
        AppsOnTimeline.SourceRefusalCode(enabled).Should().Be(code);
    }

    [Fact]
    public void TimelineRange_source_validates_its_shape()
    {
        Guid id = Guid.NewGuid();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id).Validate().Should().BeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id, TimelineInFrame: 10, TimelineOutFrame: 20).Validate().Should().BeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id, StepOrder: 1).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id, TimelineInFrame: 20, TimelineOutFrame: 10).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id, TimelineInFrame: -1, TimelineOutFrame: 10).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: id, TimelineInFrame: 5).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.ProjectFile, TimelineId: id).Validate().Should().NotBeNull();
        new VideoSourceRef(VideoSourceKind.ProjectFile).Validate().Should().BeNull();
    }

    [Fact]
    public void A_source_without_a_timeline_serialises_without_the_timeline_keys()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new VideoSourceRef(VideoSourceKind.ProjectFile));

        json.Should().NotContain("Timeline");
    }
}
