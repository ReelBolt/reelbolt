using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.PublicApi;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed class PublicToolAnswerTests
{
    [Theory]
    [InlineData("RENDER_FAILED")]
    [InlineData("ENHANCE_FAILED")]
    [InlineData("CLEANUP_FAILED")]
    public void A_named_failure_code_ending_in_FAILED_is_a_500_that_keeps_its_code(string code)
    {
        JsonObject answer = new() { ["error"] = "The job did not finish.", ["code"] = code };

        PublicToolAnswer.Refusal refusal = PublicToolAnswer.ToRefusal(answer);

        refusal.Status.Should().Be(500);
        refusal.Code.Should().Be(code);
    }

    [Fact]
    public void An_explicit_http_status_wins_over_the_FAILED_suffix()
    {
        JsonObject answer = new() { ["error"] = "x y", ["code"] = "RENDER_FAILED", ["httpStatus"] = 409 };

        PublicToolAnswer.ToRefusal(answer).Status.Should().Be(409);
    }
}
