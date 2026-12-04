#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.WorkflowEngine.Tests.AppInputs;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The two recipes that mix branches the new engine can make with branches it cannot yet: each compile branch gets its own render, and a
/// run is judged on the branches its own inputs reach, so what the engine cannot make is refused by name before any credit is held.
/// </summary>
public class NewEngineRecipeEditionsTests
{
    private static (List<WorkflowStep> Steps, AppManifest Manifest) Recipe(string key)
    {
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetByKey(key)!;
        return (RecipeSteps.Of(template), template.AppManifest!);
    }

    private static StoredRunBrief Brief(params (string Id, string Raw)[] inputs) => new() { Inputs = AppInputsTestKit.Values(inputs) };

    private static NewEngine.StartRefusal? Start(string key, bool enabled, params (string Id, string Raw)[] inputs) =>
        Start(Recipe(key).Steps, key, enabled, inputs);

    private static NewEngine.StartRefusal? Start(List<WorkflowStep> steps, string key, bool enabled, params (string Id, string Raw)[] inputs)
    {
        AppManifest manifest = Recipe(key).Manifest;
        StoredRunBrief brief = Brief(inputs);
        IReadOnlyList<WorkflowStep> bound = NewEngine.BoundCopy(steps, manifest, brief);
        RunSettingContext context = new(null, brief) { ReachableStepOrders = NewEngine.ReachableStepOrders(manifest, bound, brief) };
        return NewEngine.CheckStart(enabled, false, key, bound, context);
    }

    private static List<WorkflowStep> Walk(List<WorkflowStep> steps, AppManifest manifest, params (string Id, string Raw)[] inputs)
    {
        IReadOnlyDictionary<string, JsonElement> values = AppInputValueChecker.Check(
            manifest, [.. steps.OrderBy(s => s.StepOrder).Select(AppBindingStep.From)], Brief(inputs).Inputs).Values;
        List<WorkflowStep> ordered = [.. steps.OrderBy(s => s.StepOrder)];
        List<WorkflowStep> visited = [];
        int i = 0;
        while (i < ordered.Count)
        {
            WorkflowStep s = ordered[i];
            visited.Add(s);
            if (visited.Count > 200)
                throw new InvalidOperationException("a run that never ends");
            if (s.StepType == StepType.Conditional)
            {
                bool value = StaticBranchResolver.Decide(s.ConditionExpression, values) ?? throw new InvalidOperationException(s.Label);
                string? branch = value ? s.TrueBranchStepOrder : s.FalseBranchStepOrder;
                if (string.Equals(branch, "end", StringComparison.OrdinalIgnoreCase))
                    break;
                i = int.TryParse(branch, out int order) && ordered.FindIndex(x => x.StepOrder == order) is var at and >= 0 ? at : i + 1;
            }
            else
            {
                i++;
            }
        }

        return visited;
    }

    [Theory]
    [InlineData(VideoAppTemplates.EditMyVideoKey, VideoAppTemplates.EditMyVideoTimelineKey, 2)]
    [InlineData(VideoAppTemplates.EffectsOnAClipKey, VideoAppTemplates.EffectsOnAClipTimelineKey, 3)]
    public void The_recipe_is_covered_and_applying_it_puts_one_render_directly_after_each_compile(string key, string editionKey, int renders)
    {
        NewEngine.CoveredKeys.Should().Contain(key);
        List<WorkflowStep> run = RecipeSteps.Of(key);
        int before = run.Count;

        NewEngine.Assessment assessment = NewEngine.Assess(key, run);

        assessment.Supported.Should().BeTrue("the real step list has a shape one render per compile can serve");
        assessment.EditionKey.Should().Be(editionKey);
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();
        int compiles = run.Count(s => s.StepType == StepType.VideoCompile);
        run.Should().HaveCount(before + renders + compiles, "one render after each compile and one resolve step before it");
        run.Count(s => s.StepType == StepType.TimelineRender).Should().Be(renders);
        run.Count(s => s.StepType == StepType.ResolveRunTimeline).Should().Be(compiles);
        for (int i = 0; i < run.Count; i++)
        {
            if (run[i].StepType == StepType.VideoCompile)
            {
                run[i + 1].StepType.Should().Be(StepType.TimelineRender);
                run[i - 1].StepType.Should().Be(StepType.ResolveRunTimeline, "the cut is resolved before the compile it stands in for");
                JsonNode.Parse(run[i].VideoCompileConfigJson!)!["shadowOnly"]!.GetValue<bool>().Should().BeTrue();
            }
        }

        WorkflowTemplateCatalog.GetByKey(key)!.Steps.Should().OnlyContain(s => s.StepType != StepType.TimelineRender, "the catalogue recipe is never edited");
    }

    [Fact]
    public void A_lite_run_that_could_fall_through_into_the_full_compile_is_not_a_shape_one_render_per_compile_can_serve()
    {
        List<WorkflowStep> steps = RecipeSteps.Of(VideoAppTemplates.EditMyVideoKey);
        steps.First(s => s.StepType == StepType.Conditional && s.TrueBranchStepOrder == "end").TrueBranchStepOrder = null;

        NewEngine.Assessment assessment = NewEngine.Assess(VideoAppTemplates.EditMyVideoKey, steps);

        assessment.Supported.Should().BeFalse();
        assessment.UncoveredStep.Should().Be(StepType.VideoCompile);
    }

    [Theory]
    [InlineData(VideoAppTemplates.EditMyVideoKey, "quickMode", "true", "Compile the edited video", 1)]
    [InlineData(VideoAppTemplates.EditMyVideoKey, "quickMode", "false", "Compile the edited video", 1)]
    public void Each_edit_my_video_branch_reaches_exactly_one_compile_and_the_render_directly_after_it(string key, string input, string raw, string label, int compiles)
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(key);
        NewEngine.Apply(NewEngine.Assess(key, steps), steps, Guid.NewGuid());

        List<WorkflowStep> path = Walk(steps, manifest, (input, raw));

        List<WorkflowStep> compile = [.. path.Where(s => s.StepType == StepType.VideoCompile)];
        compile.Should().HaveCount(compiles);
        compile[0].Label.Should().Be(label);
        path.Where(s => s.StepType == StepType.TimelineRender).Should().ContainSingle()
            .Which.StepOrder.Should().Be(compile[0].StepOrder + 1);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void The_lite_and_the_full_branch_into_their_compile_enter_its_resolve_step_first(string quickMode)
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(VideoAppTemplates.EditMyVideoKey);
        NewEngine.Apply(NewEngine.Assess(VideoAppTemplates.EditMyVideoKey, steps), steps, Guid.NewGuid());

        List<WorkflowStep> path = Walk(steps, manifest, ("quickMode", quickMode));

        int compile = path.FindIndex(s => s.StepType == StepType.VideoCompile);
        compile.Should().BeGreaterThan(0, "the branch reaches the compile");
        path[compile - 1].StepType.Should().Be(StepType.ResolveRunTimeline,
            "a branch that names a compile lands on the resolve inserted before it, so the cut runs first");
    }

    [Fact]
    public void Resolve_insertion_keeps_a_branch_on_the_compile_entry_and_moves_only_the_other_references()
    {
        WorkflowStep conditional = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Conditional, TrueBranchStepOrder = "4", FalseBranchStepOrder = "3" };
        WorkflowStep loop = new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.ReviewLoop, LoopTargetStepOrder = 3 };
        WorkflowStep compile = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile };
        WorkflowStep after = new() { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.Agent, InputMappingJson = """{"sourceStepOrder":3}""" };
        List<WorkflowStep> steps = [conditional, loop, compile, after];

        NewEngine.AddResolveSteps(steps);

        WorkflowStep resolve = steps.Single(s => s.StepType == StepType.ResolveRunTimeline);
        resolve.StepOrder.Should().Be(3);
        compile.StepOrder.Should().Be(4);
        conditional.FalseBranchStepOrder.Should().Be("3", "a branch that named the compile now enters the resolve");
        conditional.TrueBranchStepOrder.Should().Be("5", "a branch that named a later step moves with that step");
        loop.LoopTargetStepOrder.Should().Be(3, "a loop that named the compile restarts at its resolve");
        after.StepOrder.Should().Be(5);
        JsonNode.Parse(after.InputMappingJson!)!["sourceStepOrder"]!.GetValue<int>().Should().Be(4,
            "a source reference that read the compile's own output moves with the compile");
    }

    [Theory]
    [InlineData("blur", "Hide it through the whole clip", "hideTarget", "\"the plate\"")]
    [InlineData("follow", "Follow it with the camera", "followTarget", "\"the dancer\"")]
    [InlineData("screen", "Put the content on the screen", "", "")]
    public void Each_effects_branch_reaches_exactly_one_compile_and_the_render_directly_after_it(string effect, string label, string extraId, string extraRaw)
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(VideoAppTemplates.EffectsOnAClipKey);
        NewEngine.Apply(NewEngine.Assess(VideoAppTemplates.EffectsOnAClipKey, steps), steps, Guid.NewGuid());

        List<WorkflowStep> path = Walk(steps, manifest, extraId.Length == 0 ? [("effect", $"\"{effect}\"")] : [("effect", $"\"{effect}\""), (extraId, extraRaw)]);

        List<WorkflowStep> compile = [.. path.Where(s => s.StepType == StepType.VideoCompile)];
        compile.Select(s => s.Label).Should().Equal([label]);
        path.Where(s => s.StepType == StepType.TimelineRender).Should().ContainSingle()
            .Which.StepOrder.Should().Be(compile[0].StepOrder + 1);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Edit_my_video_starts_in_both_modes_now_that_its_room_is_a_decision_source(string quickMode)
    {
        Start(VideoAppTemplates.EditMyVideoKey, true, ("quickMode", quickMode)).Should().BeNull();
        Start(VideoAppTemplates.EditMyVideoKey, false, ("quickMode", quickMode)).Should().BeNull("with the switch off nothing is judged");
    }

    [Fact]
    public void A_review_rerun_reaching_a_branch_the_inputs_ruled_out_is_judged_too()
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(VideoAppTemplates.EffectsOnAClipKey);
        steps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = steps[0].WorkflowDefinitionId,
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = steps.Count + 1,
            StepType = StepType.ReviewLoop,
            LoopTargetStepOrder = 1,
            MaxIterations = 2
        });
        StoredRunBrief brief = Brief(("effect", "\"blur\""), ("hideTarget", "\"the plate\""));

        IReadOnlySet<int> reach = NewEngine.ReachableStepOrders(manifest, steps, brief)!;

        reach.Should().Contain(steps.Single(s => s.Label == "Follow it with the camera").StepOrder);
        reach.Should().Contain(steps.Single(s => s.Label == "Put the content on the screen").StepOrder);
    }

    [Fact]
    public void A_brief_with_no_inputs_judges_every_branch_and_an_unknown_reach_still_starts_a_room()
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(VideoAppTemplates.EffectsOnAClipKey);
        IReadOnlySet<int> reach = NewEngine.ReachableStepOrders(manifest, steps, Brief())!;

        reach.Should().Contain(steps.Where(s => s.StepType == StepType.VideoCompile).Select(s => s.StepOrder));

        List<WorkflowStep> room = RecipeSteps.Of(VideoAppTemplates.EditMyVideoKey);
        foreach (WorkflowStep compile in room.Where(s => s.StepType == StepType.VideoCompile))
            compile.VideoCompileConfigJson = room.First(s => s.StepType == StepType.VideoCompile).VideoCompileConfigJson;
        NewEngine.CheckStart(true, false, VideoAppTemplates.EditMyVideoKey, room, new RunSettingContext(null, null)).Should().BeNull();
    }

    [Fact]
    public void Region_effects_no_longer_refuse_at_render_time()
    {
        List<WorkflowStep> steps = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);
        List<WorkflowStep> compiles = [.. steps.Where(s => s.StepType == StepType.VideoCompile)];
        compiles[1].VideoCompileConfigJson = """{"version":1,"regionEffects":[{"target":"x","effect":"Blur"}]}""";

        NewEngine.RenderTimeRefusal(steps, new HashSet<Guid> { compiles[0].Id }).Should().BeNull();
        NewEngine.RenderTimeRefusal(steps, new HashSet<Guid> { compiles[1].Id }).Should().BeNull();
        NewEngine.RenderTimeRefusal(steps, null).Should().BeNull();
    }

    [Fact]
    public void The_follow_and_blur_branches_are_not_refused_because_they_are_on_the_run_timeline()
    {
        NewEngine.StartRefusal? follow = Start(VideoAppTemplates.EffectsOnAClipKey, true, ("effect", "\"follow\""), ("followTarget", "\"the dancer\""));
        follow.Should().BeNull();
        NewEngine.StartRefusal? blur = Start(VideoAppTemplates.EffectsOnAClipKey, true, ("effect", "\"blur\""), ("hideTarget", "\"the plate\""));
        blur.Should().BeNull();
    }

    [Fact]
    public void The_screen_branch_of_effects_on_a_clip_starts_on_the_new_engine()
    {
        Start(VideoAppTemplates.EffectsOnAClipKey, true, ("effect", "\"screen\"")).Should().BeNull();
    }

    [Fact]
    public void A_screen_insert_whose_content_is_an_earlier_steps_output_starts_on_the_new_engine()
    {
        List<WorkflowStep> steps = Recipe(VideoAppTemplates.EffectsOnAClipKey).Steps;
        WorkflowStep compile = steps.Single(s => s.StepType == StepType.VideoCompile && s.VideoCompileConfigJson.Contains("\"enableInserts\":true", StringComparison.Ordinal));
        compile.VideoCompileConfigJson =
            """{"version":1,"decision":{"from":"Step","stepOrder":2},"analysisStepOrder":2,"keepWholeSources":true,"mode":"Reencode","enableInserts":true,"insertContentRef":{"from":"Step","stepOrder":2}}""";

        Start(steps, VideoAppTemplates.EffectsOnAClipKey, true, ("effect", "\"screen\"")).Should().BeNull();
    }

    [Fact]
    public void A_full_run_whose_compile_is_clean_starts_even_though_it_reaches_a_room()
    {
        (List<WorkflowStep> steps, AppManifest manifest) = Recipe(VideoAppTemplates.EditMyVideoKey);
        WorkflowStep lite = steps.Single(s => s.StepType == StepType.VideoCompile && s.StepOrder < 8);
        WorkflowStep full = steps.Last(s => s.StepType == StepType.VideoCompile);
        full.VideoCompileConfigJson = lite.VideoCompileConfigJson;

        Start(steps, VideoAppTemplates.EditMyVideoKey, true, ("quickMode", "false"), ("colourLook", "\"natural\"")).Should().BeNull();
        Start(steps, VideoAppTemplates.EditMyVideoKey, false, ("quickMode", "false"), ("colourLook", "\"natural\"")).Should().BeNull();
    }

    [Theory]
    [InlineData(VideoAppTemplates.LanguagesKey)]
    [InlineData("video-sound-effects")]
    public void A_covered_recipe_with_region_effects_set_starts_when_the_switch_is_on(string key)
    {
        List<WorkflowStep> steps = RecipeSteps.Of(key);
        foreach (WorkflowStep compile in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            JsonObject config = JsonNode.Parse(compile.VideoCompileConfigJson ?? "{}")!.AsObject();
            config["regionEffects"] = JsonNode.Parse("""[{"target":"the plate","effect":"Blur"}]""");
            compile.VideoCompileConfigJson = config.ToJsonString();
        }

        if (!steps.Any(s => s.StepType == StepType.VideoCompile))
            return;
        NewEngine.CheckStart(true, false, key, steps, new RunSettingContext(null, null)).Should().BeNull();
        NewEngine.CheckStart(false, false, key, steps, new RunSettingContext(null, null)).Should().BeNull();
    }

    [Fact]
    public void Region_effects_became_a_parity_member_of_the_inventory()
    {
        VideoCompileParityInventory.Entries["RegionEffects"].Status.Should().Be(ParityStatus.Parity);
    }

    [Fact]
    public void A_model_decided_conditional_takes_both_branches_whatever_its_expression_says()
    {
        List<WorkflowStep> steps = RecipeSteps.Of(VideoAppTemplates.EditMyVideoKey);
        NewEngine.Assess(VideoAppTemplates.EditMyVideoKey, steps).Supported.Should().BeTrue();
        steps.Single(s => s.Label == "Lite mode?").ConditionalConfigJson = """{"mode":"Decision"}""";

        NewEngine.Assess(VideoAppTemplates.EditMyVideoKey, steps).Supported.Should().BeFalse("the model may send a rerun into either compile");
    }
}
