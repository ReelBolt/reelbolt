using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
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
    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [NewEngine.EnabledKey] = value }).Build();

    /// <summary>A run's own copy of a recipe's steps, as the snapshot clones them.</summary>
    private static List<WorkflowStep> StepsOf(WorkflowTemplateDefinition template)
    {
        Guid workflowId = Guid.NewGuid();
        return [.. template.Steps.Select((s, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflowId,
            StepOrder = i + 1,
            StepType = s.StepType,
            Label = s.Label,
            VideoCompileConfigJson = s.VideoCompileConfigJson,
            TimelineRenderConfigJson = s.TimelineRenderConfigJson,
        })];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("yes")]
    public void The_switch_is_off_by_default_and_for_unreadable_values(string? value) =>
        NewEngine.IsEnabled(Config(value)).Should().BeFalse();

    [Fact]
    public void The_switch_is_on_for_true() => NewEngine.IsEnabled(Config("true")).Should().BeTrue();

    [Fact]
    public void Off_the_templates_and_their_steps_are_the_catalogs_own_and_applying_never_edits_the_catalog()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        string before = string.Join("|", sfx.Steps.Select(s => $"{s.StepType}:{s.VideoCompileConfigJson}"));

        List<WorkflowStep> run = StepsOf(sfx);
        NewEngine.Apply(NewEngine.Assess(sfx.Key, run), run, Guid.NewGuid());

        string.Join("|", sfx.Steps.Select(s => $"{s.StepType}:{s.VideoCompileConfigJson}")).Should().Be(before);
        sfx.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(StepsOf(sfx)).Should().BeFalse("a run copied with the switch off stays on today's engine");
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
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> run = StepsOf(template);
        for (int i = 0; i < run.Count; i++)
        {
            run[i].VideoGenerateConfigJson = template.Steps[i].VideoGenerateConfigJson;
            run[i].LoopTargetStepOrder = template.Steps[i].LoopTargetStepOrder;
        }

        static string Fingerprint(WorkflowStep s) =>
            string.Join("|", s.StepOrder, s.StepType, s.Label, s.LoopTargetStepOrder, s.VideoGenerateConfigJson, s.VideoCompileConfigJson, s.TimelineRenderConfigJson);
        List<string> before = [.. run.Select(Fingerprint)];
        run.Should().Contain(s => s.StepType == StepType.VideoGenerate && s.VideoGenerateConfigJson != null);

        NewEngine.Apply(NewEngine.Assess(key, run), run, Guid.NewGuid()).Should().BeTrue();

        run.Should().HaveCount(before.Count + 1);
        run.Take(before.Count).Select(Fingerprint).Should().Equal(before);
        run[^1].StepType.Should().Be(StepType.TimelineRender);
    }

    [Theory]
    [InlineData("quick-win-promo", TimelineRenderEditions.QuickWinPromoKey)]
    [InlineData("quick-win-promo-ds", TimelineRenderEditions.QuickWinPromoDsKey)]
    [InlineData("quick-win-promo-plates", TimelineRenderEditions.QuickWinPromoPlatesKey)]
    [InlineData("quick-win-promo-plates-ds", TimelineRenderEditions.QuickWinPromoPlatesDsKey)]
    public void A_promo_recipe_is_assessed_for_its_edition_and_applying_it_adds_one_run_timeline_render(string key, string edition)
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        List<WorkflowStep> run = StepsOf(template);
        int before = run.Count;

        NewEngine.Assessment assessment = NewEngine.Assess(key, run);

        assessment.Supported.Should().BeTrue();
        assessment.EditionKey.Should().Be(edition);
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();
        run.Should().HaveCount(before + 1);
        run[^1].StepType.Should().Be(StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(run).Should().BeTrue();
        run.Select(s => s.StepOrder).Should().OnlyHaveUniqueItems();
        WorkflowTemplateCatalog.GetByKey(key)!.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender, "the catalogue recipe is never edited");
    }

    [Theory]
    [InlineData("quick-win-promo")]
    [InlineData("quick-win-promo-ds")]
    [InlineData("quick-win-promo-plates")]
    [InlineData("quick-win-promo-plates-ds")]
    public void An_edited_promo_recipe_declines_by_name_and_falls_back_to_the_previous_renderer(string key)
    {
        List<WorkflowStep> edited = StepsOf(WorkflowTemplateCatalog.GetByKey(key)!);
        edited.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.EditRoom, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment assessment = NewEngine.Assess(key, edited);
        assessment.Supported.Should().BeFalse();
        NewEngine.FallsBackToPreviousRenderer(assessment).Should().BeTrue();
        NewEngine.PreviousRendererReason(assessment).Should().Be("room_without_compile");
        NewEngine.CheckStart(true, false, key, edited)!.Code.Should().Be(NewEngine.RefusalCode);
    }

    [Fact]
    public void Each_decline_path_names_its_stable_reason_code()
    {
        List<WorkflowStep> compilesInSequence =
        [
            new WorkflowStep { StepOrder = 1, StepType = StepType.VideoCompile, WorkflowDefinitionId = Guid.NewGuid() },
            new WorkflowStep { StepOrder = 2, StepType = StepType.VideoCompile, WorkflowDefinitionId = Guid.NewGuid() },
        ];
        NewEngine.Assess(null, compilesInSequence).Reason.Should().Be("branch_shape");
        NewEngine.PreviousRendererReason(NewEngine.Assess(null, compilesInSequence)).Should().Be("branch_shape");

        List<WorkflowStep> rooms = [new WorkflowStep { StepOrder = 1, StepType = StepType.EditRoom, WorkflowDefinitionId = Guid.NewGuid() }];
        NewEngine.Assess(null, rooms).Reason.Should().Be("room_without_compile");
        NewEngine.PreviousRendererReason(NewEngine.Assess(null, rooms)).Should().Be("room_without_compile");

        WorkflowTemplateDefinition promo = WorkflowTemplateCatalog.GetByKey("lean-context-promo")!;
        Dictionary<Guid, AgentType> noPromoAgents = new() { [Guid.Empty] = AgentType.VideoTransform };
        NewEngine.Assess(promo.Key, StepsOf(promo), noPromoAgents).Reason.Should().Be("promo_missing_agents");

        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> withMedia = StepsOf(sfx);
        withMedia.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.VideoEnhance, WorkflowDefinitionId = withMedia[0].WorkflowDefinitionId });
        NewEngine.Assessment media = NewEngine.Assess(sfx.Key, withMedia);
        media.Reason.Should().Be("media_beside_film");
        NewEngine.PreviousRendererReason(media).Should().BeNull("a media step beside a film is refused, never fallen back from");
    }

    [Fact]
    public void On_a_covered_recipe_the_run_films_from_a_timeline_render_under_the_original_key_and_name()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> run = StepsOf(sfx);
        NewEngine.Assessment assessment = NewEngine.Assess(sfx.Key, run);

        assessment.Supported.Should().BeTrue();
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();

        run[^1].StepType.Should().Be(StepType.TimelineRender);
        NewEngine.RunsOnNewEngine(run).Should().BeTrue();
        run.Where(s => s.StepType == StepType.VideoCompile)
            .Should().OnlyContain(s => JsonNode.Parse(s.VideoCompileConfigJson!)!["shadowOnly"]!.GetValue<bool>());
        WorkflowTemplateCatalog.GetByKey(sfx.Key)!.Name.Should().Be(sfx.Name);
        run.Select(s => s.StepOrder).Should().OnlyHaveUniqueItems();
    }

    private static WorkflowTemplateDefinition UncoveredWithFilm() =>
        WorkflowTemplateCatalog.GetAll().First(t => !NewEngine.CoveredKeys.Contains(t.Key, StringComparer.OrdinalIgnoreCase) && t.Steps.Any(x => x.StepType == StepType.VideoCompile));

    [Fact]
    public void On_an_uncovered_recipe_with_a_film_step_it_is_refused_naming_the_step_in_plain_words()
    {
        WorkflowTemplateDefinition edit = UncoveredWithFilm();

        NewEngine.Assessment assessment = NewEngine.Assess(edit.Key, StepsOf(edit));

        assessment.Supported.Should().BeFalse();
        assessment.UncoveredStep.Should().Be(StepType.VideoCompile);
        NewEngine.RefusalCode.Should().Be("RENDER_NOT_SUPPORTED_YET");
        NewEngine.RefusalMessage(StepType.VideoCompile).Should().Contain("video edit step").And.NotContain("VideoCompile");
    }

    [Fact]
    public void The_start_check_gives_the_same_answer_for_every_shipped_recipe_as_the_engines_snapshot_judgement()
    {
        foreach (WorkflowTemplateDefinition template in WorkflowTemplateCatalog.GetAll())
        {
            List<WorkflowStep> steps = StepsOf(template);
            NewEngine.Assessment engine = NewEngine.Assess(template.Key, steps);

            NewEngine.StartRefusal? start = NewEngine.CheckStart(true, false, template.Key, steps);

            (start is null).Should().Be(engine.Supported, template.Key);
            if (start is not null)
                start.Message.Should().Be(NewEngine.RefusalMessage(engine.UncoveredStep!.Value), template.Key);
            NewEngine.CheckStart(true, true, template.Key, steps).Should().BeNull("a run with its own snapshot is judged by it", template.Key);
            NewEngine.CheckStart(false, false, template.Key, steps).Should().BeNull("a shipped recipe holds none of the new engine's own steps", template.Key);
        }
    }

    [Fact]
    public void An_edited_covered_recipe_converts_through_its_own_compiles_and_rooms()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = StepsOf(sfx);
        edited.Add(new WorkflowStep { StepOrder = 99, StepType = StepType.EditRoom, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment assessment = NewEngine.Assess(sfx.Key, edited);
        assessment.Supported.Should().BeTrue();
        assessment.Custom.Should().BeTrue();
        NewEngine.CheckStart(true, false, sfx.Key, edited).Should().BeNull();
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public void A_recipe_of_only_a_media_step_runs_on_the_new_engine_with_nothing_rewritten(StepType kind)
    {
        List<WorkflowStep> steps = [new WorkflowStep { Id = Guid.NewGuid(), WorkflowDefinitionId = Guid.NewGuid(), StepOrder = 1, StepType = kind }];

        NewEngine.Assessment a = NewEngine.Assess(null, steps);
        a.Supported.Should().BeTrue();
        a.EditionKey.Should().BeNull();
        NewEngine.CheckStart(true, false, null, steps).Should().BeNull();
        NewEngine.Apply(a, steps, Guid.NewGuid()).Should().BeFalse();
        steps.Should().ContainSingle(s => s.StepType == kind).And.OnlyContain(s => s.StepType == kind);
        NewEngine.CheckStart(false, false, null, steps).Should().BeNull();
    }

    [Theory]
    [InlineData(StepType.VideoEnhance)]
    [InlineData(StepType.AudioCleanup)]
    public void A_media_step_beside_a_film_is_refused_by_name_rather_than_rendering_the_unprocessed_source(StepType kind)
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = StepsOf(sfx);
        edited.Insert(0, new WorkflowStep { StepOrder = 0, StepType = kind, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment a = NewEngine.Assess(sfx.Key, edited);
        a.Supported.Should().BeFalse();
        a.UncoveredStep.Should().Be(kind);
        NewEngine.CheckStart(true, false, sfx.Key, edited)!.Code.Should().Be(NewEngine.RefusalCode);
        NewEngine.CheckStart(false, false, sfx.Key, edited).Should().BeNull();
    }

    [Fact]
    public void A_covered_copy_with_its_film_removed_and_a_media_step_kept_has_nothing_to_convert()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> edited = [.. StepsOf(sfx).Where(s => s.StepType != StepType.VideoCompile && s.StepType != StepType.EditRoom)];
        edited.Add(new WorkflowStep { StepOrder = 50, StepType = StepType.VideoEnhance, WorkflowDefinitionId = edited[0].WorkflowDefinitionId });

        NewEngine.Assessment a = NewEngine.Assess(sfx.Key, edited);
        a.Supported.Should().BeTrue("a recipe with no film step runs as today and nothing is rewritten");
        a.EditionKey.Should().BeNull();
        NewEngine.CheckStart(true, false, sfx.Key, edited).Should().BeNull();
    }

    [Fact]
    public void A_timeline_render_step_does_not_make_an_uncovered_recipe_supported()
    {
        WorkflowTemplateDefinition edit = UncoveredWithFilm();
        List<WorkflowStep> steps = StepsOf(edit);
        steps.Add(OnNewEngineStep());

        NewEngine.Assess(edit.Key, steps).Supported.Should().BeFalse();
    }

    [Fact]
    public void Off_a_stored_recipe_holding_the_new_engines_own_steps_is_refused_at_start_unless_the_run_has_its_own_snapshot()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> bypass = StepsOf(sfx);
        bypass.Add(OnNewEngineStep());
        List<WorkflowStep> planOnly = StepsOf(sfx);
        planOnly.First(s => s.StepType == StepType.VideoCompile).VideoCompileConfigJson = """{"shadowTimeline":true,"shadowOnly":true}""";

        NewEngine.CheckStart(false, false, sfx.Key, bypass)!.Code.Should().Be(NewEngine.OffCode);
        NewEngine.CheckStart(false, false, sfx.Key, planOnly)!.Code.Should().Be(NewEngine.OffCode);
        NewEngine.CheckStart(false, true, sfx.Key, bypass).Should().BeNull();
    }

    private static CreateWorkflowStepRequest SaveStep(string type, string? render = null, string? compile = null) =>
        new(Guid.NewGuid(), 1, null, null, StepType: type, TimelineRenderConfigJson: render, VideoCompileConfigJson: compile);

    [Fact]
    public void Off_a_render_of_the_run_timeline_and_a_plan_only_compile_cannot_be_saved_and_on_they_can()
    {
        const string render = """{"version":1,"useRunTimeline":true}""";
        const string planOnly = """{"version":1,"shadowTimeline":true,"shadowOnly":true}""";

        StepConfigSaveValidator.ValidateStep(SaveStep("TimelineRender", render: render), false, newEngineEnabled: false).Should().Contain(e => e.Contains(NewEngine.OffCode));
        StepConfigSaveValidator.ValidateStep(SaveStep("VideoCompile", compile: planOnly), false, newEngineEnabled: false).Should().Contain(e => e.Contains(NewEngine.OffCode));
        StepConfigSaveValidator.ValidateStep(SaveStep("TimelineRender", render: render), false, newEngineEnabled: true).Should().NotContain(e => e.Contains(NewEngine.OffCode));
        StepConfigSaveValidator.ValidateStep(SaveStep("VideoCompile", compile: planOnly), false, newEngineEnabled: true).Should().NotContain(e => e.Contains(NewEngine.OffCode));
    }

    [Fact]
    public void Any_dropped_action_in_the_shadow_fails_the_compile_on_the_new_engine_only()
    {
        WorkflowStep compile = new() { StepType = StepType.VideoCompile };
        ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome partial = new(
            1, [new ReelBolt.Shared.Workflows.RunTimeline.TimelineActionDrop("x", ReelBolt.Shared.Workflows.RunTimeline.TimelineDropReason.NoParity)], 3, []);

        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, OnNewEngineStep()], partial).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile], partial).Should().BeFalse();
    }

    [Fact]
    public void A_censoring_compile_that_resolved_no_regions_is_still_a_censoring_compile()
    {
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepType = StepType.VideoCompile, VideoCompileConfigJson = """{"version":1,"censorLabels":["face"]}""" };

        CensorResolution resolution = RunTimelineCensorGuard.Resolve([compile], _ => """{"censorWindows":[],"censorRegions":0}""");

        resolution.Refused.Should().BeFalse();
        resolution.CompilesOrEmpty.Should().ContainSingle().Which.StepId.Should().Be(compile.Id);
    }

    [Fact]
    public void A_run_keeps_its_engine_whatever_the_switch_says_later()
    {
        WorkflowTemplateDefinition sfx = WorkflowTemplateCatalog.GetByKey(WorkflowTemplateCatalog.SoundEffectsTemplateKey)!;
        List<WorkflowStep> startedOff = StepsOf(sfx);
        List<WorkflowStep> startedOn = StepsOf(sfx);
        NewEngine.Apply(NewEngine.Assess(sfx.Key, startedOn), startedOn, Guid.NewGuid());

        // The engine of a run is read from its own steps; no configuration is consulted.
        StepChangeCapabilities.RunsOnNewEngine(startedOff).Should().BeFalse();
        StepChangeCapabilities.RunsOnNewEngine(startedOn).Should().BeTrue();
    }

    [Fact]
    public void No_timeline_edition_key_is_in_any_template_listing_or_creatable_by_key()
    {
        foreach (string key in TimelineRenderEditions.Keys)
        {
            WorkflowTemplateCatalog.GetAll().Select(t => t.Key).Should().NotContain(key);
            WorkflowTemplateCatalog.GetListed().Select(t => t.Key).Should().NotContain(key);
            WorkflowTemplateCatalog.GetByKey(key).Should().BeNull(key);
        }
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

        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, OnNewEngineStep()], null).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, OnNewEngineStep()], refused).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile, OnNewEngineStep()], whole).Should().BeFalse();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile], null).Should().BeFalse("off, the shadow stays advisory");
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowMustFail([compile], refused).Should().BeFalse();
    }

    [Fact]
    public void A_deterministic_drop_says_what_the_new_rendering_cannot_hold_and_only_a_failed_write_says_try_again()
    {
        var drop = new ReelBolt.Shared.Workflows.RunTimeline.TimelineActionDrop("x", ReelBolt.Shared.Workflows.RunTimeline.TimelineDropReason.NoParity);
        string dropped = ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowFailureMessage(
            new ReelBolt.WorkflowEngine.Services.Video.Timeline.ShadowTimelineOutcome(1, [drop], 3, []));
        string failed = ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.ShadowFailureMessage(null);

        dropped.Should().Contain("cannot be rendered yet").And.Contain("Remove or change that part").And.NotContain("Try the run again").And.NotContain("rendering off");
        foreach (string text in new[] { dropped, NewEngine.RefusalMessage(StepType.VideoCompile), NewEngine.OffMessage.Replace(NewEngine.OffCode, string.Empty) })
            text.Should().NotContainEquivalentOf("switch").And.NotContainEquivalentOf("new rendering").And.NotContainEquivalentOf("engine");
        failed.Should().Contain("Try the run again");
    }

    [Theory]
    [InlineData("RENDER_PART_UNSUPPORTED")]
    [InlineData("RENDER_NOT_WRITTEN")]
    public void A_gap_of_the_new_rendering_is_refunded_never_charged(string code)
    {
        FailureClass cls = ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(code);

        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(cls).Should().BeTrue(code);
    }

    [Fact]
    public void A_part_the_render_cannot_make_is_not_retried_and_a_failed_write_is()
    {
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode("RENDER_PART_UNSUPPORTED").Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode("RENDER_NOT_WRITTEN").Should().BeFalse();
    }

    [Fact]
    public void The_refusals_made_before_any_hold_have_neutral_codes()
    {
        NewEngine.RefusalCode.Should().Be("RENDER_NOT_SUPPORTED_YET");
        NewEngine.OffCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
    }

    [Fact]
    public void The_start_refusal_is_a_platform_gap_whose_hold_is_refunded()
    {
        FailureClass cls = ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(NewEngine.RefusalCode);

        cls.Should().Be(FailureClass.PlatformInternal);
        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(cls).Should().BeTrue();
    }

    [Fact]
    public void The_render_time_setting_refusal_is_a_platform_gap_refunded_and_not_retried()
    {
        ReelBolt.WorkflowEngine.Services.Billing.FailureClassifier.ForCode(NewEngine.OffCode).Should().Be(FailureClass.PlatformInternal);
        ReelBolt.WorkflowEngine.Services.Billing.CreditGate.IsRefundable(FailureClass.PlatformInternal).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.TimelineRenderStepExecutor.IsDeterministicUserCode(NewEngine.OffCode).Should().BeTrue();
    }
}
