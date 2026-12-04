using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The admin conversion endpoints: off is a 404, a dry run writes nothing, a confirmed apply writes one new definition and one audit row.</summary>
public class WorkflowConversionApplyTests
{
    private static IConfiguration Switch(bool on) =>
        new ConfigurationBuilder().AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { [NewEngine.EnabledKey] = on ? "true" : "false" }).Build();

    private static InferenceApiDbContext NewDb() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Guid Seed(InferenceApiDbContext db, string templateKey)
    {
        Guid id = Guid.NewGuid();
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = id, Name = "Saved", TemplateKey = templateKey, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.WorkflowSteps.AddRange(WorkflowTemplateCatalog.GetByKey(templateKey)!.Steps.Select((s, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = id,
            StepOrder = i + 1,
            StepType = s.StepType,
            Label = s.Label,
            VideoCompileConfigJson = s.VideoCompileConfigJson,
            TimelineRenderConfigJson = s.TimelineRenderConfigJson,
        }));
        db.AgentDefinitions.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "Render", IsBuiltIn = true, AgentType = AgentType.VideoTransform });
        db.SaveChanges();
        return id;
    }

    private sealed class Admin(bool platformAdmin) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public bool IsPlatformAdmin { get; } = platformAdmin;
        public string Email => "admin@example.test";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => null;
        public ReelBolt.Shared.Tenancy.OrganizationRole? OrgRole => null;
    }

    private static WorkflowConversionReportController Controller(InferenceApiDbContext db, bool on, bool admin = true) =>
        new(db, new Admin(admin), Switch(on));

    [Fact]
    public async Task Another_orgs_custom_scriptwriter_reads_convertible_and_apply_accepts_the_workflow()
    {
        var tenant = new TestTenancy.MutableTenant();
        Guid readingOrg = Guid.NewGuid();
        tenant.ActAsOrganization(readingOrg);
        InferenceApiDbContext db = new(
            new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);

        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.StarterTemplateKey)!;
        Guid workflowId = Guid.NewGuid();
        List<WorkflowStep> steps = [];
        for (int i = 0; i < template.Steps.Count; i++)
        {
            WorkflowTemplateStepDefinition definition = template.Steps[i];
            Guid agentId = Guid.NewGuid();
            bool otherOrgScriptwriter = definition.AgentType == AgentType.ScriptwriterAgent;
            db.AgentDefinitions.Add(new AgentDefinition
            {
                Id = agentId,
                Name = "agent" + i,
                AgentType = definition.AgentType,
                IsBuiltIn = !otherOrgScriptwriter,
                OrganizationId = otherOrgScriptwriter ? Guid.NewGuid() : null
            });
            steps.Add(new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflowId,
                AgentDefinitionId = agentId,
                StepOrder = i + 1,
                StepType = definition.StepType,
                Label = definition.Label,
                VideoCompileConfigJson = definition.VideoCompileConfigJson,
                TimelineRenderConfigJson = definition.TimelineRenderConfigJson
            });
        }

        db.AgentDefinitions.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "Render", IsBuiltIn = true, AgentType = AgentType.VideoTransform });
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            Name = "Saved",
            TemplateKey = WorkflowTemplateCatalog.StarterTemplateKey,
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        db.WorkflowSteps.AddRange(steps);
        await db.SaveChangesAsync();

        using (db)
        {
            IReadOnlyDictionary<Guid, AgentType> tenantScoped = await ReelBolt.Inference.Api.Services.Workflows.NewEngineStartCheck.AgentTypesAsync(db, steps, default);
            IReadOnlyDictionary<Guid, AgentType> crossTenant = await ReelBolt.Inference.Api.Services.Workflows.NewEngineStartCheck.AgentTypesAsync(db, steps, default, ignoreQueryFilters: true);
            tenantScoped.Values.Should().NotContain(AgentType.ScriptwriterAgent);
            crossTenant.Values.Should().Contain(AgentType.ScriptwriterAgent);

            WorkflowConversionOutcome dryRun = (await Controller(db, true).Apply(new([workflowId]), default)).Value!.Outcomes.Single();
            dryRun.Outcome.Should().Be("dry-run");
            dryRun.Status.Should().Be(nameof(SavedWorkflowConversionStatus.Convertible));

            WorkflowConversionOutcome confirmed = (await Controller(db, true).Apply(new([workflowId], Confirm: true), default)).Value!.Outcomes.Single();
            confirmed.Outcome.Should().Be("converted");
        }
    }

    [Fact]
    public async Task While_the_switch_is_off_both_endpoints_are_404_and_nothing_is_written()
    {
        InferenceApiDbContext db = NewDb();
        Guid id = Seed(db, NewEngine.CoveredKeys.First());
        int definitions = await db.WorkflowDefinitions.CountAsync();

        (await Controller(db, on: false).Report(default)).Result.Should().BeOfType<NotFoundResult>();
        (await Controller(db, on: false).Apply(new([id], Confirm: true), default)).Result.Should().BeOfType<NotFoundResult>();

        (await db.WorkflowDefinitions.CountAsync()).Should().Be(definitions);
        (await db.AdminAuditEvents.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_non_admin_is_forbidden()
    {
        InferenceApiDbContext db = NewDb();
        (await Controller(db, on: true, admin: false).Report(default)).Result.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Apply_is_a_dry_run_unless_confirmed_and_a_confirmed_apply_writes_a_new_definition_and_an_audit_row()
    {
        InferenceApiDbContext db = NewDb();
        Guid id = Seed(db, NewEngine.CoveredKeys.First());
        int steps = await db.WorkflowSteps.CountAsync();

        var dry = (await Controller(db, true).Apply(new([id]), default)).Value!;
        dry.DryRun.Should().BeTrue();
        dry.Outcomes.Single().Outcome.Should().Be("dry-run");
        (await db.WorkflowDefinitions.CountAsync()).Should().Be(1);
        (await db.WorkflowSteps.CountAsync()).Should().Be(steps);

        var done = (await Controller(db, true).Apply(new([id], Confirm: true), default)).Value!;
        done.Outcomes.Single().Outcome.Should().Be("converted");
        Guid newId = done.Outcomes.Single().NewWorkflowDefinitionId!.Value;
        (await db.WorkflowDefinitions.CountAsync()).Should().Be(2);
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == id)).Should().Be(steps, "the original is untouched");
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == newId && s.StepType == StepType.TimelineRender)).Should().Be(1);
        (await db.AdminAuditEvents.SingleAsync()).Action.Should().Be(WorkflowConversionReportController.AuditAction);

        var again = (await Controller(db, true).Apply(new([newId], Confirm: true), default)).Value!;
        again.Outcomes.Single().Outcome.Should().Be("refused");
        (await db.WorkflowDefinitions.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task A_second_confirmed_apply_of_the_same_source_is_refused_and_names_the_existing_copy()
    {
        InferenceApiDbContext db = NewDb();
        Guid id = Seed(db, NewEngine.CoveredKeys.First());

        var first = (await Controller(db, true).Apply(new([id], Confirm: true), default)).Value!.Outcomes.Single();
        var second = (await Controller(db, true).Apply(new([id], Confirm: true), default)).Value!.Outcomes.Single();
        var dry = (await Controller(db, true).Apply(new([id]), default)).Value!.Outcomes.Single();

        first.Outcome.Should().Be("converted");
        foreach (var o in new[] { second, dry })
        {
            o.Outcome.Should().Be("refused");
            o.Code.Should().Be(WorkflowConversionReportController.AlreadyConvertedCode);
            o.NewWorkflowDefinitionId.Should().Be(first.NewWorkflowDefinitionId);
        }

        (await db.WorkflowDefinitions.CountAsync()).Should().Be(2);
        (await db.AdminAuditEvents.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_workflow_that_is_not_a_standard_one_is_not_found()
    {
        InferenceApiDbContext db = NewDb();
        Guid id = Seed(db, NewEngine.CoveredKeys.First());
        (await db.WorkflowDefinitions.SingleAsync()).Kind = WorkflowDefinitionKind.CompositionRevision;
        await db.SaveChangesAsync();

        (await Controller(db, true).Apply(new([id], Confirm: true), default)).Value!.Outcomes.Single().Outcome.Should().Be("not-found");
    }
}
