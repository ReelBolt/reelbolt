using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CustomStoredCompileDispatchTests
{
    private const string CompileConfig = """{"version":1,"decision":{"from":"Step","stepOrder":2},"analysisStepOrder":1,"mode":"Reencode"}""";

    public static IEnumerable<object[]> Shapes() =>
    [
        [WorkflowDefinitionKind.Standard, false],
        [WorkflowDefinitionKind.ExecutionSnapshot, true]
    ];

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task A_custom_stored_compile_is_converted_and_never_dispatched_at_start_retry_or_resume(WorkflowDefinitionKind kind, bool snapshot)
    {
        (WorkflowEngineDbContext db, Guid executionId) = await SeedAsync(kind, snapshot);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan first = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);
        db.ChangeTracker.Clear();
        ExecutionRunPlan again = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);

        first.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, kind.ToString());
        again.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, kind.ToString());
        again.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)).Should().Equal(first.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)));
        first.Steps.Should().Contain(s => RenderPlanStep.Is(s));
    }

    [Fact]
    public void A_stored_compile_that_reaches_dispatch_is_turned_into_its_render_plan_step_and_never_left_to_the_agent_executor()
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, PlanConfigJson = CompileConfig };

        RenderPlanStep.RetireAll([step]).Should().BeTrue();

        step.StepType.Should().Be(StepType.ResolveRunTimeline);
        RenderPlanStep.Is(step).Should().BeTrue();
        step.PlanConfigJson.Should().Contain("\"analysisStepOrder\":1").And.Contain("\"shadowOnly\":true");
    }

    [Fact]
    public void A_compile_with_no_stored_config_still_becomes_a_render_plan_step()
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile };

        RenderPlanStep.RetireAll([step]).Should().BeTrue();

        RenderPlanStep.Is(step).Should().BeTrue();
    }

    private static async Task<WorkflowExecution> ReloadAsync(WorkflowEngineDbContext db, Guid executionId) =>
        await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);

    private static async Task<(WorkflowEngineDbContext Db, Guid ExecutionId)> SeedAsync(WorkflowDefinitionKind kind, bool snapshot)
    {
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        AgentDefinition analyzer = new() { Id = Guid.NewGuid(), Name = "analyze", AgentType = AgentType.Custom, OrganizationId = organizationId };
        AgentDefinition editor = new() { Id = Guid.NewGuid(), Name = "edit", AgentType = AgentType.VideoStoryEditor, OrganizationId = organizationId };
        AgentDefinition compiler = new() { Id = Guid.NewGuid(), Name = "compile", AgentType = AgentType.VideoTransform, OrganizationId = organizationId };
        AgentDefinition render = new() { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true };
        List<AgentDefinition> agents = [analyzer, editor, compiler, render];
        List<WorkflowStep> steps =
        [
            new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, AgentDefinitionId = analyzer.Id, StepOrder = 1, StepType = StepType.VideoAnalyze, Label = "Analyze" },
            new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, AgentDefinitionId = editor.Id, StepOrder = 2, StepType = StepType.Agent, Label = "Edit" },
            new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, AgentDefinitionId = compiler.Id, StepOrder = 3, StepType = StepType.VideoCompile, Label = "Compile", PlanConfigJson = CompileConfig }
        ];

        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("custom-compile-" + Guid.NewGuid().ToString("N")).Options);
        db.AgentDefinitions.AddRange(agents);
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            Kind = kind == WorkflowDefinitionKind.CompositionReplay ? kind : WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        });
        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = organizationId,
            WorkflowDefinitionId = workflowId,
            Status = snapshot ? ExecutionStatus.Failed : ExecutionStatus.Running
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        if (snapshot)
        {
            WorkflowDefinition snapshotDefinition = new()
            {
                Id = Guid.NewGuid(),
                Name = "w",
                ProjectId = projectId,
                Kind = WorkflowDefinitionKind.ExecutionSnapshot,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.WorkflowDefinitions.Add(snapshotDefinition);
            db.Entry(snapshotDefinition).Property(WorkflowEngineDbContext.SnapshotOfExecutionIdColumn).CurrentValue = executionId;
            db.WorkflowSteps.AddRange(steps.Select(step => WorkflowStepCloner.Clone(step, snapshotDefinition.Id)));
            WorkflowExecution run = await ReloadAsync(db, executionId);
            run.SnapshotDefinitionId = snapshotDefinition.Id;
            run.AgentSnapshotJson = AgentSnapshot.Capture(agents).Serialize();
            run.Renderer = "previous_renderer";
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        return (db, executionId);
    }
}
