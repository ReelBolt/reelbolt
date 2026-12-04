using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.Agents;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Controllers;

/// <summary>The assistant execute route runs the same new-engine start check as every other start surface, before it takes a slot or queues.</summary>
public class AssistantExecuteNewEngineStartTests
{
    private sealed class Rig : IDisposable
    {
        public InferenceApiDbContext Db { get; } = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("assistant-start-" + Guid.NewGuid().ToString("N")).Options);

        public Guid User { get; } = Guid.NewGuid();
        public Project Project { get; }
        public Mock<IWorkflowExecutionService> Executions { get; } = new();
        public AssistantExecutionGuard Guard { get; }
        public bool Queued { get; private set; }

        public Rig()
        {
            Project = new Project { Id = Guid.NewGuid(), Name = "Launch", OwnerId = User, OrganizationId = TestTenancy.OrgOf(User), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            Db.Projects.Add(Project);
            Db.SaveChanges();
            Guard = new AssistantExecutionGuard(Db, new ConfigurationBuilder().Build());
            Executions
                .Setup(s => s.ExecuteAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<ExecutionInitiator>(),
                    It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<ReelBolt.Inference.Api.Services.Styles.RunChoices?>()))
                .ReturnsAsync((Guid _, Guid w, Guid _, string? request, ExecutionInitiator _, CancellationToken _, bool _, ReelBolt.Inference.Api.Services.Styles.RunChoices? _) =>
                {
                    Queued = true;
                    return new WorkflowExecutionResponse(Guid.NewGuid(), w, "Queued", DateTime.UtcNow, null, 0, null, null, null, [], [], request);
                });
        }

        public Guid Workflow(string? templateKey, params StepType[] steps)
        {
            Guid id = Guid.NewGuid();
            List<WorkflowStep> rows = [];
            int order = 1;
            foreach (StepType type in steps)
                rows.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = id, StepOrder = order++, StepType = type });
            Db.WorkflowDefinitions.Add(new WorkflowDefinition
            {
                Id = id,
                Name = "Promo",
                ProjectId = Project.Id,
                TemplateKey = templateKey,
                Kind = WorkflowDefinitionKind.Standard,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                Steps = rows
            });
            Db.SaveChanges();
            return id;
        }

        public WorkflowAssistantController Controller()
        {
            var user = new FakeCurrentUser(User);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [NewEngine.EnabledKey] = "true" })
                .Build();
            return new WorkflowAssistantController(
                Db, user, TestTenancy.Access(Db, user), new WorkflowEditDiffService(Db), Guard, Executions.Object,
                planGate: ReelBolt.WorkflowEngine.Tests.Billing.SpendGateTestDoubles.AllowAllPlanGate(),
                costEstimator: ReelBolt.WorkflowEngine.Tests.Billing.SpendGateTestDoubles.BillingOffEstimator(),
                configuration: configuration)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task The_assistant_route_refuses_the_recipe_before_it_queues_or_counts_the_run()
    {
        using Rig rig = new();
        Guid workflow = rig.Workflow("custom", StepType.VideoCompile, StepType.VideoEnhance);

        ActionResult<WorkflowExecutionResponse> result = await rig.Controller().Execute(rig.Project.Id, workflow, null, CancellationToken.None);

        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonElement body = JsonSerializer.SerializeToElement(bad.Value);
        body.GetProperty("code").GetString().Should().Be(NewEngine.RefusalCode);
        rig.Queued.Should().BeFalse();
    }

    [Fact]
    public async Task The_assistant_route_refuses_the_new_engine_before_a_brief_file_error_like_the_REST_start()
    {
        using Rig rig = new();
        Guid workflow = rig.Workflow("custom", StepType.VideoCompile, StepType.VideoEnhance);

        ActionResult<WorkflowExecutionResponse> result = await rig.Controller().Execute(
            rig.Project.Id, workflow, new ExecuteWorkflowRequest(BriefFileId: Guid.NewGuid()), CancellationToken.None);

        BadRequestObjectResult bad = result.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        JsonElement body = JsonSerializer.SerializeToElement(bad.Value);
        body.GetProperty("code").GetString().Should().Be(NewEngine.RefusalCode);
        rig.Queued.Should().BeFalse();
    }

    [Fact]
    public async Task The_assistant_route_still_starts_a_recipe_the_new_engine_makes()
    {
        using Rig rig = new();
        Guid workflow = rig.Workflow(null, StepType.Agent);

        ActionResult<WorkflowExecutionResponse> result = await rig.Controller().Execute(rig.Project.Id, workflow, null, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
        rig.Queued.Should().BeTrue();
    }
}
