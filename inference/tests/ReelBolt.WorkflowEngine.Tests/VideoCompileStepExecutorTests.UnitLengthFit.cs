using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Tests.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The target-length fit at speech-unit boundaries, through the whole compile (docs/video-editing.md "Target length").</summary>
public partial class VideoCompileStepExecutorTests
{
    [Fact]
    public async Task A_word_timed_compile_fits_the_target_at_unit_ends_and_reports_it()
    {
        var head = new SyntheticTalkingHead();
        double kept = head.KeptSpans.Sum(s => s.End - s.Start);
        double target = System.Math.Floor(kept * 0.6);
        VideoAnalysisArtifact artifact = BuildTalkingHeadArtifact(head);
        StepExecutionContext context = CreateContext(
            artifact, BuildTalkingHeadDecision(head), out Mock<IProjectFileWorkspace> workspace,
            configOverride: c => c with { SnapCutsToSpeech = true, PrePaddingMs = 0, PostPaddingMs = 0, TargetDurationSec = (int)target });
        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).ExecuteAsync(context);
        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);

        JsonObject output = JsonNode.Parse(result.Output)!.AsObject();
        JsonObject fitted = output["length"]!["fitted"]!.AsObject();
        JsonObject atUnits = fitted["atUnits"]!.AsObject();
        atUnits["overrunCapSec"]!.GetValue<double>().Should().BeApproximately(UnitLengthFit.OverrunCapSec(target), 1e-3);
        atUnits["spans"]!.AsArray().Count.Should().BeGreaterThan(0, "the cut was shortened and every shortened span is named");
        atUnits["spans"]!.AsArray().Select(s => s!["reason"]!.GetValue<string>()).Should().OnlyContain(r => !string.IsNullOrEmpty(r));
        fitted["overrunSec"]!.GetValue<double>().Should().BeLessThanOrEqualTo(UnitLengthFit.OverrunCapSec(target) + 1e-3);

        // Word-timed transcript: after the whole chain no cut edge is inside a word, and none is left unexplained.
        List<(double Start, double End)> spans = edl.GetProperty("segments").EnumerateArray()
            .Select(s => (s.GetProperty("requestedStartSec").GetDouble(), s.GetProperty("requestedEndSec").GetDouble())).ToList();
        ReelBolt.WorkflowEngine.Tests.Quality.FootageEditQuality.CutsInsideWords(spans, head.Words.Select(w => (w.Start, w.End)).ToList()).Should().Be(0);
        output["speechSafeCuts"].Should().NotBeNull("the speech-safe pass ran on a word-timed transcript");
        output["speechSafeCuts"]!.AsObject().ContainsKey("edgesInsideSpeech").Should().BeFalse("no edge is left inside a word");
    }
}
