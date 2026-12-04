using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoCompileStepExecutorTests
{
    /// <summary>
    /// One engine-level run of each footage receipt edition against fakes: the edition's own analysis step is in Receipt mode, the
    /// first agent after it is handed the receipt by the real input builder (counts and words, no ids), it decides from ids a read
    /// tool returns, and the real VideoCompile executor compiles that decision.
    /// </summary>
    [Theory]
    [InlineData(ReceiptEditions.EditMyVideoKey)]
    [InlineData(ReceiptEditions.SoundEffectsKey)]
    public async Task A_footage_receipt_edition_runs_from_its_receipt_to_the_compile(string key)
    {
        WorkflowTemplateDefinition edition = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> steps = [.. edition.Steps.Select((d, i) => new WorkflowStep
        {
            Id = System.Guid.NewGuid(),
            StepOrder = i + 1,
            StepType = d.StepType,
            VideoAnalyzeConfigJson = d.VideoAnalyzeConfigJson,
            AgentInputContextMode = d.AgentInputContextMode,
            SelectedPriorStepOrdersJson = d.SelectedPriorStepOrders is { Count: > 0 } o ? JsonSerializer.Serialize(o) : null,
            AgentDefinition = new AgentDefinition { Id = System.Guid.NewGuid(), Name = d.AgentType.ToString(), AgentType = d.AgentType, Description = "", SystemPrompt = "", IsBuiltIn = true }
        })];
        WorkflowStep analyze = steps.First(s => s.StepType == StepType.VideoAnalyze);
        VideoViewModes.IsReceipt(analyze.VideoAnalyzeConfigJson).Should().BeTrue("the edition's analysis hands a receipt");
        WorkflowStep agent = steps.First(s => s.StepType == StepType.Agent && s.StepOrder > analyze.StepOrder);

        VideoAnalysisArtifact artifact = BuildArtifact(
            shots: [("s0", 0, 5), ("s1", 5, 10), ("s2", 10, 15), ("s3", 15, 20)],
            segments: [("t0", 0, 4), ("t1", 5, 9), ("t2", 10, 14)]);
        string envelope = new JsonObject
        {
            ["view"] = VideoReceipt.Build(artifact, [], false),
            ["meta"] = new JsonObject
            {
                ["viewMode"] = "Receipt",
                ["receipt"] = new JsonObject
                {
                    ["ranges"] = new JsonArray(new JsonObject { ["kind"] = "shots", ["src"] = 0, ["ids"] = "s0-s3" }),
                    ["sources"] = new JsonArray(new JsonObject
                    {
                        ["src"] = 0,
                        ["durationSec"] = 123.456,
                        ["clipId"] = "v1t1",
                        ["subjects"] = new JsonArray(new JsonObject { ["name"] = "RawSubjectName", ["kind"] = "person" })
                    })
                }
            }
        }.ToJsonString();
        ReceiptOffers.IsReceiptEnvelope(JsonNode.Parse(envelope)).Should().BeTrue("the code consumers still read meta.receipt from the output");

        StepExecutionContext agentContext = new()
        {
            Execution = new WorkflowExecution(),
            Step = agent,
            AllSteps = steps,
            AccumulatedOutput = envelope,
            StepOutputHistory = [new StepOutputHistoryEntry(analyze.StepOrder, "Analyze the video", envelope)],
            CurrentStepIndex = agent.StepOrder - 1,
            IterationCount = 0,
            CorrelationId = "t",
            CancellationToken = CancellationToken.None
        };
        string input = agentContext.BuildAgentInput();
        input.Should().Contain("\"has\"").And.NotContain("\"s1\"", "the agent is handed counts and words, not ids");
        input.Should().NotContain("RawSubjectName").And.NotContain("durationSec").And.NotContain("123.456").And.NotContain("\"receipt\"",
            "meta.receipt stays in the output for the code consumers and never reaches the agent");

        string shots = VideoAnalysisReader.ListShots(VideoAnalysisReader.ScopeToOffered(artifact), null, null, null);
        string[] readIds = [.. JsonNode.Parse(shots)!["shots"]!.AsArray().Select(s => s!["id"]!.GetValue<string>())];
        string decision = BuildDecisionJson((readIds[0], readIds[1], "opening"), (readIds[3], readIds[3], "close"));

        StepExecutionContext compileContext = CreateContext(artifact, decision, out Mock<IProjectFileWorkspace> workspace);
        JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => edl = e).ExecuteAsync(compileContext);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.GetProperty("segments").GetArrayLength().Should().BeGreaterThan(0, "the compile produced its cut plan");
        JsonNode.Parse(result.Output)!["droppedIds"].Should().BeNull();
        steps.Any(s => s.StepType == StepType.VideoCompile).Should().BeTrue("the edition has a compile step");
    }
}
