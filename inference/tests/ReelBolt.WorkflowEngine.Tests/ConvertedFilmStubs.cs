using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;

namespace ReelBolt.WorkflowEngine.Tests;

internal sealed class PassThroughExecutor(StepType stepType, string output = "{\"ok\":true}") : IStepExecutor
{
    public StepType StepType { get; } = stepType;

    public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context) =>
        Task.FromResult(new StepExecutionResult
        {
            Output = output,
            NextStepIndex = context.CurrentStepIndex + 1,
            NewIterationCount = context.IterationCount,
            Status = StepStatus.Completed
        });
}

internal sealed class ResolveRunTimelineStub(IStepExecutor? compile) : IStepExecutor
{
    private readonly PassThroughExecutor _cutOnly = new(StepType.ResolveRunTimeline);

    public StepType StepType => StepType.ResolveRunTimeline;

    public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context) =>
        compile is not null && RenderPlanStep.Is(context.Step)
            ? compile.ExecuteAsync(context)
            : _cutOnly.ExecuteAsync(context);
}

internal static class ConvertedFilmStubs
{
    internal static IEnumerable<IStepExecutor> ForTheStepsTheEngineAddsAroundAFilmStep() =>
        ForTheStepsTheEngineAddsAroundAFilmStep([]);

    internal static IEnumerable<IStepExecutor> ForTheStepsTheEngineAddsAroundAFilmStep(IEnumerable<IStepExecutor> siblings) =>
        [new ResolveRunTimelineStub(siblings.FirstOrDefault(e => e.StepType == StepType.VideoCompile)), new PassThroughExecutor(StepType.TimelineRender)];
}
