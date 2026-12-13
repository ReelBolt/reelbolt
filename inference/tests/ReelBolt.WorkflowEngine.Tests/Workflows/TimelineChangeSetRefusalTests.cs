using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineChangeSetRefusalTests
{
    private sealed class FakeUser(Guid userId, Guid organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email => "t@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => false;
    }

    private static (RunStartGate Gate, Project Project, Guid WorkflowId, InferenceApiDbContext Db) Rig(bool switchOn)
    {
        Guid userId = Guid.NewGuid();
        Guid orgId = TestTenancy.OrgOf(userId);
        var db = new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var project = new Project { Id = Guid.NewGuid(), Name = "P", OwnerId = userId, OrganizationId = orgId };
        var workflowId = Guid.NewGuid();
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, Name = "W", ProjectId = project.Id });
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [AppsOnTimeline.EnabledKey] = switchOn ? "true" : "false" })
            .Build();
        var gate = new RunStartGate(
            db,
            new FakeUser(userId, orgId),
            SpendGateTestDoubles.AllowAllPlanGate(),
            SpendGateTestDoubles.BillingOffEstimator(),
            SpendGateTestDoubles.AllowAllDesignBuildGate(),
            SpendGateTestDoubles.SourceGate(db),
            configuration: configuration);
        return (gate, project, workflowId, db);
    }

    private static string CodeOf(RunStartDecision decision)
    {
        var result = (ObjectResult)decision.Refusal!;
        return result.Value!.GetType().GetProperty("code")!.GetValue(result.Value)!.ToString()!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_saved_workflow_with_a_TimelineChangeSet_step_is_refused_at_run_start(bool switchOn)
    {
        (RunStartGate gate, Project project, Guid workflowId, InferenceApiDbContext db) = Rig(switchOn);
        db.WorkflowSteps.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = StepType.TimelineChangeSet });
        await db.SaveChangesAsync();

        RunStartDecision decision = await gate.RefuseAsync(project, workflowId, null, RunStartPricing.SavedWorkflow, null, CancellationToken.None);

        decision.Refusal.Should().NotBeNull();
        CodeOf(decision).Should().Be("TIMELINE_SINK_NOT_AVAILABLE");
        ((ObjectResult)decision.Refusal!).StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task Priced_steps_with_a_TimelineChangeSet_step_are_refused_at_run_start()
    {
        (RunStartGate gate, Project project, Guid workflowId, _) = Rig(true);
        var steps = new List<WorkflowStep> { new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.TimelineChangeSet } };

        RunStartDecision decision = await gate.RefuseAsync(project, workflowId, null, RunStartPricing.AllOf(steps), null, CancellationToken.None);

        CodeOf(decision).Should().Be("TIMELINE_SINK_NOT_AVAILABLE");
    }

    [Fact]
    public void Saving_a_TimelineChangeSet_step_is_refused_with_the_named_code()
    {
        var step = new CreateWorkflowStepRequest(Guid.NewGuid(), 3, null, null, StepType: "TimelineChangeSet");

        StepConfigSaveValidator.ValidateStep(step).Should().ContainSingle()
            .Which.Should().Contain("Step 3 (TimelineChangeSet)").And.Contain("TIMELINE_SINK_NOT_AVAILABLE");
    }

    [Fact]
    public void The_executor_never_dispatches_a_TimelineChangeSet_step()
    {
        Action dispatch = () => ReelBolt.WorkflowEngine.Execution.WorkflowExecutorService.RefuseUndispatchableStep(
            new WorkflowStep { StepOrder = 4, StepType = StepType.TimelineChangeSet });

        dispatch.Should().Throw<InvalidOperationException>().WithMessage("*TIMELINE_SINK_NOT_AVAILABLE*");
    }

    [Fact]
    public void No_catalog_lists_the_TimelineChangeSet_step_until_it_ships()
    {
        ReelBolt.Shared.Workflows.StepCatalog.GetAll().Should().NotContain(card => card.StepType == "TimelineChangeSet");
        ReelBolt.Shared.Workflows.StepCatalog.GetAll(includeConfigFields: true, includeBindableFields: true).Should().NotContain(card => card.StepType == "TimelineChangeSet");
        ReelBolt.Shared.Workflows.StepCatalog.Get(StepType.TimelineChangeSet).Should().BeNull();
        ReelBolt.Shared.Workflows.StepCatalog.IsHidden(StepType.TimelineChangeSet).Should().BeTrue();
    }
}
