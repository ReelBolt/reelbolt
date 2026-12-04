using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Inference.Api.Services.Compositions;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.WorkflowEngine.Services.Styles;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The replay builders convert a stored old run before they plan, and a resume says which film step it re-runs.</summary>
public class StoredRunReplayConversionTests
{
    [Fact]
    public async Task A_composition_revision_of_an_old_run_converts_the_source_before_it_plans()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync();
            await using InferenceApiDbContext db = seeded.Db;
            string filmKey = seeded.FilmKey;
            CompositionWorkspaceVersion head = new()
            {
                Id = Guid.NewGuid(),
                WorkspaceId = Guid.NewGuid(),
                ProjectId = seeded.ProjectId,
                VersionNumber = 1,
                RenderOutputStorageKey = filmKey,
                CreatedByExecutionId = seeded.ExecutionId
            };

            (CompositionReplaySource? source, string? reason, string? code) = await CompositionReplaySources.ResolveAsync(
                db, seeded.ProjectId, seeded.Execution, head, [head], null, CancellationToken.None, enabled: true);

            code.Should().BeNull(reason);
            source.Should().NotBeNull();
            NewEngine.IsConverted(source!.Steps).Should().BeTrue();
            source.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);

            CompositionReplayPlan plan = source.Plan(CompositionCutPolicy.KeepCut);
            HashSet<int> orders = [.. source.Steps.Select(s => s.StepOrder)];
            plan.Steps.Select(p => p.StepOrder).Should().BeSubsetOf(orders);
            source.Steps.Single(s => s.StepOrder == plan.RevisedStepOrder).StepType.Should().Be(StepType.TimelineRender);
        });
    }

    [Fact]
    public async Task A_change_request_replay_of_an_old_run_converts_the_source_and_maps_its_target_order()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync();
            await using InferenceApiDbContext db = seeded.Db;

            StepChangeSourceResolution resolution = await StepChangeRequestSources.ResolveAsync(
                db, seeded.ProjectId, seeded.ExecutionId, new StepChangeTarget(seeded.CompileOrder, null), CancellationToken.None, enabled: true);

            resolution.Found.Should().BeTrue(resolution.Message);
            StepChangeSource source = resolution.Source!;
            NewEngine.IsConverted(source.Steps).Should().BeTrue();
            source.Steps.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
            source.OrderMap.Should().NotBeNull();
            source.OrderMap![seeded.CompileOrder].Should().Be(seeded.CompileOrder + 1);
            resolution.Target!.StepOrder.Should().Be(seeded.CompileOrder + 1);

            CompositionReplayPlan plan = CompositionReplayPlanner.Plan(
                source.Steps, source.ResultIds, resolution.Target.StepOrder, CompositionCutPolicy.KeepCut,
                seeded.ExecutionId, seeded.WorkflowId);
            plan.Steps.Select(p => p.StepOrder).Should().BeSubsetOf(source.Steps.Select(s => s.StepOrder));
        });
    }

    [Fact]
    public async Task A_not_convertible_old_shape_is_refused_by_name_at_the_replay_route()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync(extraCompile: true);
            await using InferenceApiDbContext db = seeded.Db;
            CompositionWorkspaceVersion head = new()
            {
                Id = Guid.NewGuid(),
                WorkspaceId = Guid.NewGuid(),
                ProjectId = seeded.ProjectId,
                VersionNumber = 1,
                RenderOutputStorageKey = seeded.FilmKey,
                CreatedByExecutionId = seeded.ExecutionId
            };

            (CompositionReplaySource? source, _, string? code) = await CompositionReplaySources.ResolveAsync(
                db, seeded.ProjectId, seeded.Execution, head, [head], null, CancellationToken.None, enabled: true);
            source.Should().BeNull();
            code.Should().Be(NewEngine.RefusalCode);

            StepChangeSourceResolution step = await StepChangeRequestSources.ResolveAsync(
                db, seeded.ProjectId, seeded.ExecutionId, new StepChangeTarget(seeded.CompileOrder, null), CancellationToken.None, enabled: true);
            step.Found.Should().BeFalse();
            step.StatusCode.Should().Be(409);
            step.Code.Should().Be(NewEngine.RefusalCode);
        });
    }

    [Fact]
    public async Task A_resume_that_re_runs_the_film_step_names_it_and_a_feature_off_resume_names_nothing()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync();
            await using InferenceApiDbContext db = seeded.Db;
            WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.StepResults).SingleAsync(e => e.Id == seeded.ExecutionId);
            List<WorkflowStep> snapshotSteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == seeded.SnapshotId).OrderBy(s => s.StepOrder).ToListAsync();

            NewEngineStartCheck.EngineConversionPreview? preview =
                await NewEngineStartCheck.PreviewResumeConversionAsync(db, run, snapshotSteps, enabled: true, CancellationToken.None);

            preview.Should().NotBeNull();
            preview!.Converted.Should().BeTrue();
            preview.ReRanFromStepOrder.Should().Be(seeded.CompileOrder + 1);

            (await NewEngineStartCheck.PreviewResumeConversionAsync(db, run, snapshotSteps, enabled: false, CancellationToken.None))
                .Should().BeNull();
        });
    }

    [Fact]
    public async Task A_resume_preview_counts_a_failed_film_result_the_dispatch_will_re_run()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync(filmStatus: StepStatus.Failed);
            await using InferenceApiDbContext db = seeded.Db;
            WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.StepResults).SingleAsync(e => e.Id == seeded.ExecutionId);
            List<WorkflowStep> snapshotSteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == seeded.SnapshotId).OrderBy(s => s.StepOrder).ToListAsync();

            NewEngineStartCheck.EngineConversionPreview? preview =
                await NewEngineStartCheck.PreviewResumeConversionAsync(db, run, snapshotSteps, enabled: true, CancellationToken.None);

            preview.Should().NotBeNull();
            preview!.ReRanFromStepOrder.Should().Be(seeded.CompileOrder + 1);
        });
    }

    [Fact]
    public async Task The_resume_quote_charges_the_film_step_the_conversion_re_runs()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync();
            await using InferenceApiDbContext db = seeded.Db;
            WorkflowStep compile = await db.WorkflowSteps.AsNoTracking()
                .SingleAsync(s => s.WorkflowDefinitionId == seeded.SnapshotId && s.StepType == StepType.VideoCompile);
            WorkflowStep upstream = await db.WorkflowSteps.AsNoTracking()
                .FirstAsync(s => s.WorkflowDefinitionId == seeded.SnapshotId && s.StepType == StepType.VideoAnalyze);
            db.WorkflowSteps.Add(new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = seeded.SnapshotId,
                AgentDefinitionId = upstream.AgentDefinitionId,
                StepOrder = compile.StepOrder + 1,
                StepType = StepType.Conditional
            });
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = seeded.ExecutionId,
                WorkflowStepId = upstream.Id,
                Status = StepStatus.Completed,
                ExecutedAt = DateTime.UtcNow.AddMinutes(-3),
                CompletedAt = DateTime.UtcNow.AddMinutes(-3)
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.StepResults).SingleAsync(e => e.Id == seeded.ExecutionId);
            List<WorkflowStep> snapshotSteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == seeded.SnapshotId).OrderBy(s => s.StepOrder).ToListAsync();
            NewEngineStartCheck.EngineConversionPreview preview =
                (await NewEngineStartCheck.PreviewResumeConversionAsync(db, run, snapshotSteps, enabled: true, CancellationToken.None))!;

            IReadOnlyCollection<int> quotedBefore = ResumeEstimateFrontier.ChargedStepOrders(snapshotSteps, run.StepResults);
            IReadOnlyCollection<int> quotedAfter = ResumeEstimateFrontier.ChargedStepOrders(
                preview.ConvertedSteps!, run.StepResults, preview.ReRanFromStepOrder);
            int renderOrder = preview.ConvertedSteps!.Single(s => s.StepType == StepType.TimelineRender).StepOrder;

            quotedBefore.Should().NotBeEmpty();
            quotedBefore.Should().NotContain(seeded.CompileOrder);
            quotedAfter.Should().Contain(preview.ReRanFromStepOrder!.Value);
            quotedAfter.Should().Contain(renderOrder);
        });
    }

    [Fact]
    public void The_resume_response_serializes_engine_conversion_and_omits_it_when_null()
    {
        WorkflowExecutionResponse response = new(
            Guid.NewGuid(), Guid.NewGuid(), "Queued", null, null, 0, null, null, null, [], []);

        string converted = System.Text.Json.JsonSerializer.Serialize(
            response with { EngineConversion = new EngineConversionResponse(true, 4) },
            System.Text.Json.JsonSerializerOptions.Web);
        converted.Should().Contain("\"engineConversion\":{\"converted\":true,\"reRanFromStepOrder\":4}");
        System.Text.Json.JsonSerializer.Serialize(response, System.Text.Json.JsonSerializerOptions.Web)
            .Should().NotContain("engineConversion");
    }

    [Fact]
    public async Task The_retry_pricing_seam_quotes_the_converted_film_step_and_the_render()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync();
            await using InferenceApiDbContext db = seeded.Db;
            WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.StepResults).SingleAsync(e => e.Id == seeded.ExecutionId);
            List<WorkflowStep> retrySteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == seeded.SnapshotId).OrderBy(s => s.StepOrder).ToListAsync();

            (IReadOnlyList<WorkflowStep> priced, IReadOnlyCollection<int> charged) =
                await NewEngineStartCheck.RetryPricingAsync(db, run, retrySteps, enabled: true, CancellationToken.None);

            priced.Should().Contain(s => s.StepType == StepType.ResolveRunTimeline);
            priced.Should().Contain(s => s.StepType == StepType.TimelineRender);
            int filmOrder = priced.Single(s => s.StepType == StepType.VideoCompile).StepOrder;
            int renderOrder = priced.Single(s => s.StepType == StepType.TimelineRender).StepOrder;
            charged.Should().Contain(filmOrder);
            charged.Should().Contain(renderOrder);
            retrySteps.Select(s => s.StepOrder).Should().NotContain(renderOrder);

            (IReadOnlyList<WorkflowStep> off, _) =
                await NewEngineStartCheck.RetryPricingAsync(db, run, retrySteps, enabled: false, CancellationToken.None);
            off.Should().NotContain(s => s.StepType == StepType.TimelineRender);
        });
    }

    [Fact]
    public async Task A_preview_with_a_style_and_format_resolves_the_same_conversion_as_dispatch()
    {
        await RunAsync(async () =>
        {
            Seeded seeded = await SeedAsync(
                styleConfigJson: StyleJson.Serialize(new RunStyleSnapshot("s", null, null, new StyleConfig(Dynamics: StyleDynamics.Fast))),
                formatOverride: RunOutputFormat.Vertical);
            await using InferenceApiDbContext db = seeded.Db;
            WorkflowExecution run = await db.WorkflowExecutions.Include(e => e.StepResults).SingleAsync(e => e.Id == seeded.ExecutionId);
            List<WorkflowStep> snapshotSteps = await db.WorkflowSteps.AsNoTracking()
                .Where(s => s.WorkflowDefinitionId == seeded.SnapshotId).OrderBy(s => s.StepOrder).ToListAsync();

            NewEngineStartCheck.EngineConversionPreview? preview =
                await NewEngineStartCheck.PreviewResumeConversionAsync(db, run, snapshotSteps, enabled: true, CancellationToken.None);
            preview.Should().NotBeNull();

            IReadOnlyDictionary<Guid, AgentType> agentTypes = await db.AgentDefinitions.AsNoTracking()
                .Where(a => !a.IsBuiltIn).ToDictionaryAsync(a => a.Id, a => a.AgentType);
            AgentDefinition render = await db.AgentDefinitions.AsNoTracking().SingleAsync(a => a.IsBuiltIn && a.AgentType == AgentType.VideoTransform);
            WorkflowDefinition authored = await db.WorkflowDefinitions.AsNoTracking().SingleAsync(w => w.Id == seeded.WorkflowId);
            AppManifest? manifest = AppManifestJson.TryParse(authored.AppManifestJson);
            manifest.Should().NotBeNull();
            StoredRunBrief? brief = RunBriefJson.TryParse(run.RunBriefJson);
            List<WorkflowStep> copy = [.. snapshotSteps.Select(s =>
            {
                WorkflowStep c = WorkflowStepCloner.Clone(s, s.WorkflowDefinitionId);
                c.Id = s.Id;
                return c;
            })];
            RunSettingContext dispatchContext = RunSettingWriter.For(run, brief) with
            {
                ReachableStepOrders = NewEngine.ReachableStepOrders(manifest, copy, brief)
            };
            dispatchContext.ReachableStepOrders.Should().NotBeNull();
            NewEngine.StoredRunConversion dispatched = NewEngine.ConvertStoredRun(
                WorkflowTemplateCatalog.SoundEffectsTemplateKey, copy, agentTypes, dispatchContext, render.Id, runFileName: null);

            dispatched.Converted.Should().BeTrue();
            copy.Select(s => (s.StepOrder, s.StepType)).Should().Equal(preview!.ConvertedSteps!.Select(s => (s.StepOrder, s.StepType)));
        });
    }

    private static Task RunAsync(Func<Task> body) => body();

    private sealed record Seeded(
        InferenceApiDbContext Db,
        Guid ProjectId,
        Guid WorkflowId,
        Guid SnapshotId,
        Guid ExecutionId,
        WorkflowExecution Execution,
        int CompileOrder,
        string FilmKey);

    private static async Task<Seeded> SeedAsync(
        bool extraCompile = false, StepStatus filmStatus = StepStatus.Completed,
        string? styleConfigJson = null, RunOutputFormat? formatOverride = null)
    {
        const string key = WorkflowTemplateCatalog.SoundEffectsTemplateKey;
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Guid projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), snapshotId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        string filmKey = $"projects/{projectId}/outputFiles/film.mp4";
        List<AgentDefinition> agents = [];
        for (int i = 0; i < steps.Count; i++)
        {
            steps[i].WorkflowDefinitionId = snapshotId;
            agents.Add(new AgentDefinition { Id = steps[i].AgentDefinitionId, Name = "a" + i, AgentType = template.Steps[i].AgentType, OrganizationId = organizationId });
        }

        agents.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        if (extraCompile)
        {
            WorkflowStep extra = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = snapshotId,
                AgentDefinitionId = agents[0].Id,
                StepOrder = steps.Max(s => s.StepOrder) + 1,
                StepType = StepType.VideoCompile
            };
            steps.Add(extra);
        }

        WorkflowStep compile = steps.Last(s => s.StepType == StepType.VideoCompile);
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase("replay-" + Guid.NewGuid().ToString("N")).Options);
        db.AgentDefinitions.AddRange(agents);
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = key,
            Kind = WorkflowDefinitionKind.Standard,
            AppManifestJson = template.AppManifest is { } manifest ? AppManifestJson.Serialize(manifest) : null,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = snapshotId,
            ProjectId = projectId,
            Name = "w",
            Kind = WorkflowDefinitionKind.ExecutionSnapshot,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps = steps
        });
        DateTime done = DateTime.UtcNow;
        db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = executionId,
            ProjectId = projectId,
            OrganizationId = organizationId,
            WorkflowDefinitionId = workflowId,
            SnapshotDefinitionId = snapshotId,
            Status = ExecutionStatus.Passed,
            StartedAt = done,
            CompletedAt = done,
            StyleConfigJson = styleConfigJson,
            OutputFormatOverride = formatOverride
        });
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = executionId,
            WorkflowStepId = compile.Id,
            Status = filmStatus,
            Output = "film",
            OutputStorageKey = filmKey,
            ExecutedAt = done,
            CompletedAt = done
        });
        await db.SaveChangesAsync();

        WorkflowExecution execution = await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).SingleAsync(e => e.Id == executionId);
        return new Seeded(db, projectId, workflowId, snapshotId, executionId, execution, compile.StepOrder, filmKey);
    }
}
