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
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Snapshots;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Every shape an old stored run can have converts, or starts as stored, at the one dispatch seam with no refusal.</summary>
public class OldRunShapesConvertTests
{
    private static async Task<(ExecutionRunPlan Plan, ConversionSeeds.Seeded Seeded)> DispatchAsync(
        string? templateKey, List<WorkflowStep> steps, Dictionary<Guid, AgentType> types, WorkflowDefinitionKind kind = WorkflowDefinitionKind.ExecutionSnapshot, bool snapshot = true)
    {
        ConversionSeeds.Seeded seeded = await ConversionSeeds.SeedAsync(templateKey, steps, types, kind, snapshot);
        ExecutionRunPlan plan = await ExecutionSnapshotter.PrepareAsync(seeded.Db, await ConversionSeeds.ReloadAsync(seeded.Db, seeded.ExecutionId), CancellationToken.None);
        return (plan, seeded);
    }

    private static async Task<(ExecutionRunPlan Plan, ConversionSeeds.Seeded Seeded)> DispatchTemplateAsync(string key, string? storedKey)
    {
        (List<WorkflowStep> steps, Dictionary<Guid, AgentType> types) = ConversionSeeds.OfTemplate(WorkflowTemplateCatalog.GetByKey(key)!);
        return await DispatchAsync(storedKey, steps, types);
    }

    [Fact]
    public async Task A_compile_only_run_converts()
    {
        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchTemplateAsync(WorkflowTemplateCatalog.SoundEffectsTemplateKey, WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        await using WorkflowEngineDbContext hold = seeded.Db;

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(1);
    }

    [Fact]
    public async Task A_compile_with_rooms_run_converts_and_keeps_the_rooms()
    {
        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchTemplateAsync(VideoAppTemplates.EditMyVideoKey, VideoAppTemplates.EditMyVideoKey);
        await using WorkflowEngineDbContext hold = seeded.Db;

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().Contain(s => s.StepType == StepType.ColorGradeRoom);
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
    }

    [Fact]
    public async Task A_promo_composition_run_converts_to_one_render()
    {
        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchTemplateAsync(WorkflowTemplateCatalog.StarterTemplateKey, WorkflowTemplateCatalog.StarterTemplateKey);
        await using WorkflowEngineDbContext hold = seeded.Db;

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(1);
    }

    [Fact]
    public async Task A_compile_after_a_compile_run_converts_to_one_scoped_render_each()
    {
        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchTemplateAsync("video-derush-edit", "video-derush-edit");
        await using WorkflowEngineDbContext hold = seeded.Db;

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Where(s => s.StepType == StepType.TimelineRender).Should().HaveCount(2)
            .And.OnlyContain(s => s.TimelineRenderConfigJson!.Contains("scopeStepIds"));
    }

    [Fact]
    public async Task A_branch_that_jumps_over_a_compile_converts_and_keeps_the_jump_on_the_same_step()
    {
        Dictionary<Guid, AgentType> types = [];
        WorkflowStep analyze = ConversionSeeds.Step(1, StepType.VideoAnalyze, AgentType.VideoTransform, types);
        WorkflowStep conditional = ConversionSeeds.Step(2, StepType.Conditional, AgentType.VideoTransform, types);
        WorkflowStep skipped = ConversionSeeds.Step(3, StepType.VideoCompile, AgentType.VideoTransform, types, ConversionSeeds.LoneCompileConfig);
        WorkflowStep landing = ConversionSeeds.Step(4, StepType.VideoCompile, AgentType.VideoTransform, types, ConversionSeeds.LoneCompileConfig);
        conditional.TrueBranchStepOrder = "4";
        conditional.FalseBranchStepOrder = "3";

        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchAsync(null, [analyze, conditional, skipped, landing], types);
        await using WorkflowEngineDbContext hold = seeded.Db;
        Guid skippedId = seeded.Stored.Single(s => s.StepOrder == 3).Id, landingId = seeded.Stored.Single(s => s.StepOrder == 4).Id;

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        WorkflowStep stored = plan.Steps.Single(s => s.StepType == StepType.Conditional);
        int jumpTarget = int.Parse(stored.TrueBranchStepOrder!);
        int fallThrough = int.Parse(stored.FalseBranchStepOrder!);
        bool IsFilmChain(WorkflowStep step) => RenderPlanStep.Is(step) || RenderPlanStep.IsCutOnly(step);
        IsFilmChain(plan.Steps.Single(s => s.StepOrder == fallThrough)).Should().BeTrue();
        IsFilmChain(plan.Steps.Single(s => s.StepOrder == jumpTarget)).Should().BeTrue();
        plan.Steps.Single(s => s.Id == skippedId).StepOrder.Should().BeLessThan(jumpTarget);
        plan.Steps.Single(s => s.Id == skippedId).StepOrder.Should().BeGreaterThanOrEqualTo(fallThrough);
        plan.Steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(2);
        plan.Steps.Should().Contain(s => s.Id == landingId);
    }

    [Fact]
    public async Task A_rooms_only_run_starts_as_stored_with_no_refusal()
    {
        Dictionary<Guid, AgentType> types = [];
        List<WorkflowStep> steps =
        [
            ConversionSeeds.Step(1, StepType.VideoAnalyze, AgentType.VideoTransform, types),
            ConversionSeeds.Step(2, StepType.EditRoom, AgentType.VideoTransform, types),
            ConversionSeeds.Step(3, StepType.ColorGradeRoom, AgentType.VideoTransform, types),
        ];

        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchAsync(null, steps, types);
        await using WorkflowEngineDbContext hold = seeded.Db;

        plan.Steps.Select(s => (s.StepOrder, s.StepType)).Should().Equal(seeded.Stored.Select(s => (s.StepOrder, s.StepType)));
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public async Task A_media_step_beside_a_film_converts_with_no_refusal(StepType media)
    {
        Dictionary<Guid, AgentType> types = [];
        List<WorkflowStep> steps =
        [
            ConversionSeeds.Step(1, media, AgentType.VideoTransform, types),
            ConversionSeeds.Step(2, StepType.VideoCompile, AgentType.VideoTransform, types, ConversionSeeds.LoneCompileConfig),
        ];

        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchAsync(null, steps, types);
        await using WorkflowEngineDbContext hold = seeded.Db;

        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        plan.Steps.Should().Contain(s => s.StepType == media);
        plan.Steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public async Task A_keyless_snapshot_with_no_unique_edition_converts_through_its_own_compiles()
    {
        (ExecutionRunPlan plan, ConversionSeeds.Seeded seeded) = await DispatchTemplateAsync("video-derush-edit-music", null);
        await using WorkflowEngineDbContext hold = seeded.Db;

        NewEngine.IsConverted(plan.Steps).Should().BeTrue();
        plan.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
    }

    [Fact]
    public async Task A_composition_replay_definition_built_from_converted_steps_starts_with_no_refusal_and_no_compile()
    {
        Dictionary<Guid, AgentType> types = [];
        WorkflowStep plan = ConversionSeeds.Step(1, StepType.ResolveRunTimeline, AgentType.VideoTransform, types, """{"version":1,"shadowOnly":true}""");
        WorkflowStep render = ConversionSeeds.Step(2, StepType.TimelineRender, AgentType.VideoTransform, types);
        render.TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true,"outputFileName":"film.mp4"}""";

        (ExecutionRunPlan result, ConversionSeeds.Seeded seeded) = await DispatchAsync(null, [plan, render], types, WorkflowDefinitionKind.CompositionReplay, snapshot: false);
        await using WorkflowEngineDbContext hold = seeded.Db;

        result.Steps.Select(s => (s.StepOrder, s.StepType)).Should().Equal(seeded.Stored.Select(s => (s.StepOrder, s.StepType)));
        result.Steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
    }
}
