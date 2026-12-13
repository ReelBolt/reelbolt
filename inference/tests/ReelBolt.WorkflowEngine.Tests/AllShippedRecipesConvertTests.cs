using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.Replay;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

internal static class ConversionSeeds
{
    internal sealed record Seeded(WorkflowEngineDbContext Db, Guid ExecutionId, Guid StepsDefinitionId, List<WorkflowStep> Stored);

    internal static async Task<Seeded> SeedAsync(
        string? templateKey, List<WorkflowStep> steps, IReadOnlyDictionary<Guid, AgentType> agentTypes, WorkflowDefinitionKind kind, bool snapshot)
    {
        Guid workflowId = Guid.NewGuid(), projectId = Guid.NewGuid(), executionId = Guid.NewGuid(), organizationId = Guid.NewGuid();
        List<AgentDefinition> agents = [];
        foreach (WorkflowStep step in steps)
        {
            step.WorkflowDefinitionId = workflowId;
            if (agents.All(a => a.Id != step.AgentDefinitionId))
                agents.Add(new AgentDefinition { Id = step.AgentDefinitionId, Name = "a" + agents.Count, AgentType = agentTypes[step.AgentDefinitionId], OrganizationId = organizationId });
        }

        agents.Add(new AgentDefinition { Id = Guid.NewGuid(), Name = "render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase("seed-" + Guid.NewGuid().ToString("N")).Options);
        db.AgentDefinitions.AddRange(agents);
        db.WorkflowDefinitions.Add(new WorkflowDefinition
        {
            Id = workflowId,
            ProjectId = projectId,
            Name = "w",
            TemplateKey = templateKey,
            Kind = kind == WorkflowDefinitionKind.CompositionReplay ? kind : WorkflowDefinitionKind.Standard,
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
            run.Renderer = "previous_renderer";
            await db.SaveChangesAsync();
            stepsDefinitionId = snapshotDefinition.Id;
            db.ChangeTracker.Clear();
        }

        return new Seeded(db, executionId, stepsDefinitionId, stored);
    }

    internal static async Task<WorkflowExecution> ReloadAsync(WorkflowEngineDbContext db, Guid executionId) =>
        await db.WorkflowExecutions.Include(e => e.WorkflowDefinition).ThenInclude(w => w.Steps).SingleAsync(e => e.Id == executionId);

    internal static (List<WorkflowStep> Steps, Dictionary<Guid, AgentType> AgentTypes) OfTemplate(WorkflowTemplateDefinition template)
    {
        template = RecipeSteps.Legacy(template);
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        Dictionary<Guid, AgentType> types = [];
        for (int i = 0; i < steps.Count; i++)
            types[steps[i].AgentDefinitionId] = template.Steps[i].AgentType;
        return (steps, types);
    }

    internal static WorkflowStep Step(int order, StepType type, AgentType agent, Dictionary<Guid, AgentType> types, string? compileConfig = null)
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepOrder = order, StepType = type, AgentDefinitionId = Guid.NewGuid(), PlanConfigJson = compileConfig };
        types[step.AgentDefinitionId] = agent;
        return step;
    }

    internal const string LoneCompileConfig = """{"version":1,"decision":{"from":"Previous"},"analysisStepOrder":1}""";

    internal static WorkflowStep FromRequest(CreateWorkflowStepRequest request)
    {
        WorkflowStep step = new() { Id = Guid.NewGuid(), StepType = Enum.Parse<StepType>(request.StepType ?? nameof(StepType.Agent)) };
        foreach (PropertyInfo source in typeof(CreateWorkflowStepRequest).GetProperties().Where(p => p.Name != nameof(CreateWorkflowStepRequest.StepType)))
        {
            PropertyInfo? target = typeof(WorkflowStep).GetProperty(source.Name);
            if (target is { CanWrite: true } && target.PropertyType == source.PropertyType)
                target.SetValue(step, source.GetValue(request));
        }

        return step;
    }
}

public class AllShippedRecipesConvertTests
{
    private static readonly IReadOnlyDictionary<AgentType, Guid> PatchAgents = Enum.GetValues<AgentType>().ToDictionary(t => t, _ => Guid.NewGuid());

    public static IEnumerable<object[]> EveryTemplateKey() =>
        WorkflowTemplateCatalog.GetAll().Select(t => t.Key)

            .Concat(VideoAppTemplates.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(k => new object[] { k });

    public static IEnumerable<object[]> EveryPatchedRecipe() =>
        WorkflowTemplateCatalog.BaseTemplates.SelectMany(template =>
            RecipePatches.Ids.Select(id => new[] { id }).Append([.. RecipePatches.Ids])
                .Select(patches => new object[] { template.Key, string.Join("+", patches) }));

    private static WorkflowTemplateDefinition TemplateOf(string key) =>
        WorkflowTemplateCatalog.GetByKey(key) ?? WorkflowTemplateCatalog.GetByKey(key)!;

    private static async Task AssertStartsOnTheNewEngineAsync(string? key, ConversionSeeds.Seeded seeded, IReadOnlyDictionary<Guid, AgentType> types, string label)
    {
        await using WorkflowEngineDbContext db = seeded.Db;
        NewEngine.Assessment assessment = NewEngine.Assess(key, seeded.Stored, types);
        assessment.UnreadableSetting.Should().BeNull(label);
        assessment.MissingPlanStep.Should().BeNull(label);
        bool hasCompile = seeded.Stored.Any(s => s.StepType == StepType.VideoCompile);
        if (hasCompile)
            assessment.EditionKey.Should().NotBeNull(label);

        WorkflowExecution run = await ConversionSeeds.ReloadAsync(db, seeded.ExecutionId);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, run, CancellationToken.None);

        run.Renderer.Should().Be(NewEngine.RunTimelineRenderer, label);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, label);
        if (assessment.EditionKey is not null)
        {
            NewEngine.IsConverted(plan.Steps).Should().BeTrue(label);
            plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender, label);
        }
        else
        {
            plan.Steps.Select(s => (s.StepOrder, s.StepType)).Should().Equal(seeded.Stored.OrderBy(s => s.StepOrder).Select(s => (s.StepOrder, s.StepType)), label);
        }
    }

    [Theory]
    [MemberData(nameof(EveryTemplateKey))]
    public async Task Every_shipped_template_and_edition_starts_on_the_new_engine_with_no_refusal_and_no_compile(string key)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(TemplateOf(key));
        (List<WorkflowStep> steps, Dictionary<Guid, AgentType> types) = ConversionSeeds.OfTemplate(template);
        ConversionSeeds.Seeded seeded = await ConversionSeeds.SeedAsync(template.Key, steps, types, WorkflowDefinitionKind.Standard, snapshot: false);

        await AssertStartsOnTheNewEngineAsync(template.Key, seeded, types, key);
    }

    [Theory]
    [MemberData(nameof(EveryTemplateKey))]
    public async Task Every_shipped_template_and_edition_as_an_old_stored_snapshot_converts_with_no_refusal_and_no_compile(string key)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(TemplateOf(key));
        (List<WorkflowStep> steps, Dictionary<Guid, AgentType> types) = ConversionSeeds.OfTemplate(template);
        ConversionSeeds.Seeded seeded = await ConversionSeeds.SeedAsync(template.Key, steps, types, WorkflowDefinitionKind.ExecutionSnapshot, snapshot: true);
        await using WorkflowEngineDbContext db = seeded.Db;

        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(db, await ConversionSeeds.ReloadAsync(db, seeded.ExecutionId), CancellationToken.None);

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile, key);
        if (seeded.Stored.Any(s => s.StepType == StepType.VideoCompile))
        {
            NewEngine.IsConverted(plan.Steps).Should().BeTrue(key);
            plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender, key);
        }
    }

    [Theory]
    [MemberData(nameof(EveryPatchedRecipe))]
    public async Task Every_recipe_a_patch_produces_starts_on_the_new_engine_and_a_refused_patch_is_a_stated_refusal(string baseKey, string patchSet)
    {
        List<CreateWorkflowStepRequest> requests =
        [
            .. WorkflowTemplateCatalog.BaseByKey(baseKey)!.Steps.Select((s, i) => AssistantStepShapes.FromTemplateStep(s, i + 1, PatchAgents))
        ];
        string label = $"{baseKey} + {patchSet}";

        RecipePatchOutcome outcome = RecipePatches.ApplyAll(requests, RecipePatches.Normalize(patchSet.Split('+'), out _), PatchAgents);

        if (outcome.Refusal is not null)
        {
            outcome.Refusal.Should().NotBeNullOrWhiteSpace(label);
            return;
        }

        Dictionary<Guid, AgentType> agentTypes = PatchAgents.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key);
        List<WorkflowStep> steps = [.. outcome.Steps!.Select(ConversionSeeds.FromRequest)];
        ConversionSeeds.Seeded seeded = await ConversionSeeds.SeedAsync(null, steps, agentTypes, WorkflowDefinitionKind.Standard, snapshot: false);

        await AssertStartsOnTheNewEngineAsync(null, seeded, agentTypes, label);
    }

    [Fact]
    public void The_patch_catalog_produces_at_least_one_recipe_so_the_patched_theory_is_not_vacuous()
    {
        int produced = WorkflowTemplateCatalog.BaseTemplates.Count(template =>
        {
            List<CreateWorkflowStepRequest> requests =
                [.. template.Steps.Select((s, i) => AssistantStepShapes.FromTemplateStep(s, i + 1, PatchAgents))];
            return RecipePatches.Ids.Any(id => RecipePatches.ApplyAll(requests, [id], PatchAgents).Refusal is null);
        });

        produced.Should().BeGreaterThan(0);
    }
}
