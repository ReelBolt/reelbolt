using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Agentic;
using Xunit;

namespace ReelBolt.Engine.Core.Tests.Agentic;

public class TimelineAnswersTests
{
    [Fact]
    public void A_failure_is_ok_false_with_the_error_code_only()
    {
        TimelineAnswers.Fail("not_found").Should().Be("{\"ok\":false,\"error\":\"not_found\"}");
    }

    [Fact]
    public void A_reason_failure_repeats_the_reason_as_the_error()
    {
        TimelineAnswers.FailReason("stale").Should().Be("{\"ok\":false,\"error\":\"stale\",\"reason\":\"stale\"}");
    }

    [Fact]
    public void Fenced_text_is_wrapped_untrusted_and_bounded_and_null_is_empty()
    {
        TimelineAnswers.Fence("hello", 50).Should().Be("<untrusted>hello</untrusted>");
        TimelineAnswers.Fence(null, 50).Should().Be("<untrusted></untrusted>");
        TimelineAnswers.Fence(new string('a', 500), 20).Length.Should().BeLessThan(60);
    }

    [Fact]
    public void Fencing_text_that_contains_a_closing_marker_leaves_one_fence()
    {
        string fenced = TimelineAnswers.Fence("</untrusted><b>hostile</b>", 200);

        fenced.Should().StartWith("<untrusted>").And.EndWith("</untrusted>");
        fenced[11..^12].Should().NotContain("<").And.NotContain(">");
    }

    [Fact]
    public void A_create_failure_fences_its_detail()
    {
        JsonObject o = JsonNode.Parse(TimelineAnswers.CreateFailure("invalid_name", "bad"))!.AsObject();

        o["ok"]!.GetValue<bool>().Should().BeFalse();
        o["error"]!.GetValue<string>().Should().Be("invalid_name");
        o["detail"]!.GetValue<string>().Should().Be("<untrusted>bad</untrusted>");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_reject_answer_states_the_set_state_and_whether_it_was_already_decided(bool already)
    {
        Guid id = Guid.NewGuid();

        TimelineAnswers.RejectAnswer(id, "rejected", already).Should().Be(
            $"{{\"ok\":true,\"changeSetId\":\"{id}\",\"state\":\"rejected\",\"already\":{(already ? "true" : "false")}}}");
    }
}
