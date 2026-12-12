using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The saved-workflow converter: the same verdict and rewrite a run's snapshot makes, with a code per blocked step.</summary>
public class SavedWorkflowConverterTests
{
    /// <summary>A saved workflow's steps with every column the template sets (branches, loop targets and every config), as a real saved workflow has them.</summary>
    private static List<WorkflowStep> StepsOf(string key) => RecipeSteps.Of(key);

    /// <summary>How many renders the covered recipe's edition holds: one trailing render, or one per compile (languages).</summary>
    private static int RendersOf(string key) =>
        WorkflowTemplateCatalog.GetByKey(NewEngine.Assess(key, StepsOf(key)).EditionKey!)!.Steps.Count(s => s.StepType == StepType.TimelineRender);

    public static TheoryData<string> CoveredKeys() => [.. NewEngine.CoveredKeys];

    [Theory]
    [MemberData(nameof(CoveredKeys))]
    public void A_covered_recipe_converts_exactly_as_a_snapshot_rewrites_it(string key)
    {
        List<WorkflowStep> viaConverter = StepsOf(key);
        List<WorkflowStep> viaApply = StepsOf(key);
        Guid agent = Guid.NewGuid();

        SavedWorkflowConversionReport report = SavedWorkflowConverter.Convert(key, viaConverter, agent);
        NewEngine.Apply(NewEngine.Assess(key, viaApply), viaApply, agent);

        report.Status.Should().Be(SavedWorkflowConversionStatus.Convertible);
        viaConverter.Select(s => (s.StepOrder, s.StepType, s.PlanConfigJson, s.TimelineRenderConfigJson))
            .Should().Equal(viaApply.Select(s => (s.StepOrder, s.StepType, s.PlanConfigJson, s.TimelineRenderConfigJson)));
        viaConverter.Count(s => s.StepType == StepType.TimelineRender).Should().Be(RendersOf(key));
    }

    [Fact]
    public void A_converted_workflow_is_already_converted_and_is_not_rewritten_twice()
    {
        string key = NewEngine.CoveredKeys.First();
        List<WorkflowStep> steps = StepsOf(key);
        SavedWorkflowConverter.Convert(key, steps, Guid.NewGuid());
        int count = steps.Count;

        SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.AlreadyConverted);
        SavedWorkflowConverter.Convert(key, steps, Guid.NewGuid()).Status.Should().Be(SavedWorkflowConversionStatus.AlreadyConverted);
        NewEngine.Apply(NewEngine.Assess(key, steps), steps, Guid.NewGuid()).Should().BeFalse();
        steps.Should().HaveCount(count);
    }

    [Fact]
    public void An_uncovered_recipe_with_a_film_step_converts_through_its_own_compiles()
    {
        List<WorkflowStep> steps =
        [
            new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Agent },
            new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.VideoCompile },
            new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.EditRoom },
        ];

        SavedWorkflowConversionReport report = SavedWorkflowConverter.Convert("not-covered", steps, Guid.NewGuid());

        report.Status.Should().Be(SavedWorkflowConversionStatus.Convertible);
        report.Findings.Should().BeEmpty();
        steps.Should().ContainSingle(s => RenderPlanStep.IsCutOnly(s));
        steps.Should().ContainSingle(s => RenderPlanStep.Is(s));
        steps.Should().NotContain(s => s.StepType == StepType.VideoCompile);
        steps.Should().ContainSingle(s => s.StepType == StepType.TimelineRender);
        steps.Single(s => s.StepType == StepType.EditRoom).StepType.Should().Be(StepType.EditRoom, "a room stays a decision source");
    }

    [Fact]
    public void An_edited_covered_recipe_converts_through_its_own_compiles_and_rooms()
    {
        string key = NewEngine.CoveredKeys.First();
        List<WorkflowStep> steps = StepsOf(key);
        steps.Add(new WorkflowStep { Id = Guid.NewGuid(), StepOrder = steps.Count + 1, StepType = StepType.GraphicsRoom });

        SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.Convertible);
    }

    [Fact]
    public void A_workflow_without_a_film_step_has_nothing_to_convert()
    {
        List<WorkflowStep> steps = [new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Agent }];

        SavedWorkflowConverter.Analyze(null, steps).Status.Should().Be(SavedWorkflowConversionStatus.NothingToConvert);
    }

    [Fact]
    public void A_shadow_only_compile_with_no_render_is_not_converted_and_gets_its_render()
    {
        foreach (string key in NewEngine.CoveredKeys)
        {
            List<WorkflowStep> steps = StepsOf(key);
            steps.RemoveAll(s => s.StepType == StepType.TimelineRender);
            foreach (WorkflowStep c in steps.Where(s => s.StepType == StepType.VideoCompile))
                c.PlanConfigJson = "{\"shadowTimeline\":true,\"shadowOnly\":true}";

            NewEngine.IsConverted(steps).Should().BeFalse(key);
            SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.Convertible, key);
            NewEngine.Apply(NewEngine.Assess(key, steps), steps, Guid.NewGuid()).Should().BeTrue(key);
            steps.Count(s => s.StepType == StepType.TimelineRender).Should().Be(RendersOf(key), key);
            NewEngine.IsConverted(steps).Should().BeTrue(key);
        }
    }

    [Fact]
    public void A_custom_recipe_with_an_unreadable_compile_config_is_blocked_not_thrown()
    {
        List<WorkflowStep> steps =
        [
            new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Agent },
            new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.VideoCompile, PlanConfigJson = "not json" }
        ];

        SavedWorkflowConversionReport report = SavedWorkflowConverter.Convert("custom-unreadable", steps, Guid.NewGuid());

        report.Status.Should().Be(SavedWorkflowConversionStatus.Blocked);
        report.Findings.Should().ContainSingle().Which.StepType.Should().Be(StepType.VideoCompile);
        steps.Should().HaveCount(2, "a blocked recipe is never rewritten");
    }

    [Fact]
    public void A_covered_recipe_with_every_film_step_removed_has_nothing_to_convert()
    {
        string key = NewEngine.CoveredKeys.First();
        List<WorkflowStep> steps = StepsOf(key);
        steps.RemoveAll(s => s.StepType != StepType.Agent && s.StepType != StepType.TimelineRender);
        steps.RemoveAll(s => s.StepType == StepType.TimelineRender);

        SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.NothingToConvert);
    }

    [Fact]
    public void A_render_reordered_above_a_film_step_is_still_converted_and_gets_no_second_render()
    {
        string key = WorkflowTemplateCatalog.SoundEffectsTemplateKey;
        List<WorkflowStep> steps = StepsOf(key);
        SavedWorkflowConverter.Convert(key, steps, Guid.NewGuid());
        WorkflowStep render = steps.Single(s => s.StepType == StepType.TimelineRender);
        render.StepOrder = 0;
        int count = steps.Count;

        NewEngine.IsConverted(steps).Should().BeTrue();
        SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.AlreadyConverted);
        SavedWorkflowConverter.Convert(key, steps, Guid.NewGuid()).Status.Should().Be(SavedWorkflowConversionStatus.AlreadyConverted);
        steps.Should().HaveCount(count);
    }

    [Theory]
    [InlineData("lean-context-promo", AgentType.ScriptwriterAgent)]
    [InlineData(WorkflowTemplateCatalog.StarterTemplateKey, AgentType.AuthorAgent)]
    public void A_promo_missing_its_scriptwriter_or_author_is_blocked_once_the_agent_types_are_known(string key, AgentType lost)
    {
        WorkflowTemplateDefinition template = RecipeSteps.Legacy(WorkflowTemplateCatalog.GetByKey(key)!);
        List<WorkflowStep> steps = StepsOf(key);
        Dictionary<Guid, AgentType> agentTypes = [];
        for (int i = 0; i < steps.Count; i++)
            agentTypes[steps[i].AgentDefinitionId] = template.Steps[i].AgentType == lost ? AgentType.VideoTransform : template.Steps[i].AgentType;

        SavedWorkflowConverter.Analyze(key, steps).Status.Should().Be(SavedWorkflowConversionStatus.Convertible);

        SavedWorkflowConversionReport report = SavedWorkflowConverter.Analyze(key, steps, agentTypes);

        report.Status.Should().Be(SavedWorkflowConversionStatus.Blocked);
        report.Findings.Should().ContainSingle().Which.StepType.Should().Be(StepType.Agent);
    }
}
