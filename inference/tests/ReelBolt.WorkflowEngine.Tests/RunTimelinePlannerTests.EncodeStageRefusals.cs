using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class RunTimelinePlannerTests
{
    private static (StepExecutionContext Context, Mock<IProjectFileWorkspace> Workspace) EncodeStageContext(Func<RunTimelineStepConfig, RunTimelineStepConfig> configure)
    {
        VideoAnalysisArtifact artifact = BuildArtifact(shots: new[] { ("s0", 0.0, 10.0) }, offeredIds: new[] { "s0" });
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace, configOverride: configure);
        return (context, workspace);
    }

    [Fact]
    public async Task A_stage_is_refused_on_a_config_whose_result_the_review_would_read_from_the_encode()
    {
        (StepExecutionContext context, Mock<IProjectFileWorkspace> workspace) =
            EncodeStageContext(c => c with { EncodeStage = CompileEncodeStage.Plan, EnableMusic = true });

        StepExecutionResult result = await CreateExecutor(workspace).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("CONFIG_INVALID");
        result.Output.Should().Contain("music");
    }

    [Fact]
    public async Task A_plan_stage_is_refused_while_a_review_over_it_has_its_visual_check_on()
    {
        (StepExecutionContext context, Mock<IProjectFileWorkspace> workspace) = EncodeStageContext(c => c with { EncodeStage = CompileEncodeStage.Plan });
        context.AllSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.ReviewLoop,
            LoopTargetStepOrder = 2,
            ReviewLoopConfigJson = """{"visualCheck":{"enabled":true}}"""
        });

        StepExecutionResult result = await CreateExecutor(workspace).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("CONFIG_INVALID");
        result.Output.Should().Contain("visual check");
    }
}

public partial class RunTimelinePlannerTests
{
    [Fact]
    public async Task A_cut_writes_the_edl_pointer_the_editor_follows_to_the_analysis()
    {
        VideoAnalysisArtifact artifact = BuildArtifact(shots: new[] { ("s0", 0.0, 10.0) }, offeredIds: new[] { "s0" });
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace);

        System.Text.Json.JsonElement edl = default;
        StepExecutionResult result = await CreateExecutor(workspace, edlCaptured: e => { if (e.TryGetProperty("analysisArtifactStorageKey", out _)) edl = e; }).PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        result.ArtifactStorageKey.Should().NotBeNull("the step result carries the pointer file");
        edl.TryGetProperty("analysisArtifactStorageKey", out System.Text.Json.JsonElement analysisKey).Should().BeTrue(edl.GetRawText());
        analysisKey.GetString().Should().Be(AnalysisKey);
        edl.GetProperty("analysisStepOrder").GetInt32().Should().Be(1);
        edl.GetProperty("segments").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task The_edl_pointer_names_the_analysis_the_cut_was_read_from_and_its_kept_spans()
    {
        // Given a one-shot cut planned from the analysis at step 1
        VideoAnalysisArtifact artifact = BuildArtifact(shots: new[] { ("s0", 0.0, 10.0) }, offeredIds: new[] { "s0" });
        StepExecutionContext context = CreateContext(artifact, BuildDecisionJson(("s0", "s0", "keep")), out Mock<IProjectFileWorkspace> workspace);
        var planner = CreateExecutor(workspace);
        JsonElement? edl = null;
        string? edlName = null;
        workspace
            .Setup(w => w.UploadArtifactAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns<Guid, string, string, string, CancellationToken, string>((_, path, name, _, _, category) =>
            {
                if (name.EndsWith("-edl.json", StringComparison.Ordinal))
                {
                    edl = JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
                    edlName = name;
                }
                return Task.FromResult($"projects/p/{category}/{name}");
            });

        // When the planner runs
        StepExecutionResult result = await planner.PlanAsync(context);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        edl.Should().NotBeNull("the planner publishes the pointer document");
        result.ArtifactStorageKey.Should().Be($"projects/p/agentFiles/{edlName}");
        JsonElement doc = edl!.Value;
        doc.GetProperty("analysisArtifactStorageKey").GetString().Should().Be(AnalysisKey);
        doc.GetProperty("analysisStepOrder").GetInt32().Should().Be(1);
        doc.TryGetProperty("analysisStepResultId", out JsonElement explicitId).Should().BeTrue();
        explicitId.ValueKind.Should().Be(JsonValueKind.Null);
        JsonElement segments = doc.GetProperty("segments");
        segments.GetArrayLength().Should().Be(1);
        segments[0].GetProperty("sourceIndex").GetInt32().Should().Be(0);
        segments[0].GetProperty("snappedEndSec").GetDouble().Should().BeGreaterThan(segments[0].GetProperty("snappedStartSec").GetDouble());
    }
}
