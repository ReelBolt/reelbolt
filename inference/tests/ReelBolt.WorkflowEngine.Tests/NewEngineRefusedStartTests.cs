#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.Agents;
using ReelBolt.WorkflowEngine.Tests.Controllers;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A start the new engine refuses (a covered film with a media step beside it) holds, writes and queues nothing.</summary>
public class NewEngineRefusedStartTests
{
    private sealed record Rig(InferenceApiDbContext Db, WorkflowsController Controller, Mock<IPublishEndpoint> Bus, Project Project, WorkflowDefinition Workflow) : IDisposable
    {
        public void Dispose() => Db.Dispose();
    }

    private static async Task<Rig> RigAsync(StepType media)
    {
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid owner = Guid.NewGuid();
        Project project = new() { Id = Guid.NewGuid(), Name = "p", OwnerId = owner, OrganizationId = TestTenancy.OrgOf(owner), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        Guid workflowId = Guid.NewGuid();
        List<WorkflowStep> steps = [.. sfx.Steps.Select((s, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = i + 2, StepType = s.StepType, Label = s.Label,
            VideoCompileConfigJson = s.VideoCompileConfigJson, TimelineRenderConfigJson = s.TimelineRenderConfigJson,
        })];
        steps.Insert(0, new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = media, Label = "media" });
        WorkflowDefinition workflow = new()
        {
            Id = workflowId,
            Name = "Edited",
            ProjectId = project.Id,
            TemplateKey = sfx.Key,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        };
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(workflow);
        db.ApplicationUsers.Add(new ApplicationUser { Id = owner, Email = "owner@example.com", DisplayName = "Owner" });
        await db.SaveChangesAsync();

        FakeCurrentUser user = new(owner);
        Mock<IPublishEndpoint> bus = new();
        IConfiguration on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [NewEngine.EnabledKey] = "true" }).Build();
        WorkflowsController controller = new(
            db, user, TestTenancy.Access(db, user), bus.Object,
            new WorkflowTemplateProvisioningService(db, NullLogger<WorkflowTemplateProvisioningService>.Instance, new ConfigurationBuilder().Build()),
            new WorkflowExecutionService(db, bus.Object, NullLogger<WorkflowExecutionService>.Instance),
            NullLogger<WorkflowsController>.Instance, configuration: on);
        return new Rig(db, controller, bus, project, workflow);
    }

    private static string CodeOf(ActionResult<WorkflowExecutionResponse> result)
    {
        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        return JsonDocument.Parse(JsonSerializer.Serialize(bad.Value)).RootElement.GetProperty("code").GetString()!;
    }

    private static async Task AssertNothingHeldAsync(Rig rig, int executions)
    {
        (await rig.Db.WorkflowExecutions.CountAsync()).Should().Be(executions);
        (await rig.Db.CreditLedgerEntries.CountAsync()).Should().Be(0, "a refused start holds no credits");
        (await rig.Db.CreditAccounts.CountAsync()).Should().Be(0);
        rig.Bus.Invocations.Should().BeEmpty("a refused start queues nothing");
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public async Task Execute_refused_for_a_media_step_beside_a_covered_film_creates_no_run_hold_or_message(StepType media)
    {
        using Rig rig = await RigAsync(media);

        ActionResult<WorkflowExecutionResponse> result = await rig.Controller.Execute(rig.Project.Id, rig.Workflow.Id, new ExecuteWorkflowRequest(), CancellationToken.None);

        CodeOf(result).Should().Be(NewEngine.RefusalCode);
        await AssertNothingHeldAsync(rig, 0);
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public async Task Retry_refused_for_a_media_step_beside_a_covered_film_leaves_the_run_unchanged_and_holds_nothing(StepType media)
    {
        using Rig rig = await RigAsync(media);
        WorkflowExecution run = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            OrganizationId = rig.Project.OrganizationId,
            WorkflowDefinitionId = rig.Workflow.Id,
            Status = ExecutionStatus.Failed
        };
        rig.Db.WorkflowExecutions.Add(run);
        await rig.Db.SaveChangesAsync();

        ActionResult<WorkflowExecutionResponse> result = await rig.Controller.RetryExecution(rig.Project.Id, rig.Workflow.Id, run.Id, null, CancellationToken.None);

        CodeOf(result).Should().Be(NewEngine.RefusalCode);
        (await rig.Db.WorkflowExecutions.AsNoTracking().SingleAsync()).Status.Should().Be(ExecutionStatus.Failed);
        await AssertNothingHeldAsync(rig, 1);
    }
}
