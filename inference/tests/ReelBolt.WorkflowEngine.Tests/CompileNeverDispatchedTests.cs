using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// No run dispatches a <see cref="StepType.VideoCompile"/> step: a fresh start, a Retry or Resume of an old stored snapshot, a stored run that was
/// converted before the plan step existed, and the steps a revision or a change-request replay is built from all end with the compile that plans
/// as a plan-mode <see cref="StepType.ResolveRunTimeline"/> at the same id and order.
/// </summary>
public class CompileNeverDispatchedTests
{
    public static IEnumerable<object[]> CompileTemplates() =>
        WorkflowTemplateCatalog.GetAll()
            .Where(t => RecipeSteps.Legacy(t).Steps.Any(s => s.StepType == StepType.VideoCompile))
            .Select(t => new object[] { t.Key });

    public static IEnumerable<object[]> CoveredRecipes() => NewEngine.CoveredKeys.Select(k => new object[] { k });

    public static IEnumerable<object[]> CoveredRecipesWithACompile() =>
        NewEngine.CoveredKeys
            .Where(k => RecipeSteps.LegacyByKey(k)!.Steps.Any(s => s.StepType == StepType.VideoCompile))
            .Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(CompileTemplates))]
    public async Task A_fresh_start_of_every_shipped_template_dispatches_no_compile(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, _, _) = await SeedAsync(key, WorkflowDefinitionKind.Standard, snapshot: false, converted: false);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution run = await ReloadAsync(db, executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None);

        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer, key);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        plan.Steps.Should().Contain(s => RenderPlanStep.Is(s), key);
        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == run.SnapshotDefinitionId && s.StepType == StepType.VideoCompile)).Should().Be(0, key);
    }

    [Theory]
    [MemberData(nameof(CoveredRecipes))]
    public async Task A_retry_or_resume_of_an_old_stored_compile_snapshot_dispatches_no_compile(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid definitionId, _) = await SeedAsync(key, WorkflowDefinitionKind.ExecutionSnapshot, snapshot: true, converted: false);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan first = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);
        db.ChangeTracker.Clear();
        ExecutionRunPlan again = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);

        first.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        again.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        again.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)).Should().Equal(first.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)), key);
        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == definitionId && s.StepType == StepType.VideoCompile)).Should().Be(0, key);
    }

    [Theory]
    [MemberData(nameof(CompileTemplates))]
    public async Task A_retry_or_resume_of_every_compile_bearing_template_dispatches_no_compile_on_either_pass(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid definitionId, _) = await SeedAsync(key, WorkflowDefinitionKind.ExecutionSnapshot, snapshot: true, converted: false);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan retry = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);
        db.ChangeTracker.Clear();
        ExecutionRunPlan resume = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);

        retry.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        resume.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        resume.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender, key);
        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == definitionId && s.StepType == StepType.VideoCompile)).Should().Be(0, key);
    }

    [Theory]
    [MemberData(nameof(CompileTemplates))]
    public async Task A_converted_run_dispatched_again_never_regains_a_compile(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, _, _) = await SeedAsync(key, WorkflowDefinitionKind.Standard, snapshot: false, converted: false);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan first = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);
        db.ChangeTracker.Clear();
        WorkflowExecution run = await ReloadAsync(db, executionId);
        ExecutionRunPlan again = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None);

        first.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        again.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        again.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)).Should().Equal(first.Steps.Select(s => (s.Id, s.StepOrder, s.StepType)), key);
        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer, key);
    }

    [Theory]
    [MemberData(nameof(CoveredRecipesWithACompile))]
    public async Task A_stored_run_converted_before_the_plan_step_existed_is_upgraded_in_place_at_the_dispatch_seam(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid definitionId, List<WorkflowStep> stored) =
            await SeedAsync(key, WorkflowDefinitionKind.ExecutionSnapshot, snapshot: true, converted: true);
        await using WorkflowEngineDbContext hold = db;
        List<(Guid Id, int Order)> compiles = [.. stored.Where(s => s.StepType == StepType.VideoCompile).Select(s => (s.Id, s.StepOrder))];
        compiles.Should().NotBeEmpty(key);

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        foreach ((Guid id, int order) in compiles)
        {
            WorkflowStep step = plan.Steps.Single(s => s.Id == id);
            step.StepOrder.Should().Be(order, key);
            RenderPlanStep.Is(step).Should().BeTrue(key);
        }

        plan.Steps.Count.Should().Be(stored.Count, key);
        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == definitionId && s.StepType == StepType.VideoCompile)).Should().Be(0, key);
    }

    [Theory]
    [MemberData(nameof(CoveredRecipes))]
    public async Task A_replay_definition_built_from_a_converted_stored_run_dispatches_no_compile(string key)
    {
        (WorkflowEngineDbContext db, Guid executionId, _, List<WorkflowStep> stored) =
            await SeedAsync(key, WorkflowDefinitionKind.CompositionReplay, snapshot: false, converted: true);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None);

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        plan.Steps.Select(s => (s.Id, s.StepOrder)).Should().Equal(stored.OrderBy(s => s.StepOrder).Select(s => (s.Id, s.StepOrder)), key);
    }

    [Theory]
    [MemberData(nameof(CoveredRecipes))]
    public void The_steps_a_revision_or_change_request_replay_is_built_from_hold_no_compile(string key)
    {
        List<WorkflowStep> steps = RecipeSteps.Of(key);
        Dictionary<Guid, AgentType> agentTypes = AgentTypes(key, steps);

        NewEngine.StoredRunConversion conversion = NewEngine.ConvertStoredRun(
            key, steps, agentTypes, context: null, Guid.NewGuid(), runFileName: null);

        conversion.Converted.Should().BeTrue(key);
        steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        List<WorkflowStep> cloned = [.. steps.Select(s => WorkflowStepCloner.Clone(s, Guid.NewGuid()))];
        cloned.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        cloned.Count(s => RenderPlanStep.Is(s)).Should().Be(steps.Count(s => RenderPlanStep.Is(s)), key);
    }

    private static Dictionary<Guid, AgentType> AgentTypes(string key, List<WorkflowStep> steps)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        Dictionary<Guid, AgentType> types = [];
        for (int i = 0; i < steps.Count; i++)
            types[steps[i].AgentDefinitionId] = template.Steps[i].AgentType;
        return types;
    }

    private static async Task<WorkflowExecution> ReloadAsync(WorkflowEngineDbContext db, Guid executionId) =>
        await db.WorkflowExecutions
            .Include(e => e.WorkflowDefinition)
            .ThenInclude(w => w.Steps)
            .SingleAsync(e => e.Id == executionId);

    private static async Task<(WorkflowEngineDbContext Db, Guid ExecutionId, Guid StepsDefinitionId, List<WorkflowStep> Stored)> SeedAsync(
        string templateKey, WorkflowDefinitionKind kind, bool snapshot, bool converted)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(templateKey)!);
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        List<AgentDefinition> agents = [];
        for (int i = 0; i < steps.Count; i++)
        {
            steps[i].WorkflowDefinitionId = workflowId;
            agents.Add(new AgentDefinition { Id = steps[i].AgentDefinitionId, Name = "a" + i, AgentType = template.Steps[i].AgentType, OrganizationId = organizationId });
        }

        Guid renderAgentId = Guid.NewGuid();
        agents.Add(new AgentDefinition { Id = renderAgentId, Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        if (converted)
        {
            Dictionary<Guid, AgentType> types = steps.ToDictionary(s => s.AgentDefinitionId, s => agents.First(a => a.Id == s.AgentDefinitionId).AgentType);
            NewEngine.Apply(NewEngine.Assess(templateKey, steps, types), steps, renderAgentId);
            foreach (WorkflowStep plan in steps.Where(s => RenderPlanStep.Is(s)))
                plan.StepType = StepType.VideoCompile;
        }

        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("guard-" + Guid.NewGuid().ToString("N")).Options);
        db.AgentDefinitions.AddRange(agents);
        WorkflowDefinition definition = new()
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = templateKey,
            Kind = kind == WorkflowDefinitionKind.CompositionReplay ? kind : WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        };
        db.WorkflowDefinitions.Add(definition);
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

        Guid stepsDefinitionId = workflowId;
        List<WorkflowStep> stored = steps;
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
            stored = [.. steps.Select(step => WorkflowStepCloner.Clone(step, snapshotDefinition.Id))];
            db.WorkflowSteps.AddRange(stored);
            WorkflowExecution run = await ReloadAsync(db, executionId);
            run.SnapshotDefinitionId = snapshotDefinition.Id;
            run.AgentSnapshotJson = AgentSnapshot.Capture(agents).Serialize();
            run.Renderer = converted ? NewEngine.RunTimelineRenderer : "previous_renderer";
            await db.SaveChangesAsync();
            stepsDefinitionId = snapshotDefinition.Id;
            db.ChangeTracker.Clear();
        }

        return (db, executionId, stepsDefinitionId, stored);
    }
}
