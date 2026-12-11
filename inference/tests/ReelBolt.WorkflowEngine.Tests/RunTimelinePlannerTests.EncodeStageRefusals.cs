using System;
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
