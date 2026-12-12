using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// S37: the compile is hidden from new work, saved and copied compile-bearing workflows convert
/// through the one <see cref="SavedWorkflowConverter"/>, and old runs keep their frozen compile with the renderer field recording a fallback.
/// </summary>
public class CompileRetirementTests
{
    private static InferenceApiDbContext CreateContext(string dbName) =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(dbName).Options);

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email { get; } = "test@example.com";
        public bool IsAuthenticated { get; } = true;
        public bool IsPlatformAdmin { get; } = true;
        public Guid? OrganizationId => TestTenancy.OrgOf(UserId);
        public OrganizationRole? OrgRole => OrganizationRole.Member;
    }

    private static WorkflowsController CreateController(InferenceApiDbContext db, Guid ownerId)
    {
        WorkflowTemplateProvisioningService templateService = new(
            db, NullLogger<WorkflowTemplateProvisioningService>.Instance, new ConfigurationBuilder().Build());
        IWorkflowExecutionService executionService = new WorkflowExecutionService(
            db, Mock.Of<IPublishEndpoint>(), NullLogger<WorkflowExecutionService>.Instance);

        return new WorkflowsController(
            db,
            new FakeCurrentUser(ownerId),
            TestTenancy.Access(db, new FakeCurrentUser(ownerId)),
            Mock.Of<IPublishEndpoint>(),
            templateService,
            executionService,
            NullLogger<WorkflowsController>.Instance);
    }

    private static async Task<(Project Project, Guid RenderAgentId)> SeedAsync(InferenceApiDbContext db, Guid ownerId, string dbName)
    {
        Project project = new()
        {
            Id = Guid.NewGuid(),
            Name = "p",
            OwnerId = ownerId,
            OrganizationId = TestTenancy.OrgOf(ownerId),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        AgentDefinition render = new()
        {
            Id = Guid.NewGuid(),
            Name = "VideoTransform",
            Description = "d",
            SystemPrompt = "p",
            AgentType = AgentType.VideoTransform,
            IsBuiltIn = true,
            CreatedAt = DateTime.UtcNow
        };
        db.Projects.Add(project);
        db.AgentDefinitions.Add(render);
        await db.SaveChangesAsync();
        return (project, render.Id);
    }

    private static CreateWorkflowRequest CompileWorkflow(Guid agentId, params int[] orders) =>
        new("wf", [.. orders.Select(order => new CreateWorkflowStepRequest(
            agentId, StepOrder: order, EdgeConditionJson: null, Label: $"Compile {order}",
            StepType: nameof(StepType.VideoCompile), PlanConfigJson: "{}"))]);

    private static WorkflowDefinitionResponse Created(ActionResult<WorkflowDefinitionResponse> result) =>
        ((ObjectResult)result.Result!).Value.Should().BeOfType<WorkflowDefinitionResponse>().Subject;

    [Fact]
    public void The_catalog_never_lists_the_compile()
    {
        StepCatalog.GetAll().Should().NotContain(c => c.StepType == nameof(StepType.VideoCompile));
        StepCatalog.Get(StepType.VideoCompile).Should().BeNull();
    }

    [Fact]
    public async Task A_saved_compile_bearing_workflow_converts_through_the_saved_workflow_converter()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);

        WorkflowDefinitionResponse created = Created(
            await CreateController(db, ownerId).Create(project.Id, CompileWorkflow(renderAgentId, 1), CancellationToken.None));

        List<WorkflowStep> steps = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == created.Id).OrderBy(s => s.StepOrder).ToListAsync();
        NewEngine.IsConverted(steps).Should().BeTrue();
        steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public async Task Two_compiles_on_one_path_save_converted_and_the_run_films_each_through_its_own_scoped_render()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);

        WorkflowDefinitionResponse created = Created(
            await CreateController(db, ownerId).Create(project.Id, CompileWorkflow(renderAgentId, 1, 2), CancellationToken.None));

        List<WorkflowStep> saved = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == created.Id).ToListAsync();
        saved.Should().HaveCount(6, "two cut-only resolves, two plan steps and a render after each");
        NewEngine.IsConverted(saved).Should().BeTrue();
        saved.Where(s => s.StepType == StepType.TimelineRender).Should().OnlyContain(s => s.TimelineRenderConfigJson!.Contains("scopeStepIds"));

        await using WorkflowEngineDbContext engineDb = new(
            new DbContextOptionsBuilder<WorkflowEngineDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid runProjectId = Guid.NewGuid(), runWorkflowId = Guid.NewGuid(), executionId = Guid.NewGuid();
        engineDb.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = runWorkflowId,
            ProjectId = runProjectId,
            Name = "guard",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps =
            [
                new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = runWorkflowId, StepOrder = 1, StepType = StepType.VideoCompile, AgentDefinitionId = renderAgentId, PlanConfigJson = "{}" },
                new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = runWorkflowId, StepOrder = 2, StepType = StepType.VideoCompile, AgentDefinitionId = renderAgentId, PlanConfigJson = "{}" }
            ]
        });
        engineDb.AgentDefinitions.Add(new AgentDefinition
        {
            Id = renderAgentId,
            Name = "VideoTransform",
            Description = "d",
            SystemPrompt = "p",
            AgentType = AgentType.VideoTransform,
            IsBuiltIn = true,
            CreatedAt = DateTime.UtcNow
        });
        engineDb.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = runProjectId,
            OrganizationId = Guid.NewGuid(),
            WorkflowDefinitionId = runWorkflowId,
            Status = ExecutionStatus.Running
        });
        await engineDb.SaveChangesAsync();

        WorkflowExecution run = await engineDb.WorkflowExecutions
            .Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps)
            .SingleAsync(e => e.Id == executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(engineDb, run, CancellationToken.None);

        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer);
        run.RendererReason.Should().BeNull();
        plan.Steps.Where(s => s.StepType == StepType.VideoCompile).Should().BeEmpty();
        plan.Steps.Where(RenderPlanStep.Is).Should().HaveCount(2);
        plan.Steps.Where(s => s.StepType == StepType.TimelineRender).Should().HaveCount(2)
            .And.OnlyContain(s => s.TimelineRenderConfigJson!.Contains("scopeStepIds"));
    }

    [Fact]
    public async Task A_compile_workflow_saved_through_the_controller_is_converted_and_its_run_dispatches_the_render()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);
        Guid workflowId = Created(
            await CreateController(db, ownerId).Create(project.Id, CompileWorkflow(renderAgentId, 1), CancellationToken.None)).Id;

        List<WorkflowStep> saved = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == workflowId).OrderBy(s => s.StepOrder).ToListAsync();
        saved.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        NewEngine.IsConverted(saved).Should().BeTrue();

        await using WorkflowEngineDbContext engineDb = new(
            new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid executionId = Guid.NewGuid();
        engineDb.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = project.Id,
            Name = "old",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = saved
        });
        engineDb.AgentDefinitions.Add(new AgentDefinition
        {
            Id = renderAgentId,
            Name = "VideoTransform",
            Description = "d",
            SystemPrompt = "p",
            AgentType = AgentType.VideoTransform,
            IsBuiltIn = true,
            CreatedAt = DateTime.UtcNow
        });
        engineDb.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = project.Id,
            OrganizationId = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            Status = ExecutionStatus.Running
        });
        await engineDb.SaveChangesAsync();

        WorkflowExecution run = await engineDb.WorkflowExecutions
            .Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps)
            .SingleAsync(e => e.Id == executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(engineDb, run, CancellationToken.None);

        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Where(RenderPlanStep.Is).Should().ContainSingle();
        plan.Steps.Where(s => s.StepType == StepType.TimelineRender).Should().ContainSingle();
    }

    [Fact]
    public async Task A_run_of_a_lone_compile_holds_its_plan_step_and_gains_the_run_timeline_render()
    {
        string dbName = Guid.NewGuid().ToString();
        await using WorkflowEngineDbContext db = new(
            new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(dbName).Options);

        Guid projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), executionId = Guid.NewGuid();
        const string configJson = """{"version":1,"decision":{"from":"Previous"},"analysisStepOrder":1}""";
        WorkflowStep compile = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            StepOrder = 1,
            StepType = StepType.VideoCompile,
            PlanConfigJson = configJson
        };
        db.AgentDefinitions.Add(new AgentDefinition
        {
            Id = Guid.NewGuid(),
            Name = "VideoTransform",
            Description = "d",
            SystemPrompt = "p",
            AgentType = AgentType.VideoTransform,
            IsBuiltIn = true,
            CreatedAt = DateTime.UtcNow
        });
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "old",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = [compile]
        });
        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            Status = ExecutionStatus.Running
        });
        await db.SaveChangesAsync();

        WorkflowExecution run = await db.WorkflowExecutions
            .Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps)
            .SingleAsync(e => e.Id == executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None);

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Should().ContainSingle(s => RenderPlanStep.Is(s));
        plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer);
        run.RendererReason.Should().BeNull();
    }
}
