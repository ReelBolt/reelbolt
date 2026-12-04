using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The API's refusal at a start and the engine's snapshot judge a run with only a legacy archive pointer by the same rule.</summary>
public class NewEngineStartTests
{
    [Fact]
    public async Task A_run_with_only_an_archive_snapshot_pointer_converts_on_both_the_api_and_the_engine()
    {
        Guid projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), executionId = Guid.NewGuid(), archiveId = Guid.NewGuid();
        string dbName = "ne-" + Guid.NewGuid().ToString("N");
        WorkflowStep compile = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = StepType.VideoCompile };

        await using WorkflowEngineDbContext engineDb = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(dbName).Options);
        WorkflowDefinition workflow = new()
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = "custom",
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = [compile]
        };
        // The legacy archive: a snapshot-kind definition the engine did not take for this run.
        WorkflowDefinition archive = new()
        {
            Id = archiveId,
            ProjectId = projectId,
            Name = "w",
            Kind = WorkflowDefinitionKind.ExecutionSnapshot,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        WorkflowExecution execution = new()
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            SnapshotDefinitionId = archiveId,
            Status = ExecutionStatus.Running
        };
        engineDb.WorkflowDefinitions.AddRange(workflow, archive);
        engineDb.WorkflowExecutions.Add(execution);
        await engineDb.SaveChangesAsync();
        engineDb.ChangeTracker.Clear();

        // API: the stored pointer is not an engine-taken snapshot, so the start is judged as a start with no snapshot.
        await using InferenceApiDbContext apiDb = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(dbName).Options);
        WorkflowExecution apiView = await apiDb.WorkflowExecutions.SingleAsync(e => e.Id == executionId);
        bool hasSnapshot = await ExecutionResumability.HasEngineTakenSnapshotAsync(apiDb, apiView, CancellationToken.None);
        hasSnapshot.Should().BeFalse();
        NewEngine.CheckStart(true, hasSnapshot, "custom", [compile]).Should().BeNull();

        engineDb.AgentDefinitions.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        await engineDb.SaveChangesAsync();

        WorkflowExecution run = await engineDb.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);
        run.SnapshotDefinitionId = null;
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(engineDb, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
        plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    private static async Task<WorkflowExecution> LoadedAsync(WorkflowEngineDbContext db, Guid executionId) =>
        await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);

    private static async Task<(WorkflowEngineDbContext Db, Guid ExecutionId)> SeedCompileOnlyRunAsync(bool withRenderAgent)
    {
        Guid projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), executionId = Guid.NewGuid();
        WorkflowStep compile = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = StepType.VideoCompile };
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>()
            .UseInMemoryDatabase("renderer-" + Guid.NewGuid().ToString("N")).Options);
        if (withRenderAgent)
            db.AgentDefinitions.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = "custom",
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
        db.ChangeTracker.Clear();
        return (db, executionId);
    }

    [Fact]
    public async Task A_converted_run_records_the_run_timeline_renderer_and_keeps_it_on_the_next_dispatch()
    {
        (WorkflowEngineDbContext db, Guid executionId) = await SeedCompileOnlyRunAsync(withRenderAgent: true);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution run = await LoadedAsync(db, executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer);
        run.RendererReason.Should().BeNull();

        db.ChangeTracker.Clear();
        WorkflowExecution again = await LoadedAsync(db, executionId);
        await ExecutionSnapshotter.PrepareAsync(db, again, CancellationToken.None, newEngine: true);
        again.Renderer.Should().Be(NewEngine.RunTimelineRenderer);
        again.RendererReason.Should().BeNull();
    }

    [Fact]
    public async Task With_the_switch_off_a_run_records_the_previous_renderer_with_no_reason()
    {
        (WorkflowEngineDbContext db, Guid executionId) = await SeedCompileOnlyRunAsync(withRenderAgent: false);
        await using WorkflowEngineDbContext hold = db;

        WorkflowExecution run = await LoadedAsync(db, executionId);
        await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: false);

        run.Renderer.Should().Be(NewEngine.PreviousRenderer);
        run.RendererReason.Should().BeNull();
    }

    /// <summary>The promo as a stored workflow whose agents are those of the template, except that <paramref name="removed"/> is a plain video agent. Built fresh for each context.</summary>
    private static (List<AgentDefinition> Agents, WorkflowDefinition Workflow, WorkflowExecution Execution) PromoRows(
        string key, AgentType? removed, IReadOnlyList<Guid> agentIds, Guid workflowId, Guid projectId, Guid executionId, Guid organizationId)
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        List<AgentDefinition> agents = [];
        for (int i = 0; i < steps.Count; i++)
        {
            steps[i].AgentDefinitionId = agentIds[i];
            steps[i].WorkflowDefinitionId = workflowId;
            AgentType type = template.Steps[i].AgentType == removed ? AgentType.VideoTransform : template.Steps[i].AgentType;
            agents.Add(new AgentDefinition { Id = agentIds[i], Name = "a" + i, AgentType = type });
        }

        WorkflowDefinition workflow = new()
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = key,
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        };
        WorkflowExecution execution = new()
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = organizationId,
            WorkflowDefinitionId = workflowId,
            Status = ExecutionStatus.Running
        };
        return (agents, workflow, execution);
    }

    private static async Task<(InferenceApiDbContext Api, WorkflowEngineDbContext Engine, Guid WorkflowId, Guid ExecutionId, Guid OrganizationId)> SeedPromoAsync(string key, AgentType? removed)
    {
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        Guid[] agentIds = [.. Enumerable.Range(0, WorkflowTemplateCatalog.GetByKey(key)!.Steps.Count).Select(_ => Guid.NewGuid())];
        // The API and the engine have their own stores: each is seeded with the same rows.
        InferenceApiDbContext api = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase("ne-api-" + Guid.NewGuid().ToString("N")).Options);
        WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("ne-eng-" + Guid.NewGuid().ToString("N")).Options);
        var forApi = PromoRows(key, removed, agentIds, workflowId, projectId, executionId, organizationId);
        api.AgentDefinitions.AddRange(forApi.Agents);
        api.WorkflowDefinitions.Add(forApi.Workflow);
        await api.SaveChangesAsync();
        var forEngine = PromoRows(key, removed, agentIds, workflowId, projectId, executionId, organizationId);
        engine.AgentDefinitions.AddRange(forEngine.Agents);
        engine.WorkflowDefinitions.Add(forEngine.Workflow);
        engine.WorkflowExecutions.Add(forEngine.Execution);
        await engine.SaveChangesAsync();
        return (api, engine, workflowId, executionId, organizationId);
    }

    [Theory]
    [InlineData("lean-context-promo", AgentType.ScriptwriterAgent)]
    [InlineData("quick-win-promo", AgentType.AuthorAgent)]
    public async Task An_edited_promo_without_its_scriptwriter_or_author_starts_on_the_previous_renderer(string key, AgentType removed)
    {
        (InferenceApiDbContext apiDb, WorkflowEngineDbContext engineDb, Guid workflowId, Guid executionId, Guid organizationId) = await SeedPromoAsync(key, removed);
        await using InferenceApiDbContext apiHold = apiDb;
        await using WorkflowEngineDbContext engineHold = engineDb;

        WorkflowDefinition stored = await apiDb.WorkflowDefinitions.Include(w => w.Steps).SingleAsync(w => w.Id == workflowId);
        (await NewEngineStartCheck.CheckAsync(apiDb, organizationId, true, false, stored, NewEngineStartCheck.StartSettings.None, CancellationToken.None)).Should().BeNull();

        WorkflowExecution run = await engineDb.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(engineDb, run, CancellationToken.None, newEngine: true);

        NewEngine.IsConverted(plan.Steps).Should().BeFalse();
        plan.Steps.Should().NotContain(s => s.StepType == StepType.ResolveRunTimeline);
        run.Renderer.Should().Be(NewEngine.PreviousRenderer);
        run.RendererReason.Should().Be(NewEngine.PreviousRendererReasons.PromoMissingAgents);
    }

    [Fact]
    public async Task The_shipped_promo_is_not_refused_for_its_agents_by_the_api_check()
    {
        (InferenceApiDbContext apiDb, WorkflowEngineDbContext engineDb, Guid workflowId, _, Guid organizationId) = await SeedPromoAsync("lean-context-promo", null);
        await using InferenceApiDbContext apiHold = apiDb;
        await using WorkflowEngineDbContext engineHold = engineDb;
        WorkflowDefinition stored = await apiDb.WorkflowDefinitions.Include(w => w.Steps).SingleAsync(w => w.Id == workflowId);

        (await NewEngineStartCheck.CheckAsync(apiDb, organizationId, true, false, stored, NewEngineStartCheck.StartSettings.None, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Compiles_that_disagree_on_a_mapped_encoder_setting_are_refused_at_start_by_the_shared_check()
    {
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        await using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("ne-carry-" + Guid.NewGuid().ToString("N")).Options);

        List<WorkflowStep> steps = RecipeSteps.Of(VideoAppTemplates.EditMyVideoKey);
        foreach (WorkflowStep step in steps)
            step.WorkflowDefinitionId = workflowId;
        WorkflowStep[] compiles = [.. steps.Where(s => s.StepType == StepType.VideoCompile).OrderBy(s => s.StepOrder)];
        compiles.Should().HaveCount(2);
        SetCrf(compiles[0], 18);
        SetCrf(compiles[1], 30);
        steps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            StepOrder = steps.Max(s => s.StepOrder) + 1,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}"""
        });

        WorkflowDefinition workflow = new()
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "edit",
            TemplateKey = VideoAppTemplates.EditMyVideoKey,
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        };
        db.WorkflowDefinitions.Add(workflow);
        await db.SaveChangesAsync();

        NewEngine.StartRefusal? refusal = await NewEngineStartCheck.CheckAsync(
            db, organizationId, true, false, workflow, NewEngineStartCheck.StartSettings.None, CancellationToken.None);

        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(NewEngine.OffCode);
        refusal.Message.Should().Contain("video quality setting");
    }

    private static void SetCrf(WorkflowStep compile, int crf)
    {
        System.Text.Json.Nodes.JsonObject config = System.Text.Json.Nodes.JsonNode.Parse(compile.VideoCompileConfigJson ?? "{}")!.AsObject();
        config["crf"] = crf;
        compile.VideoCompileConfigJson = config.ToJsonString();
    }

    [Fact]
    public async Task An_unbound_start_skips_a_compile_behind_an_input_decided_conditional_and_the_bound_pass_judges_only_the_chosen_branch()
    {
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        await using InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("ne-unbound-" + Guid.NewGuid().ToString("N")).Options);
        AppManifest manifest = new(
            Version: AppManifestVocabulary.Version2, Title: "t", Tagline: "t", Category: "footage",
            Inputs: [new AppManifestInput(AppManifestVocabulary.KindInput, Id: "useCompile", Type: "toggle", Label: "Compile")]);
        List<WorkflowStep> steps =
        [
            new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = StepType.Conditional, ConditionExpression = "input.useCompile", TrueBranchStepOrder = "end", FalseBranchStepOrder = "2" },
            new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 2, StepType = StepType.VideoCompile, VideoCompileConfigJson = """{"version":1,"videoCodec":"vp9"}""" }
        ];
        WorkflowDefinition workflow = new()
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "conditional",
            TemplateKey = WorkflowTemplateCatalog.SoundEffectsTemplateKey,
            AppManifestJson = AppManifestJson.Serialize(manifest),
            Kind = WorkflowDefinitionKind.Standard,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        };
        db.WorkflowDefinitions.Add(workflow);
        await db.SaveChangesAsync();

        (await NewEngineStartCheck.CheckAsync(db, organizationId, true, false, workflow, null, CancellationToken.None))
            .Should().BeNull("no input value chooses the branch, so the compile it guards is left to the bound pass");

        (await NewEngineStartCheck.CheckAsync(db, organizationId, true, false, workflow, Bound(useCompile: true), CancellationToken.None))
            .Should().BeNull("the chosen branch skips the compile");

        NewEngine.StartRefusal refusal = (await NewEngineStartCheck.CheckAsync(db, organizationId, true, false, workflow, Bound(useCompile: false), CancellationToken.None))!;
        refusal.Code.Should().Be(NewEngine.OffCode);
        refusal.Message.Should().Contain("video codec");

        static NewEngineStartCheck.StartSettings Bound(bool useCompile) =>
            new(
                new ReelBolt.Shared.Briefs.StoredRunBrief(Inputs: new Dictionary<string, System.Text.Json.JsonElement>
                {
                    ["useCompile"] = System.Text.Json.JsonSerializer.SerializeToElement(useCompile)
                }),
                Style: null, ForcesReencode: false, OutputFormat: null);
    }

    [Theory]
    [InlineData(WorkflowDefinitionKind.AudioCleanup, StepType.AudioCleanup)]
    [InlineData(WorkflowDefinitionKind.VideoEnhance, StepType.VideoEnhance)]
    public async Task The_hidden_one_step_enhance_and_cleanup_runs_are_not_rewritten_with_the_switch_on(WorkflowDefinitionKind kind, StepType stepType)
    {
        Guid workflowId = Guid.NewGuid();
        await using WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("ne-" + Guid.NewGuid().ToString("N")).Options);
        WorkflowStep step = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = workflowId, StepOrder = 1, StepType = stepType };
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = Guid.NewGuid(),
            Name = "hidden",
            Kind = kind,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = [step]
        });
        WorkflowExecution execution = new() { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), WorkflowDefinitionId = workflowId, Status = ExecutionStatus.Running };
        db.WorkflowExecutions.Add(execution);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync();
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None, newEngine: true);

        plan.Steps.Should().ContainSingle().Which.StepType.Should().Be(stepType);
        run.SnapshotDefinitionId.Should().BeNull("a hidden run is never snapshotted or rewritten");
        (await db.WorkflowSteps.CountAsync()).Should().Be(1);
    }
}
