using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Services.Billing;
using ReelBolt.WorkflowEngine.Execution;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A spoken-line file placed by hand in a stored timeline (one no compile kept) is held to the voice's consent: a revoked voice's line, or a line
/// outside every line folder, is refused by name before any media tool runs; a library line passes the gate.
/// </summary>
public class TimelineRenderHandPlacedLineTests
{
    private const string ConsentCode = "VOICE_CONSENT_MISSING";

    [Theory]
    [InlineData(VoiceLineStorage.SourceKind)]
    [InlineData(VoiceLineStorage.PickupSourceKind)]
    public async Task A_line_of_a_revoked_voice_placed_by_hand_is_refused_before_any_media_tool(string sourceKind)
    {
        StoredTimelineRenderHarness harness = new();
        ProjectVoice revoked = harness.AddVoice(revoked: true);
        System.Guid file = harness.AddFile(sourceKind, StoredTimelineRenderHarness.LineKey(revoked.Id));

        StepExecutionResult result = await harness.RenderAsync(StoredTimelineRenderHarness.DocumentPlacing(file));

        AssertRefusedByConsent(result);
        harness.Runner.Invocations.Should().BeEmpty("no ffmpeg runs for a refused line");
    }

    [Fact]
    public async Task A_line_of_a_voice_that_may_be_spoken_placed_by_hand_passes_the_gate()
    {
        StoredTimelineRenderHarness harness = new();
        ProjectVoice active = harness.AddVoice();
        System.Guid file = harness.AddFile(VoiceLineStorage.SourceKind, StoredTimelineRenderHarness.LineKey(active.Id));

        StepExecutionResult result = await harness.RenderAsync(StoredTimelineRenderHarness.DocumentPlacing(file));

        (result.ErrorDetails ?? string.Empty).Should().NotStartWith(ConsentCode);
    }

    [Fact]
    public async Task A_library_line_placed_by_hand_passes_the_gate()
    {
        StoredTimelineRenderHarness harness = new();
        System.Guid file = harness.AddFile(VoiceLineStorage.SourceKind, StoredTimelineRenderHarness.LineKey(null));

        StepExecutionResult result = await harness.RenderAsync(StoredTimelineRenderHarness.DocumentPlacing(file));

        (result.ErrorDetails ?? string.Empty).Should().NotStartWith(ConsentCode);
    }

    [Fact]
    public async Task A_voice_line_file_outside_every_line_folder_is_refused_before_any_media_tool()
    {
        StoredTimelineRenderHarness harness = new();
        System.Guid file = harness.AddFile(VoiceLineStorage.SourceKind, StoredTimelineRenderHarness.StrayKey());

        StepExecutionResult result = await harness.RenderAsync(StoredTimelineRenderHarness.DocumentPlacing(file));

        AssertRefusedByConsent(result);
        harness.Runner.Invocations.Should().BeEmpty();
    }

    private static void AssertRefusedByConsent(StepExecutionResult result)
    {
        result.Status.Should().Be(StepStatus.Failed);
        JsonNode.Parse(result.Output!)!["error"]!.GetValue<string>().Should().Be(ConsentCode);
        FailureClassifier.ForCode(ConsentCode).Should().Be(FailureClass.UserInput);
        result.Retryable.Should().BeFalse("the same refusal comes back on every retry");
    }
}
