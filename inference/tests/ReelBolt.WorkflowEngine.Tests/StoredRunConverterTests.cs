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
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>A stored old run moves to the new-engine form at the one seam every dispatch passes, per old shape, and keeps the compile.</summary>
public class StoredRunConverterTests
{
    [Fact]
    public async Task A_stored_compile_only_run_converts_on_dispatch_and_re_runs_the_film_step_keeping_upstream_results()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowStep compile = await db.WorkflowSteps.AsNoTracking().SingleAsync(s => s.WorkflowDefinitionId == snapshotId && s.StepType == StepType.VideoCompile);
        WorkflowStep upstream = await db.WorkflowSteps.AsNoTracking().FirstAsync(s => s.WorkflowDefinitionId == snapshotId && s.StepType == StepType.VideoAnalyze);
        Guid upstreamResultId = Guid.NewGuid(), filmResultId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        db.WorkflowStepResults.AddRange(
            new WorkflowStepResult { Id = upstreamResultId, WorkflowExecutionId = executionId, WorkflowStepId = upstream.Id, Status = StepStatus.Completed, ExecutedAt = now.AddMinutes(-2), CompletedAt = now.AddMinutes(-2) },
            new WorkflowStepResult { Id = filmResultId, WorkflowExecutionId = executionId, WorkflowStepId = compile.Id, Status = StepStatus.Completed, ExecutedAt = now.AddMinutes(-1), CompletedAt = now.AddMinutes(-1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        WorkflowExecution run = await ReloadAsync(db, executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
        plan.Steps.Should().Contain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Where(s => s.StepType == StepType.VideoCompile)
            .Should().OnlyContain(s => NewEngine.UsesNewEngineConfig(StepType.VideoCompile, null, s.VideoCompileConfigJson));
        run.SnapshotDefinitionId.Should().Be(snapshotId);

        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == snapshotId && s.StepType == StepType.TimelineRender)).Should().Be(1);
        (await db.WorkflowStepResults.SingleAsync(r => r.Id == filmResultId)).SupersededAt.Should().NotBeNull();
        (await db.WorkflowStepResults.SingleAsync(r => r.Id == upstreamResultId)).SupersededAt.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_compile_and_rooms_run_converts_with_a_render_after_each_compile_and_keeps_the_room()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(VideoAppTemplates.EditMyVideoKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution run = await ReloadAsync(db, executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ColorGradeRoom);
        plan.Steps.Count(s => s.StepType == StepType.VideoCompile).Should().Be(2);
        plan.Steps.Count(s => s.StepType == StepType.ResolveRunTimeline).Should().Be(2);
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(2);

        db.ChangeTracker.Clear();
        List<WorkflowStep> rows = await db.WorkflowSteps.AsNoTracking().Where(s => s.WorkflowDefinitionId == snapshotId).OrderBy(s => s.StepOrder).ToListAsync();
        rows.Count(s => s.StepType == StepType.TimelineRender).Should().Be(2);
        rows.Where(s => s.StepType == StepType.VideoCompile)
            .Should().OnlyContain(s => NewEngine.UsesNewEngineConfig(StepType.VideoCompile, null, s.VideoCompileConfigJson));
    }

    [Fact]
    public async Task A_stored_promo_composition_run_converts_to_one_trailing_render_of_the_run_timeline()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.StarterTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution run = await ReloadAsync(db, executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        WorkflowStep render = plan.Steps.Should().ContainSingle(s => s.StepType == StepType.TimelineRender).Which;
        render.StepOrder.Should().BeGreaterThan(plan.Steps.Where(s => s.StepType != StepType.TimelineRender).Max(s => s.StepOrder));
        NewEngine.UsesNewEngineConfig(StepType.TimelineRender, render.TimelineRenderConfigJson, null).Should().BeTrue();
    }

    [Fact]
    public async Task A_converted_run_is_byte_identical_on_the_next_dispatch()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        ExecutionRunPlan first = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);
        db.ChangeTracker.Clear();
        int persisted = await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == snapshotId);

        ExecutionRunPlan second = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);
        db.ChangeTracker.Clear();

        second.Steps.Select(Signature).Should().Equal(first.Steps.Select(Signature));
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == snapshotId)).Should().Be(persisted);
    }

    [Fact]
    public async Task With_the_feature_off_a_stored_old_run_is_left_exactly_as_it_was()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        List<WorkflowStep> before = await db.WorkflowSteps.AsNoTracking().Where(s => s.WorkflowDefinitionId == snapshotId).OrderBy(s => s.StepOrder).ToListAsync();
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: false);

        NewEngine.IsConverted(plan.Steps).Should().BeFalse();
        plan.Steps.Should().NotContain(s => s.StepType == StepType.ResolveRunTimeline);
        plan.Steps.Select(Signature).Should().Equal(before.Select(Signature));
        db.ChangeTracker.Clear();
        (await db.WorkflowSteps.CountAsync(s => s.WorkflowDefinitionId == snapshotId)).Should().Be(before.Count);
    }

    [Fact]
    public async Task A_snapshot_with_no_template_key_resolves_a_unique_film_step_sequence()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(VideoAppTemplates.EditMyVideoKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution repointed = await ReloadAsync(db, executionId);
        repointed.WorkflowDefinitionId = snapshotId;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(2);
    }

    [Fact]
    public async Task A_snapshot_with_no_template_key_resolves_a_compile_only_run_to_its_edition()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution repointed = await ReloadAsync(db, executionId);
        repointed.WorkflowDefinitionId = snapshotId;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(1);
    }

    [Fact]
    public async Task A_snapshot_with_no_template_key_and_no_covered_edition_converts_through_its_own_compiles()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        Guid knownAgent = await db.WorkflowSteps.AsNoTracking()
            .Where(s => s.WorkflowDefinitionId == snapshotId).Select(s => s.AgentDefinitionId).FirstAsync();
        WorkflowStep extra = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = snapshotId,
            AgentDefinitionId = knownAgent,
            StepOrder = 100,
            StepType = StepType.ThumbnailGenerate
        };
        db.WorkflowSteps.Add(extra);
        WorkflowExecution repointed = await ReloadAsync(db, executionId);
        repointed.WorkflowDefinitionId = snapshotId;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(1);
        plan.Steps.Should().Contain(s => s.StepType == StepType.ThumbnailGenerate);
    }

    [Fact]
    public async Task A_composition_replay_definition_is_never_rewritten()
    {
        Guid definitionId = Guid.NewGuid(), executionId = Guid.NewGuid(), projectId = Guid.NewGuid();
        await using WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("src-" + Guid.NewGuid().ToString("N")).Options);
        List<WorkflowStep> steps = RecipeSteps.Of(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        foreach (WorkflowStep step in steps)
            step.WorkflowDefinitionId = definitionId;
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = definitionId,
            ProjectId = projectId,
            Name = "changes",
            Kind = WorkflowDefinitionKind.CompositionReplay,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        });
        db.WorkflowExecutions.Add(new WorkflowExecution { Id = executionId, ProjectId = projectId, OrganizationId = Guid.NewGuid(), WorkflowDefinitionId = definitionId, Status = ExecutionStatus.Queued });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeFalse();
        plan.Steps.Select(Signature).Should().Equal(steps.OrderBy(s => s.StepOrder).Select(Signature));
    }

    [Fact]
    public async Task Converting_supersedes_a_downstream_result_as_well_as_the_film_step()
    {
        (WorkflowEngineDbContext db, Guid executionId, Guid snapshotId) = await SeedOldSnapshotAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = db;

        WorkflowStep compile = await db.WorkflowSteps.AsNoTracking().SingleAsync(s => s.WorkflowDefinitionId == snapshotId && s.StepType == StepType.VideoCompile);
        WorkflowStep upstream = await db.WorkflowSteps.AsNoTracking().FirstAsync(s => s.WorkflowDefinitionId == snapshotId && s.StepType == StepType.VideoAnalyze);
        WorkflowStep downstream = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = snapshotId,
            AgentDefinitionId = upstream.AgentDefinitionId,
            StepOrder = compile.StepOrder + 1,
            StepType = StepType.Conditional
        };
        db.WorkflowSteps.Add(downstream);
        Guid upstreamResultId = Guid.NewGuid(), filmResultId = Guid.NewGuid(), downstreamResultId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        db.WorkflowStepResults.AddRange(
            new WorkflowStepResult { Id = upstreamResultId, WorkflowExecutionId = executionId, WorkflowStepId = upstream.Id, Status = StepStatus.Completed, ExecutedAt = now.AddMinutes(-3), CompletedAt = now.AddMinutes(-3) },
            new WorkflowStepResult { Id = filmResultId, WorkflowExecutionId = executionId, WorkflowStepId = compile.Id, Status = StepStatus.Completed, ExecutedAt = now.AddMinutes(-2), CompletedAt = now.AddMinutes(-2) },
            new WorkflowStepResult { Id = downstreamResultId, WorkflowExecutionId = executionId, WorkflowStepId = downstream.Id, Status = StepStatus.Completed, ExecutedAt = now.AddMinutes(-1), CompletedAt = now.AddMinutes(-1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await ExecutionSnapshotter.PrepareAsync(db, await ReloadAsync(db, executionId), CancellationToken.None, newEngine: true);

        db.ChangeTracker.Clear();
        (await db.WorkflowStepResults.SingleAsync(r => r.Id == filmResultId)).SupersededAt.Should().NotBeNull();
        (await db.WorkflowStepResults.SingleAsync(r => r.Id == downstreamResultId)).SupersededAt.Should().NotBeNull();
        (await db.WorkflowStepResults.SingleAsync(r => r.Id == upstreamResultId)).SupersededAt.Should().BeNull();
    }

    [Fact]
    public void A_snapshot_with_no_template_key_and_no_agent_types_is_refused_by_name()
    {
        List<WorkflowStep> steps = RecipeSteps.Of(WorkflowTemplateCatalog.SoundEffectsTemplateKey);

        Action convert = () => NewEngine.ConvertStoredRun(
            templateKey: null, steps, agentTypes: null, context: null, renderAgentId: Guid.NewGuid(), runFileName: null);

        NewEngineNotSupportedException refusal = convert.Should().Throw<NewEngineNotSupportedException>().Which;
        refusal.Code.Should().Be(NewEngine.RefusalCode);
    }

    [Fact]
    public void A_snapshot_with_no_template_key_and_a_partially_missing_agent_type_map_is_refused_by_name()
    {
        List<WorkflowStep> steps = RecipeSteps.Of(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        Dictionary<Guid, AgentType> partial = steps.Skip(1).ToDictionary(s => s.AgentDefinitionId, _ => AgentType.VideoTransform);

        Action convert = () => NewEngine.ConvertStoredRun(
            templateKey: null, steps, partial, context: null, renderAgentId: Guid.NewGuid(), runFileName: null);

        NewEngineNotSupportedException refusal = convert.Should().Throw<NewEngineNotSupportedException>().Which;
        refusal.Code.Should().Be(NewEngine.RefusalCode);
    }

    private static string Signature(WorkflowStep step) =>
        string.Join("|", typeof(WorkflowStep).GetProperties()
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={p.GetValue(step)}"));

    private static async Task<WorkflowExecution> ReloadAsync(WorkflowEngineDbContext db, Guid executionId) =>
        await db.WorkflowExecutions
            .Include(e => e.WorkflowDefinition)
            .ThenInclude(w => w.Steps)
            .SingleAsync(e => e.Id == executionId);

    private static async Task<(WorkflowEngineDbContext Db, Guid ExecutionId, Guid SnapshotId)> SeedOldSnapshotAsync(string templateKey)
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(templateKey)!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        List<AgentDefinition> agents = [];
        for (int i = 0; i < steps.Count; i++)
        {
            steps[i].WorkflowDefinitionId = workflowId;
            agents.Add(new AgentDefinition { Id = steps[i].AgentDefinitionId, Name = "a" + i, AgentType = template.Steps[i].AgentType, OrganizationId = organizationId });
        }

        agents.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("src-" + Guid.NewGuid().ToString("N")).Options);
        db.AgentDefinitions.AddRange(agents);
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = templateKey,
            Kind = WorkflowDefinitionKind.Standard,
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
            Status = ExecutionStatus.Failed
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        WorkflowExecution run = await ReloadAsync(db, executionId);
        await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: false);
        Guid snapshotId = run.SnapshotDefinitionId!.Value;
        db.ChangeTracker.Clear();
        return (db, executionId, snapshotId);
    }
}
