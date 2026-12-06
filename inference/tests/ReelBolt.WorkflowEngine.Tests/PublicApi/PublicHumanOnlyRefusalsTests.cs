using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>The human-only refusals of the assistant tools hold for an API key as well as for MCP.</summary>
public class PublicHumanOnlyRefusalsTests
{
    private const string Off =
        """{"version":1,"source":{"kind":"ProjectFile"},"transcription":"Off","trackObjects":[{"label":"the plate","method":"Segmentation"}],"allowSourceMediaEgress":false}""";

    [Theory]
    [InlineData(ExecutionInitiator.Mcp, true)]
    [InlineData(ExecutionInitiator.Api, true)]
    [InlineData(ExecutionInitiator.Assistant, false)]
    [InlineData(ExecutionInitiator.Human, false)]
    public void Automation_is_mcp_or_api_only(ExecutionInitiator initiator, bool expected) =>
        initiator.IsAutomation().Should().Be(expected);

    private sealed record Seeded(InferenceApiDbContext Db, PublicWorkflowsController Controller, Project Project, WorkflowDefinition Workflow);

    private static async Task<Seeded> SeedAsync()
    {
        InferenceApiDbContext db = NewDb();
        Guid orgId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();
        FakeUser user = new(orgId, OrganizationRole.Member, userId);
        ProjectAccessService access = new(db, user, new FakeKeyContext(Guid.NewGuid(), null));
        AgentDefinition agent = new() { Id = Guid.NewGuid(), Name = "A", Description = "d", SystemPrompt = "p", AgentType = AgentType.AuthorAgent, IsBuiltIn = true, CreatedAt = DateTime.UtcNow };
        Project project = new() { Id = Guid.NewGuid(), Name = "P", OwnerId = userId, OrganizationId = orgId, Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        WorkflowDefinition workflow = new() { Id = Guid.NewGuid(), Name = "Blur", ProjectId = project.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        workflow.Steps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflow.Id,
            AgentDefinitionId = agent.Id,
            StepOrder = 1,
            Label = "Find the plate",
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = Off
        });
        db.AgentDefinitions.Add(agent);
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(workflow);
        await db.SaveChangesAsync();
        IConfirmationTokenService tokens = ConfirmationTokenService.CreateEphemeral();
        AssistantWorkflowPatchTools tools = new(db, tokens, access, new WorkflowEditDiffService(db, tokens), new StepProviderOwnershipValidator(db));
        WorkflowTemplateProvisioningService templates = new(db, NullLogger<WorkflowTemplateProvisioningService>.Instance, new ConfigurationBuilder().Build());
        return new Seeded(db, new PublicWorkflowsController(db, user, access, templates, patchTools: tools), project, workflow);
    }

    [Fact]
    public async Task Workflow_patch_through_the_public_route_saves_the_step_row()
    {
        Seeded s = await SeedAsync();

        ActionResult result = await s.Controller.Patch(
            s.Project.Id, s.Workflow.Id,
            new PublicPatchWorkflowRequest([new WorkflowPatchOperation(Op: "renameStep", StepOrder: 1, Label: "Find the licence plate")]),
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        (await s.Db.WorkflowSteps.AsNoTracking().SingleAsync()).Label.Should().Be("Find the licence plate");
    }

    [Fact]
    public async Task Workflow_clone_through_the_public_route_saves_a_copy_with_its_steps()
    {
        Seeded s = await SeedAsync();

        ActionResult result = await s.Controller.Clone(s.Project.Id, s.Workflow.Id, new PublicCloneWorkflowRequest("Copy", null), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
        WorkflowDefinition copy = await s.Db.WorkflowDefinitions.AsNoTracking().Include(w => w.Steps).SingleAsync(w => w.Id != s.Workflow.Id);
        copy.Name.Should().Be("Copy");
        copy.ProjectId.Should().Be(s.Project.Id);
        copy.Steps.Should().ContainSingle().Which.Label.Should().Be("Find the plate");
    }

    [Fact]
    public async Task Workflow_patch_through_the_public_route_refuses_an_egress_grant_with_the_named_code()
    {
        InferenceApiDbContext db = NewDb();
        Guid orgId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();
        FakeUser user = new(orgId, OrganizationRole.Member, userId);
        FakeKeyContext key = new(Guid.NewGuid(), null);
        ProjectAccessService access = new(db, user, key);
        AgentDefinition agent = new() { Id = Guid.NewGuid(), Name = "A", Description = "d", SystemPrompt = "p", AgentType = AgentType.AuthorAgent, IsBuiltIn = true, CreatedAt = DateTime.UtcNow };
        Project project = new() { Id = Guid.NewGuid(), Name = "P", OwnerId = userId, OrganizationId = orgId, Status = ProjectStatus.Draft, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        WorkflowDefinition workflow = new() { Id = Guid.NewGuid(), Name = "Blur", ProjectId = project.Id, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        workflow.Steps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflow.Id,
            AgentDefinitionId = agent.Id,
            StepOrder = 1,
            Label = "Find the plate",
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = Off
        });
        db.AgentDefinitions.Add(agent);
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(workflow);
        await db.SaveChangesAsync();

        IConfirmationTokenService tokens = ConfirmationTokenService.CreateEphemeral();
        AssistantWorkflowPatchTools tools = new(db, tokens, access, new WorkflowEditDiffService(db, tokens), new StepProviderOwnershipValidator(db));
        WorkflowTemplateProvisioningService templates = new(db, NullLogger<WorkflowTemplateProvisioningService>.Instance, new ConfigurationBuilder().Build());
        PublicWorkflowsController controller = new(db, user, access, templates, patchTools: tools);
        JsonElement patch = JsonDocument.Parse("""{"allowSourceMediaEgress":true}""").RootElement.Clone();

        ActionResult result = await controller.Patch(
            project.Id, workflow.Id,
            new PublicPatchWorkflowRequest([new WorkflowPatchOperation(Op: "setStepConfig", StepOrder: 1, Patch: patch)]),
            CancellationToken.None);

        ObjectResult refused = result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(400);
        JsonElement body = JsonSerializer.SerializeToElement(refused.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("error").GetProperty("code").GetString().Should().Be("workflow_refused");
        body.GetProperty("error").GetProperty("message").GetString().Should().Be(AssistantEgressConsentGuard.McpMessage);
        (await db.WorkflowSteps.AsNoTracking().SingleAsync()).VideoAnalyzeConfigJson.Should().Be(Off);
    }
}
