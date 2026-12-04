#nullable enable
using AwesomeAssertions;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The render refuses a film whose compile reported a part the timeline cannot place. A report that cannot be understood is refused too, so
/// an output with the member but no readable drop objects never lets the film through. Only a report whose every drop is an unregistered
/// promo voice line is a failed write, retried.
/// </summary>
public class TimelineRenderDropGateTests
{
    [Theory]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"NoParity\"}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"TargetGone\"},{\"item\":\"b\",\"reason\":\"NoParity\"}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"TargetGone\"}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"VoiceLineUnregistered\"}]}", "RENDER_NOT_WRITTEN")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"VoiceLineUnregistered\"},{\"item\":\"b\",\"reason\":\"NoParity\"}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[\"NoParity\"]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[1,2]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\"}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":5}]}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":{\"reason\":\"NoParity\"}}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":null}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("not json timelineDrops", "RENDER_PART_UNSUPPORTED")]
    [InlineData("{\"timelineDrops\":[{\"item\":\"a\",\"reason\":\"NoParity\"}", "RENDER_PART_UNSUPPORTED")]
    [InlineData("[\"timelineDrops\"]", "RENDER_PART_UNSUPPORTED")]
    public void A_report_is_refused_when_it_names_a_drop_or_cannot_be_read(string output, string code) =>
        TimelineRenderStepExecutor.ShadowDropCode(output).Should().Be(code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{\"caption\":\"the word timelineDrops in text\"}")]
    [InlineData("plain text with no member")]
    public void An_output_without_the_member_passes(string? output) =>
        TimelineRenderStepExecutor.ShadowDropCode(output).Should().BeNull();

    [Theory]
    [InlineData("RENDER_NOT_WRITTEN", "RENDER_PART_UNSUPPORTED")]
    [InlineData("RENDER_PART_UNSUPPORTED", "RENDER_NOT_WRITTEN")]
    [InlineData(null, "RENDER_NOT_WRITTEN", "RENDER_PART_UNSUPPORTED")]
    public void When_two_compiles_report_drops_an_unsupported_part_wins_over_a_failed_write(params string?[] codes) =>
        TimelineRenderStepExecutor.WinningDropCode(codes).Should().Be("RENDER_PART_UNSUPPORTED");

    [Fact]
    public void Compiles_without_drops_give_no_code() =>
        TimelineRenderStepExecutor.WinningDropCode([null, null]).Should().BeNull();

    [Fact]
    public void A_failed_write_alone_is_kept() =>
        TimelineRenderStepExecutor.WinningDropCode([null, "RENDER_NOT_WRITTEN"]).Should().Be("RENDER_NOT_WRITTEN");
}
