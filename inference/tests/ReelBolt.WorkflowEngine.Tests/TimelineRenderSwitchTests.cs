using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Workflows.ChangeRequests;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The one switch that moves every recipe to the new engine, and the recipes it refuses.</summary>
public class TimelineRenderSwitchTests
{
    /// <summary>A run's own copy of a recipe's steps, as the snapshot clones them.</summary>
    private static List<WorkflowStep> StepsOf(WorkflowTemplateDefinition template)
    {
        Guid workflowId = Guid.NewGuid();
        return [.. RecipeSteps.Legacy(template).Steps.Select((s, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            StepOrder = i + 1,
            StepType = s.StepType,
            Label = s.Label,
            PlanConfigJson = s.PlanConfigJson,
            TimelineRenderConfigJson = s.TimelineRenderConfigJson,
        })];
    }

    [Fact]
    public void The_templates_and_their_steps_are_the_catalogs_own_and_applying_never_edits_the_catalog()
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        string before = string.Join("|", sfx.Steps.Select(s => $"{s.StepType}:{s.PlanConfigJson}"));

        List<WorkflowStep> run = StepsOf(sfx);
        NewEngine.Apply(NewEngine.Assess(sfx.Key, run), run, Guid.NewGuid());

        string.Join("|", sfx.Steps.Select(s => $"{s.StepType}:{s.PlanConfigJson}")).Should().Be(before);
        sfx.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(StepsOf(sfx)).Should().BeFalse("the catalog's own steps hold no render of the run timeline");
    }

    [Fact]
    public void The_covered_recipes_are_exactly_these_ten() =>
        NewEngine.CoveredKeys.Should().BeEquivalentTo(
            [WorkflowTemplateCatalog.SoundEffectsTemplateKey, WorkflowTemplateCatalog.SubtitlesTemplateKey, "lean-context-promo", "quick-win-promo", "quick-win-promo-ds", "quick-win-promo-plates", "quick-win-promo-plates-ds", VideoAppTemplates.LanguagesKey, VideoAppTemplates.EditMyVideoKey, VideoAppTemplates.EffectsOnAClipKey]);

    [Theory]
    [InlineData("quick-win-promo-plates")]
    [InlineData("quick-win-promo-plates-ds")]
    public void Applying_a_plates_promo_leaves_every_step_but_the_added_render_byte_identical_including_the_generation_settings(string key)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        List<WorkflowStep> run = StepsOf(template);
        for (int i = 0; i < run.Count; i++)
        {
            run[i].VideoGenerateConfigJson = template.Steps[i].VideoGenerateConfigJson;
            run[i].LoopTargetStepOrder = template.Steps[i].LoopTargetStepOrder;
        }

        static string Fingerprint(WorkflowStep s) =>
            string.Join("|", s.StepOrder, s.StepType, s.Label, s.LoopTargetStepOrder, s.VideoGenerateConfigJson, s.PlanConfigJson, s.TimelineRenderConfigJson);
        List<string> before = [.. run.Select(Fingerprint)];
        run.Should().Contain(s => s.StepType == StepType.VideoGenerate && s.VideoGenerateConfigJson != null);

        NewEngine.Apply(NewEngine.Assess(key, run), run, Guid.NewGuid()).Should().BeTrue();

        run.Should().HaveCount(before.Count + 1);
        run.Take(before.Count).Select(Fingerprint).Should().Equal(before);
        run[^1].StepType.Should().Be(StepType.TimelineRender);
    }

    [Theory]
    [InlineData("quick-win-promo", WorkflowTemplateCatalog.StarterTemplateKey)]
    [InlineData("quick-win-promo-ds", WorkflowTemplateCatalog.QuickWinPromoDsTemplateKey)]
    [InlineData("quick-win-promo-plates", "quick-win-promo-plates")]
    [InlineData("quick-win-promo-plates-ds", WorkflowTemplateCatalog.QuickWinPromoPlatesDsTemplateKey)]
    public void A_promo_recipe_is_assessed_for_its_edition_and_applying_it_adds_one_run_timeline_render(string key, string edition)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        List<WorkflowStep> run = StepsOf(template);
        int before = run.Count;

        NewEngine.Assessment assessment = NewEngine.Assess(key, run);

        assessment.UnreadableConfig.Should().BeFalse();
        assessment.EditionKey.Should().Be(edition);
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();
        run.Should().HaveCount(before + 1);
        run[^1].StepType.Should().Be(StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(run).Should().BeTrue();
        run.Select(s => s.StepOrder).Should().OnlyHaveUniqueItems();
        RecipeSteps.LegacyByKey(key)!.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender, "the catalogue recipe is never edited");
    }

    [Theory]
    [InlineData("quick-win-promo")]
    [InlineData("quick-win-promo-ds")]
    [InlineData("quick-win-promo-plates")]
    [InlineData("quick-win-promo-plates-ds")]
    public void An_edited_promo_recipe_with_a_room_and_no_compile_starts_as_stored_with_nothing_rewritten(string key)
    {
        List<WorkflowStep> edited = StepsOf(WorkflowTemplateCatalog.GetByKey(key)!);
        edited.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.EditRoom, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment assessment = NewEngine.Assess(key, edited);
        assessment.EditionKey.Should().BeNull();
        assessment.UnreadableConfig.Should().BeFalse();
        NewEngine.CheckStart(false, key, edited).Should().BeNull();
        NewEngine.Apply(assessment, edited, Guid.NewGuid()).Should().BeFalse();
    }

    [Fact]
    public void No_shape_declines_the_new_engine()
    {
        List<WorkflowStep> compilesInSequence =
        [
            new WorkflowStep { StepOrder = 1, StepType = StepType.VideoCompile, WorkflowDefinitionId = Guid.NewGuid() },
            new WorkflowStep { StepOrder = 2, StepType = StepType.VideoCompile, WorkflowDefinitionId = Guid.NewGuid() },
        ];
        NewEngine.Assess(null, compilesInSequence).Custom.Should().BeTrue();

        List<WorkflowStep> rooms = [new WorkflowStep { StepOrder = 1, StepType = StepType.EditRoom, WorkflowDefinitionId = Guid.NewGuid() }];
        NewEngine.Assess(null, rooms).EditionKey.Should().BeNull();
        NewEngine.CheckStart(false, null, rooms).Should().BeNull();

        WorkflowTemplateDefinition promo = RecipeSteps.LegacyByKey("lean-context-promo")!;
        Dictionary<Guid, AgentType> noPromoAgents = new() { [Guid.Empty] = AgentType.VideoTransform };
        NewEngine.Assess(promo.Key, StepsOf(promo), noPromoAgents).MissingPlanStep.Should().NotBeNull();

        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> withMedia = StepsOf(sfx);
        withMedia.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.VideoEnhance, WorkflowDefinitionId = withMedia[0].WorkflowDefinitionId });
        NewEngine.Assess(sfx.Key, withMedia).EditionKey.Should().Be(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
    }

    [Fact]
    public void On_a_covered_recipe_the_run_films_from_a_timeline_render_under_the_original_key_and_name()
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> run = StepsOf(sfx);
        NewEngine.Assessment assessment = NewEngine.Assess(sfx.Key, run);

        assessment.UnreadableConfig.Should().BeFalse();
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();

        run[^1].StepType.Should().Be(StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(run).Should().BeTrue();
        run.Where(s => s.StepType == StepType.VideoCompile)
            .Should().OnlyContain(s => JsonNode.Parse(s.PlanConfigJson!)!["shadowOnly"]!.GetValue<bool>());
        WorkflowTemplateCatalog.GetByKey(sfx.Key)!.Name.Should().Be(sfx.Name);
        run.Select(s => s.StepOrder).Should().OnlyHaveUniqueItems();
    }

    private static List<WorkflowStep> RoomsWithoutCompile() =>
        [new WorkflowStep { StepOrder = 1, StepType = StepType.EditRoom, WorkflowDefinitionId = Guid.NewGuid() }];

    [Fact]
    public void The_start_check_gives_the_same_answer_for_every_shipped_recipe_as_the_engines_snapshot_judgement()
    {
        foreach (WorkflowTemplateDefinition template in WorkflowTemplateCatalog.GetAll())
        {
            List<WorkflowStep> steps = StepsOf(template);
            NewEngine.Assessment engine = NewEngine.Assess(template.Key, steps);

            NewEngine.StartRefusal? start = NewEngine.CheckStart(false, template.Key, steps);

            (start is null).Should().Be(!engine.UnreadableConfig, template.Key);
            NewEngine.CheckStart(true, template.Key, steps).Should().BeNull("a run with its own snapshot is judged by it", template.Key);
        }
    }

    [Fact]
    public void An_edited_covered_recipe_converts_through_its_own_compiles_and_rooms()
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = StepsOf(sfx);
        edited.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.EditRoom, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment assessment = NewEngine.Assess(sfx.Key, edited);
        assessment.UnreadableConfig.Should().BeFalse();
        assessment.Custom.Should().BeTrue();
        NewEngine.CheckStart(false, sfx.Key, edited).Should().BeNull();
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public void A_recipe_of_only_a_media_step_runs_on_the_new_engine_with_nothing_rewritten(StepType kind)
    {
        List<WorkflowStep> steps = [new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = Guid.NewGuid(), StepOrder = 1, StepType = kind }];

        NewEngine.Assessment a = NewEngine.Assess(null, steps);
        a.UnreadableConfig.Should().BeFalse();
        a.EditionKey.Should().BeNull();
        NewEngine.CheckStart(false, null, steps).Should().BeNull();
        NewEngine.Apply(a, steps, Guid.NewGuid()).Should().BeFalse();
        steps.Should().ContainSingle(s => s.StepType == kind).And.OnlyContain(s => s.StepType == kind);
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public void A_media_step_beside_a_film_converts_with_the_media_step_kept(StepType kind)
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = StepsOf(sfx);
        edited.Insert(0, new WorkflowStep { StepOrder = 0, StepType = kind, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment a = NewEngine.Assess(sfx.Key, edited);
        a.EditionKey.Should().Be(WorkflowTemplateCatalog.SoundEffectsTemplateKey);
        NewEngine.CheckStart(false, sfx.Key, edited).Should().BeNull();
        NewEngine.Apply(a, edited, Guid.NewGuid()).Should().BeTrue();
        edited.Should().ContainSingle(s => s.StepType == kind);
        edited.Should().Contain(s => s.StepType == StepType.TimelineRender);
    }

    [Fact]
    public void A_covered_copy_with_its_film_removed_and_a_media_step_kept_has_nothing_to_convert()
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = [.. StepsOf(sfx).Where(s => s.StepType != StepType.VideoCompile && s.StepType != StepType.EditRoom)];
        edited.Add(new WorkflowStep { StepOrder = 50, StepType = StepType.VideoEnhance, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment a = NewEngine.Assess(sfx.Key, edited);
        a.UnreadableConfig.Should().BeFalse("a recipe with no film step runs as today and nothing is rewritten");
        a.EditionKey.Should().BeNull();
        NewEngine.CheckStart(false, sfx.Key, edited).Should().BeNull();
    }

    [Fact]
    public void A_timeline_render_step_does_not_make_a_recipe_with_a_room_and_no_compile_convertible()
    {
        List<WorkflowStep> steps = RoomsWithoutCompile();
        steps.Add(OnNewEngineStep());

        NewEngine.Assess(null, steps).EditionKey.Should().BeNull();
    }

    private static CreateWorkflowStepRequest SaveStep(string type, string? render = null, string? compile = null) =>
        new(Guid.NewGuid(), 1, null, null, StepType: type, TimelineRenderConfigJson: render, PlanConfigJson: compile);

    [Fact]
    public void A_render_of_the_run_timeline_and_a_plan_only_compile_can_be_saved()
    {
        const string render = """{"version":1,"useRunTimeline":true}""";
        const string planOnly = """{"version":1,"shadowTimeline":true,"shadowOnly":true}""";

        StepConfigSaveValidator.ValidateStep(SaveStep("TimelineRender", render: render)).Should().NotContain(e => e.Contains(NewEngine.UnreadableCode));
        StepConfigSaveValidator.ValidateStep(SaveStep(nameof(ReelBolt.Shared.Data.Models.StepType.VideoCompile), compile: planOnly)).Should().NotContain(e => e.Contains(NewEngine.UnreadableCode));
    }

    [Fact]
    public void Any_dropped_action_in_the_shadow_fails_the_compile_on_the_new_engine_only()
    {
        WorkflowStep compile = new() { StepType = StepType.VideoCompile };
        ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome partial = new(
            1, [new ReelBolt.Shared.Workflows.RunTimeline.TimelineActionDrop("x", ReelBolt.Shared.Workflows.RunTimeline.TimelineDropReason.PartMissing)], 3, []);

        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile, OnNewEngineStep()], partial).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile], partial).Should().BeFalse();
    }

    [Fact]
    public void A_censoring_compile_that_resolved_no_regions_is_still_a_censoring_compile()
    {
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepType = StepType.ResolveRunTimeline, PlanConfigJson = PlanConfig.With("""{"version":1,"censorLabels":["face"]}""") };

        CensorResolution resolution = RunTimelineCensorGuard.Resolve([compile], _ => """{"censorWindows":[],"censorRegions":0}""");

        resolution.Refused.Should().BeFalse();
        resolution.CompilesOrEmpty.Should().ContainSingle().Which.StepId.Should().Be(compile.Id);
    }

    [Fact]
    public void A_run_keeps_the_engine_its_own_steps_say()
    {
        WorkflowTemplateDefinition sfx = RecipeSteps.LegacyByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> startedOff = StepsOf(sfx);
        List<WorkflowStep> startedOn = StepsOf(sfx);
        NewEngine.Apply(NewEngine.Assess(sfx.Key, startedOn), startedOn, Guid.NewGuid());

        // The engine of a run is read from its own steps; no configuration is consulted.
        StepChangeCapabilities.RunsOnNewEngine(startedOff).Should().BeFalse();
        StepChangeCapabilities.RunsOnNewEngine(startedOn).Should().BeTrue();
    }

    private static WorkflowStep OnNewEngineStep() => new()
    {
        StepType = StepType.TimelineRender,
        TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}""",
    };

    [Fact]
    public void On_the_new_engine_a_compile_whose_shadow_was_not_written_whole_fails_and_off_it_stays_advisory()
    {
        WorkflowStep compile = new() { StepType = StepType.VideoCompile };
        ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome whole = new(1, [], 3, []);
        ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome refused = new(0, [], 3, ["StaleBase"]);

        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile, OnNewEngineStep()], null).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile, OnNewEngineStep()], refused).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile, OnNewEngineStep()], whole).Should().BeFalse();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile], null).Should().BeFalse("off, the shadow stays advisory");
        ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowMustFail([compile], refused).Should().BeFalse();
    }

    [Fact]
    public void A_deterministic_drop_says_what_the_new_rendering_cannot_hold_and_only_a_failed_write_says_try_again()
    {
        var drop = new ReelBolt.Shared.Workflows.RunTimeline.TimelineActionDrop("x", ReelBolt.Shared.Workflows.RunTimeline.TimelineDropReason.PartMissing);
        string dropped = ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowFailureMessage(
            new ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome(1, [drop], 3, []));
        string failed = ReelBolt.WorkflowEngine.Execution.StepExecutors.RunTimelinePlanner.ShadowFailureMessage(null);

        dropped.Should().Contain("cannot be placed on the film").And.Contain("Remove or change that part").And.NotContain("Try the run again").And.NotContain("rendering off");
        foreach (string text in new[] { dropped, NewEngine.UnreadableMessage("colour grade"), NewEngine.RecipeShapeMessage })
            text.Should().NotContainEquivalentOf("switch").And.NotContainEquivalentOf("new rendering").And.NotContainEquivalentOf("engine");
        failed.Should().Contain("Try the run again");
    }

    [Theory]
    [InlineData("RENDER_PART_UNPLACEABLE")]
    [InlineData("RENDER_NOT_WRITTEN")]
    public void A_gap_of_the_new_rendering_is_refunded_never_charged(string code)
    {
        FailureClass cls = ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(code);

        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(cls).Should().BeTrue(code);
    }

    [Fact]
    public void Every_input_refusal_has_its_own_class_sentence_and_no_unsupported_wording()
    {
        foreach ((string code, string sentence) in ReelBolt.Shared.Workflows.RunTimeline.RenderInputRefusals.Sentences)
        {
            ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(code).Should().NotBe(FailureClass.None, code);
            ReelBolt.WorkflowEngine.Services.Billing.FailureMessages.UserMessage(code).Should().Be(sentence);
            ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode(code).Should().BeTrue(code);
            code.Should().NotContain("UNSUPPORTED").And.NotContain("UNAVAILABLE").And.NotContain("NOT_SUPPORTED");
            sentence.ToLowerInvariant().Should().NotContain(" yet");
        }
    }

    [Fact]
    public void A_part_the_render_cannot_make_is_not_retried_and_a_failed_write_is()
    {
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode("RENDER_PART_UNPLACEABLE").Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode("RENDER_NOT_WRITTEN").Should().BeFalse();
    }

    [Fact]
    public void The_refusals_made_before_any_hold_have_neutral_codes()
    {
        NewEngine.UnreadableCode.Should().Be("RENDER_SETTING_UNREADABLE");
    }

    [Fact]
    public void The_start_refusal_is_a_platform_gap_whose_hold_is_refunded()
    {
        FailureClass cls = ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(NewEngine.UnreadableCode);

        cls.Should().Be(FailureClass.PlatformInternal);
        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(cls).Should().BeTrue();
    }
}
