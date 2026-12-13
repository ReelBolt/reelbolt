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
using ReelBolt.Shared.Workflows.RunTimeline;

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
        PlanConfigJson = config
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

        NewEngine.CheckStart(false, CustomKey, steps).Should().BeNull("a custom film step no longer needs an edition key");

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);
        assessment.UnreadableConfig.Should().BeFalse();
        assessment.Custom.Should().BeTrue();
        assessment.EditionKey.Should().Be(NewEngine.CustomFilmKey);

        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();

        steps.Select(s => s.StepType).Should().Equal(
            StepType.Voiceover, StepType.VideoAnalyze, StepType.ResolveRunTimeline, StepType.ResolveRunTimeline, StepType.TimelineRender);
        WorkflowStep compile = steps.Single(RenderPlanStep.Is);
        JsonNode.Parse(compile.PlanConfigJson!)?["shadowOnly"]?.GetValue<bool>().Should().BeTrue();
        JsonNode.Parse(compile.PlanConfigJson!)?["shadowTimeline"]?.GetValue<bool>().Should().BeTrue();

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
        assessment.UnreadableConfig.Should().BeFalse();
        assessment.Custom.Should().BeTrue();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();

        steps.Should().ContainSingle(s => s.StepType == StepType.EditRoom, "a room stays a decision source");
        steps.Select(s => s.StepType).Should().Equal(
            StepType.EditRoom, StepType.ResolveRunTimeline, StepType.ResolveRunTimeline, StepType.TimelineRender);
    }

    [Fact]
    public void Two_compiles_on_one_path_convert_and_each_films_through_its_own_scoped_render()
    {
        Guid definition = Guid.NewGuid();
        List<WorkflowStep> steps =
        [
            Step(definition, 1, StepType.VideoCompile),
            Step(definition, 2, StepType.VideoCompile)
        ];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.UnreadableConfig.Should().BeFalse();
        assessment.Custom.Should().BeTrue();
        NewEngine.CheckStart(false, CustomKey, steps).Should().BeNull();
    }

    [Fact]
    public void A_room_with_no_compile_has_no_film_to_convert_and_starts_as_stored()
    {
        List<WorkflowStep> steps = [Step(Guid.NewGuid(), 1, StepType.ColorGradeRoom)];
        List<WorkflowStep> before = [.. steps.Select(s => ReelBolt.Shared.Workflows.Replay.WorkflowStepCloner.Clone(s, s.WorkflowDefinitionId))];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.EditionKey.Should().BeNull();
        assessment.UnreadableConfig.Should().BeFalse();
        NewEngine.CheckStart(false, CustomKey, steps).Should().BeNull();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeFalse();
        steps.Select(s => (s.StepOrder, s.StepType)).Should().Equal(before.Select(s => (s.StepOrder, s.StepType)));
    }

    [Fact]
    public void A_media_step_beside_a_compile_converts_as_a_custom_film()
    {
        Guid definition = Guid.NewGuid();
        List<WorkflowStep> steps =
        [
            Step(definition, 1, StepType.VideoCompile),
            Step(definition, 2, StepType.VideoEnhance)
        ];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);

        assessment.Custom.Should().BeTrue();
        assessment.EditionKey.Should().Be(NewEngine.CustomFilmKey);
        NewEngine.CheckStart(false, CustomKey, steps).Should().BeNull();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeTrue();
        steps.Should().Contain(s => s.StepType == StepType.VideoEnhance);
        steps.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public void A_covered_promo_with_a_media_step_and_no_film_step_runs_as_today()
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey("lean-context-promo")!;
        List<WorkflowStep> steps = RecipeSteps.Of(template);
        steps.Add(new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = steps[0].WorkflowDefinitionId, StepOrder = 99, StepType = StepType.VideoEnhance });
        int before = steps.Count;

        NewEngine.Assessment assessment = NewEngine.Assess("lean-context-promo", steps);

        assessment.UnreadableConfig.Should().BeFalse();
        assessment.EditionKey.Should().BeNull("nothing is rewritten, so the media step keeps its output on the previous renderer");
        NewEngine.CheckStart(false, "lean-context-promo", steps).Should().BeNull();
        NewEngine.Apply(assessment, steps, Guid.NewGuid()).Should().BeFalse();
        steps.Should().HaveCount(before);
        steps.Should().NotContain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public void An_unreadable_compile_config_is_refused_at_start_by_its_own_code()
    {
        List<WorkflowStep> steps = [Step(Guid.NewGuid(), 1, StepType.VideoCompile, "not json")];

        NewEngine.Assessment assessment = NewEngine.Assess(CustomKey, steps);
        assessment.UnreadableConfig.Should().BeTrue();
        assessment.EditionKey.Should().BeNull();

        NewEngine.StartRefusal refusal = NewEngine.CheckStart(false, CustomKey, steps)!;
        refusal.Code.Should().Be(NewEngine.UnreadableCode);
        refusal.Message.Should().Be(NewEngine.UnreadableMessage("the settings as a whole"));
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
        conversion.EditionKey.Should().Be(NewEngine.CustomFilmKey);
        steps.Should().ContainSingle(s => RenderPlanStep.IsCutOnly(s));
        steps.Should().ContainSingle(s => RenderPlanStep.Is(s));
        steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        steps.Should().ContainSingle(s => s.StepType == StepType.TimelineRender);
        conversion.FilmRenderStepOrder.Should().Be(steps.Single(s => s.StepType == StepType.TimelineRender).StepOrder);
    }
}
