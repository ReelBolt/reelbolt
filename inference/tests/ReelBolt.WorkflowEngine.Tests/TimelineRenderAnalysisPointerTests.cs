using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class TimelineRenderAnalysisPointerTests
{
    private static WorkflowEngineDbContext NewDb() =>
        new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task The_pointer_names_the_analysis_the_planner_cut_from_not_the_latest_one()
    {
        using WorkflowEngineDbContext db = NewDb();
        Guid project = Guid.NewGuid(), execution = Guid.NewGuid(), workflow = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = execution, ProjectId = project, WorkflowDefinitionId = workflow });
        WorkflowStep first = Analyze(workflow, 1), second = Analyze(workflow, 3);
        WorkflowStep planner = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflow,
            StepOrder = 4,
            StepType = StepType.ResolveRunTimeline,
            PlanConfigJson = """{"analysisStepOrder":1}"""
        };
        db.WorkflowSteps.AddRange(first, second, planner);
        Guid usedResult = Guid.NewGuid();
        db.WorkflowStepResults.AddRange(Result(usedResult, execution, first, "projects/p/agentFiles/a1.json"), Result(Guid.NewGuid(), execution, second, "projects/p/agentFiles/a3.json"));
        await db.SaveChangesAsync();

        var pointer = await TimelineRenderStepExecutor.ResolveAnalysisPointerAsync(db, execution, project, [first, second, planner], 5, CancellationToken.None);

        pointer.Should().NotBeNull();
        pointer!.Value.ResultId.Should().Be(usedResult);
        pointer.Value.StepOrder.Should().Be(1);
        pointer.Value.ArtifactKey.Should().Be("projects/p/agentFiles/a1.json");
    }

    [Fact]
    public async Task A_run_without_a_planner_step_has_no_pointer()
    {
        using WorkflowEngineDbContext db = NewDb();
        WorkflowStep analyze = Analyze(Guid.NewGuid(), 1);

        var pointer = await TimelineRenderStepExecutor.ResolveAnalysisPointerAsync(db, Guid.NewGuid(), Guid.NewGuid(), [analyze], 2, CancellationToken.None);

        pointer.Should().BeNull();
    }

    private static WorkflowStep Analyze(Guid workflow, int order) =>
        new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflow, StepOrder = order, StepType = StepType.VideoAnalyze };

    private static WorkflowStepResult Result(Guid id, Guid execution, WorkflowStep step, string key) =>
        new() { Id = id, WorkflowExecutionId = execution, WorkflowStepId = step.Id, Status = StepStatus.Completed, ArtifactStorageKey = key, ExecutedAt = DateTime.UtcNow };
}
