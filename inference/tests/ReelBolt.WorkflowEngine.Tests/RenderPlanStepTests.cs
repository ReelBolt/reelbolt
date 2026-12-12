using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The plan-mode resolve step is the render plan step for every reader, and its executor runs the planning code on the step itself.</summary>
public class RenderPlanStepTests
{
    private const string PlanConfig = "{\"shadowTimeline\":true,\"shadowOnly\":true,\"analysisStepOrder\":1}";
    private const string CutConfig = "{\"analysisStepOrder\":1}";

    private static WorkflowStep Step(StepType type, string? config, int order = 3) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowDefinitionId = Guid.NewGuid(),
        StepOrder = order,
        StepType = type,
        Label = "label",
        PlanConfigJson = config
    };

    [Fact]
    public void A_resolve_step_that_plans_is_the_render_plan_step()
    {
        WorkflowStep plan = Step(StepType.ResolveRunTimeline, PlanConfig);

        RenderPlanStep.Is(plan).Should().BeTrue();
        RenderPlanStep.IsCutOnly(plan).Should().BeFalse();
    }

    [Fact]
    public void A_cut_only_resolve_step_is_not_the_render_plan_step()
    {
        WorkflowStep cut = Step(StepType.ResolveRunTimeline, CutConfig);

        RenderPlanStep.Is(cut).Should().BeFalse();
        RenderPlanStep.IsCutOnly(cut).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"shadowOnly\":false}")]
    public void A_resolve_step_without_the_plan_flag_does_not_plan(string? config) =>
        RenderPlanStep.Is(Step(StepType.ResolveRunTimeline, config)).Should().BeFalse();

    [Fact]
    public void No_other_step_type_is_the_render_plan_step_even_with_the_plan_flag()
    {
        RenderPlanStep.Is(Step(StepType.VideoCompile, PlanConfig)).Should().BeFalse();
        RenderPlanStep.Is(Step(StepType.Agent, PlanConfig)).Should().BeFalse();
    }

    [Fact]
    public void Reading_stored_steps_turns_only_a_stored_compile_that_plans_into_its_plan_step_in_place()
    {
        WorkflowStep planning = Step(StepType.VideoCompile, PlanConfig, 2);
        WorkflowStep encoding = Step(StepType.VideoCompile, "{\"version\":1}", 4);
        Guid id = planning.Id;

        RenderPlanStep.Retire([planning, encoding]).Should().BeTrue();

        planning.StepType.Should().Be(StepType.ResolveRunTimeline);
        planning.Id.Should().Be(id);
        planning.StepOrder.Should().Be(2);
        encoding.StepType.Should().Be(StepType.VideoCompile);
        RenderPlanStep.Retire([planning, encoding]).Should().BeFalse();
    }

    [Fact]
    public void A_render_plan_step_encodes_nothing_and_takes_no_hold()
    {
        WorkflowStep plan = Step(StepType.ResolveRunTimeline, PlanConfig);

        CompileEncodeStages.EncodesNothing(plan).Should().BeTrue();
        CompileEncodeStages.EncodesNothing(Step(StepType.ResolveRunTimeline, CutConfig)).Should().BeFalse();
        StepCreditDefaults.IsNotCharged(plan.StepType).Should().BeTrue();
    }

    private sealed class RecordingPlanner() : RunTimelinePlanner(
        new Mock<IVideoToolRunner>().Object, new Mock<IMediaProbe>().Object, new Mock<IProjectFileWorkspace>().Object,
        new Mock<IServiceScopeFactory>().Object, Options.Create(new VideoEditingOptions()), NullLogger<RunTimelinePlanner>.Instance)
    {
        public WorkflowStep? SeenStep { get; private set; }

        public List<WorkflowStep> SeenSteps { get; private set; } = [];

        public override Task<StepExecutionResult> PlanAsync(StepExecutionContext context)
        {
            SeenStep = context.Step;
            SeenSteps = [.. context.AllSteps];
            return Task.FromResult(new StepExecutionResult { Output = "{\"status\":\"completed\"}", NextStepIndex = context.CurrentStepIndex + 1 });
        }
    }

    private static (ResolveRunTimelineStepExecutor Executor, RecordingPlanner Planner) Build()
    {
        RecordingPlanner planner = new();
        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(RunTimelinePlanner))).Returns(planner);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> factory = new();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);
        ResolveRunTimelineStepExecutor executor = new(
            new Mock<IProjectFileWorkspace>().Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        return (executor, planner);
    }

    private static StepExecutionContext Context(WorkflowStep step, List<WorkflowStep> all) => new()
    {
        Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
        Step = step,
        AllSteps = all,
        AccumulatedOutput = "{}",
        StepOutputHistory = [],
        CurrentStepIndex = 2,
        IterationCount = 0,
        CorrelationId = "test",
        CancellationToken = CancellationToken.None
    };

    [Fact]
    public async Task A_plan_step_runs_the_planning_code_on_the_step_itself()
    {
        (ResolveRunTimelineStepExecutor executor, RecordingPlanner planner) = Build();
        WorkflowStep cut = Step(StepType.ResolveRunTimeline, CutConfig, 2);
        WorkflowStep plan = Step(StepType.ResolveRunTimeline, PlanConfig, 3);
        List<WorkflowStep> all = [cut, plan];
        StepExecutionContext context = Context(plan, all);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        planner.SeenStep.Should().BeSameAs(plan);
        planner.SeenSteps.Should().Equal(cut, plan);
        context.Step.Should().BeSameAs(plan);
        context.AllSteps.Should().BeSameAs(all);
        plan.StepType.Should().Be(StepType.ResolveRunTimeline);
    }

    [Fact]
    public async Task A_cut_only_step_never_reaches_the_planner()
    {
        (ResolveRunTimelineStepExecutor executor, RecordingPlanner planner) = Build();
        WorkflowStep cut = Step(StepType.ResolveRunTimeline, null, 2);

        StepExecutionResult result = await executor.ExecuteAsync(Context(cut, [cut]));

        result.Status.Should().Be(StepStatus.Failed);
        planner.SeenStep.Should().BeNull();
    }
}
