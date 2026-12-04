#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Any recipe with a film step converts on the new engine, whatever its template key, unless its branch shape cannot host a per-compile render or a promo lost its scriptwriter or author.</summary>
public class CustomFilmWorkflowConversionTests
{
    private const string CustomKey = "custom-voiceover-analyze-compile";

    private static WorkflowStep Step(Guid definition, int order, StepType type, string? config = null) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowDefinitionId = definition,
        AgentDefinitionId = Guid.NewGuid(),
        StepOrder = order,
        StepType = type,
        VideoCompileConfigJson = config
    };

    private static List<WorkflowStep> CustomThreeStep()
    {
        Guid definition = Guid.NewGuid();
        return
        [
            Step(definition, 1, StepType.Voiceover),
            Step(definition, 2, StepType.VideoAnalyze),
            Step(definition, 3, StepType.VideoCompile, """{"version":1,"crf":20,"videoBitrateKbps":4000,"encodeStage":"Plan","outputFileName":"voiceover-cut.mp4"}""")
        ];
    }

    [Fact]
    public void A_custom_voiceover_analyze_compile_workflow_converts_and_never_refuses_at_start()
    {
        List<WorkflowStep> steps = CustomThreeStep();

        NewEngine.CheckStart(true, false, CustomKey, steps).Should().BeNull("a custom film step no longer needs an edition key");

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);
        assessment.Supported.Should().BeTrue();
        assessment.Custom.Should().BeTrue();
        assessment.EditionKey.Should().Be(TimelineRenderEditions.CustomFilmKey);

        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();

        steps.Select(s => s.StepType).Should().Equal(
            StepType.Voiceover, StepType.VideoAnalyze, StepType.ResolveRunTimeline, StepType.VideoCompile, StepType.TimelineRender);
        WorkflowStep compile = steps.Single(s => s.StepType == StepType.VideoCompile);
        JsonNode.Parse(compile.VideoCompileConfigJson!)?["shadowOnly"]?.GetValue<bool>().Should().BeTrue();
        JsonNode.Parse(compile.VideoCompileConfigJson!)?["shadowTimeline"]?.GetValue<bool>().Should().BeTrue();

        JsonNode render = JsonNode.Parse(steps.Single(s => s.StepType == StepType.TimelineRender).TimelineRenderConfigJson!)!;
        render["useRunTimeline"]!.GetValue<bool>().Should().BeTrue();
        render["outputFileName"]!.GetValue<string>().Should().Be("voiceover-cut.mp4", "the render carries the compile's own name");
        render["encode"]!["crf"]!.GetValue<int>().Should().Be(20);
        render["encode"]!["videoBitrateKbps"]!.GetValue<int>().Should().Be(4000);
        render["encode"]!["stage"]!.GetValue<string>().Should().Be("Plan");

        NewEngine.IsConverted(steps).Should().BeTrue();
        int count = steps.Count;
        NewEngine.Apply(NewEngine.Assess(CustomKey, steps), steps, Guid.NewGuid()).Should().BeFalse("never a second render");
        steps.Should().HaveCount(count);
    }

    [Fact]
    public void A_room_beside_a_compile_converts_and_stays_a_decision_source()
    {
        Guid definition = Guid.NewGuid();
        List<WorkflowStep> steps =
        [
            Step(definition, 1, StepType.EditRoom),
            Step(definition, 2, StepType.VideoCompile)
        ];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);
        assessment.Supported.Should().BeTrue();
        assessment.Custom.Should().BeTrue();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();

        steps.Should().ContainSingle(s => s.StepType == StepType.EditRoom, "a room stays a decision source");
        steps.Select(s => s.StepType).Should().Equal(
            StepType.EditRoom, StepType.ResolveRunTimeline, StepType.VideoCompile, StepType.TimelineRender);
    }

    [Fact]
    public void Two_compiles_on_one_path_decline_by_name_and_fall_back_to_the_previous_renderer()
    {
        Guid definition = Guid.NewGuid();
        List<WorkflowStep> steps =
        [
            Step(definition, 1, StepType.VideoCompile),
            Step(definition, 2, StepType.VideoCompile)
        ];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.Supported.Should().BeFalse();
        assessment.UncoveredStep.Should().Be(StepType.VideoCompile);
        NewEngine.FallsBackToPreviousRenderer(assessment).Should().BeTrue();
        NewEngine.CheckStart(true, false, CustomKey, steps)!.Code.Should().Be(NewEngine.RefusalCode);
    }

    [Fact]
    public void A_room_with_no_compile_declines_by_name_and_falls_back()
    {
        List<WorkflowStep> steps = [Step(Guid.NewGuid(), 1, StepType.ColorGradeRoom)];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.Supported.Should().BeFalse();
        assessment.UncoveredStep.Should().Be(StepType.ColorGradeRoom);
        NewEngine.FallsBackToPreviousRenderer(assessment).Should().BeTrue();
    }

    [Fact]
    public void A_media_step_beside_a_compile_is_still_a_correctness_refusal_not_a_fallback()
    {
        Guid definition = Guid.NewGuid();
        List<WorkflowStep> steps =
        [
            Step(definition, 1, StepType.VideoCompile),
            Step(definition, 2, StepType.VideoEnhance)
        ];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.Supported.Should().BeFalse();
        assessment.UncoveredStep.Should().Be(StepType.VideoEnhance);
        NewEngine.FallsBackToPreviousRenderer(assessment).Should().BeFalse("the new engine would drop the enhance step's output");
        NewEngine.CheckStart(true, false, CustomKey, steps)!.Code.Should().Be(NewEngine.RefusalCode);
    }

    [Fact]
    public void A_covered_promo_with_a_media_step_and_no_film_step_runs_as_today()
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey("lean-context-promo")!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        steps.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = steps[0].WorkflowDefinitionId, StepOrder = 99, StepType = StepType.VideoEnhance });
        int before = steps.Count;

        NewEngine.Assessment assessment = NewEngine.Assess("lean-context-promo", steps);

        assessment.Supported.Should().BeTrue();
        assessment.EditionKey.Should().BeNull("nothing is rewritten, so the media step keeps its output on the previous renderer");
        NewEngine.CheckStart(true, false, "lean-context-promo", steps).Should().BeNull();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeFalse();
        steps.Should().HaveCount(before);
        steps.Should().NotContain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public void An_unreadable_compile_config_is_refused_at_start_and_does_not_fall_back()
    {
        List<WorkflowStep> steps = [Step(Guid.NewGuid(), 1, StepType.VideoCompile, "not json")];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);
        assessment.Supported.Should().BeFalse();
        assessment.UnreadableConfig.Should().BeTrue();
        NewEngine.FallsBackToPreviousRenderer(assessment).Should().BeFalse();

        NewEngine.StartRefusal refusal = NewEngine.CheckStart(true, false, CustomKey, steps)!;
        refusal.Code.Should().Be(NewEngine.OffCode);
        refusal.Message.Should().Be(NewEngine.UnreadableMessage);
    }

    [Fact]
    public void A_stored_custom_run_converts_on_dispatch_with_one_render_per_compile()
    {
        List<WorkflowStep> steps = CustomThreeStep();
        Guid agent = Guid.NewGuid();

        Dictionary<Guid, AgentType> agentTypes = steps.ToDictionary(s => s.AgentDefinitionId, _ => AgentType.VideoTransform);
        NewEngine.StoredRunConversion conversion = NewEngine.ConvertStoredRun(
            CustomKey, steps, agentTypes, context: null, agent, runFileName: null, filmStepOrder: 3);

        conversion.Converted.Should().BeTrue();
        conversion.EditionKey.Should().Be(TimelineRenderEditions.CustomFilmKey);
        steps.Should().ContainSingle(s => s.StepType == StepType.ResolveRunTimeline);
        steps.Should().ContainSingle(s => s.StepType == StepType.TimelineRender);
        conversion.FilmRenderStepOrder.Should().Be(steps.Single(s => s.StepType == StepType.TimelineRender).StepOrder);
    }
}
