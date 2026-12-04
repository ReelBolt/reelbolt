using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoCompileStepExecutorTests
{
    [Fact]
    public async Task A_receipt_run_ends_in_a_cut_from_a_decision_built_only_from_ids_the_read_tools_return()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0, 5), ("s1", 5, 10), ("s2", 10, 15), ("s3", 15, 20)],
            segments: [("t0", 0, 4), ("t1", 5, 9), ("t2", 10, 14)]);

        // The receipt run: what the agents are given, and what a read tool answers.
        JsonObject receipt = VideoReceipt.Build(artifact, [], false);
        receipt["has"]!["shots"]!.GetValue<int>().Should().Be(4);
        string shots = VideoAnalysisReader.ListShots(VideoAnalysisReader.ScopeToOffered(artifact), null, null, null);
        string[] readIds = [.. JsonNode.Parse(shots)!["shots"]!.AsArray().Select(s => s!["id"]!.GetValue<string>())];
        readIds.Should().Equal("s0", "s1", "s2", "s3");

        // The story editor's decision, built from those ids alone: keep s0-s1 and s3.
        string decision = BuildDecisionJson((readIds[0], readIds[1], "opening"), (readIds[3], readIds[3], "close"));

        StepExecutionContext context = CreateContext(artifact, decision, out Mock<IProjectFileWorkspace> workspace);
        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("segments").GetArrayLength().Should().BeGreaterThan(0, "the compile produced its cut plan");
        result.Output.Should().NotContain("not offered").And.NotContain("unknown id");
        JsonNode.Parse(result.Output)!["droppedIds"].Should().BeNull();
    }
}
