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

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// S37: the compile is hidden from new work behind <c>Engine:Compile:Retired</c>, saved and copied compile-bearing workflows convert
/// through the one <see cref="SavedWorkflowConverter"/>, and old runs keep their frozen compile with the renderer field recording a fallback.
/// </summary>
public class CompileRetirementTests
{
    private static IConfiguration Switch(bool retired) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [StepCatalog.CompileRetiredKey] = retired ? "true" : "false" })
            .Build();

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

    private static WorkflowsController CreateController(InferenceApiDbContext db, Guid ownerId, bool retired)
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
            NullLogger<WorkflowsController>.Instance,
            configuration: Switch(retired));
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
            StepType: nameof(StepType.VideoCompile), VideoCompileConfigJson: "{}"))]);

    private static WorkflowDefinitionResponse Created(ActionResult<WorkflowDefinitionResponse> result) =>
        ((ObjectResult)result.Result!).Value.Should().BeOfType<WorkflowDefinitionResponse>().Subject;

    [Fact]
    public void The_catalog_offers_the_compile_exactly_when_the_switch_is_off()
    {
        if (StepCatalog.CompileRetired)
        {
            StepCatalog.GetAll().Should().NotContain(c => c.StepType == nameof(StepType.VideoCompile));
            StepCatalog.Get(StepType.VideoCompile).Should().BeNull();
        }
        else
        {
            StepCatalog.GetAll().Select(c => c.StepType)
                .Should().Equal(Enum.GetValues<StepType>().Select(t => t.ToString()));
            StepCatalog.Get(StepType.VideoCompile)!.StepType.Should().Be(nameof(StepType.VideoCompile));
        }
    }

    [Fact]
    public async Task With_the_switch_off_a_saved_compile_bearing_workflow_is_kept_verbatim()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);

        WorkflowDefinitionResponse created = Created(
            await CreateController(db, ownerId, retired: false).Create(project.Id, CompileWorkflow(renderAgentId, 1), CancellationToken.None));

        List<WorkflowStep> steps = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == created.Id).OrderBy(s => s.StepOrder).ToListAsync();
        steps.Should().ContainSingle().Which.StepType.Should().Be(StepType.VideoCompile);
        NewEngine.IsConverted(steps).Should().BeFalse();
    }

    [Fact]
    public async Task With_the_switch_on_a_saved_compile_bearing_workflow_converts_through_the_saved_workflow_converter()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);

        WorkflowDefinitionResponse created = Created(
            await CreateController(db, ownerId, retired: true).Create(project.Id, CompileWorkflow(renderAgentId, 1), CancellationToken.None));

        List<WorkflowStep> steps = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == created.Id).OrderBy(s => s.StepOrder).ToListAsync();
        NewEngine.IsConverted(steps).Should().BeTrue();
        steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public async Task With_the_switch_on_a_guard_shape_save_succeeds_and_its_run_records_the_compile_fallback()
    {
        string dbName = Guid.NewGuid().ToString();
        using InferenceApiDbContext db = CreateContext(dbName);
        Guid ownerId = Guid.NewGuid();
        (Project project, Guid renderAgentId) = await SeedAsync(db, ownerId, dbName);

        WorkflowDefinitionResponse created = Created(
            await CreateController(db, ownerId, retired: true).Create(project.Id, CompileWorkflow(renderAgentId, 1, 2), CancellationToken.None));

        List<WorkflowStep> saved = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == created.Id).ToListAsync();
        saved.Should().HaveCount(2, "two compiles on one path are a guard shape one render per compile cannot host");
        NewEngine.IsConverted(saved).Should().BeFalse();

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
                new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = runWorkflowId, StepOrder = 1, StepType = StepType.VideoCompile, AgentDefinitionId = renderAgentId, VideoCompileConfigJson = "{}" },
                new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = runWorkflowId, StepOrder = 2, StepType = StepType.VideoCompile, AgentDefinitionId = renderAgentId, VideoCompileConfigJson = "{}" }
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
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(engineDb, run, CancellationToken.None, newEngine: true);

        run.Renderer.Should().Be(NewEngine.PreviousRenderer);
        run.RendererReason.Should().Be(NewEngine.PreviousRendererReasons.BranchShape);
        plan.Steps.Where(s => s.StepType == StepType.VideoCompile).Should().HaveCount(2);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public async Task An_old_run_keeps_its_frozen_compile_and_its_renderer_field_says_compile()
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
            VideoCompileConfigJson = configJson
        };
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
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: false);

        plan.Steps.Should().ContainSingle().Which.VideoCompileConfigJson.Should().Be(configJson);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.TimelineRender);
        run.Renderer.Should().Be(NewEngine.PreviousRenderer);
        run.RendererReason.Should().BeNull();
    }
}
