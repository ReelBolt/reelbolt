#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The saved-workflow converter (master) meets the per-branch renders (N4b): a saved languages workflow with its real branches converts to one
/// render after each compile, is then already converted, starts with the switch on, and a run's snapshot never adds a second set of renders.
/// </summary>
public class SavedWorkflowConverterLanguagesTests
{
    [Fact]
    public void A_saved_languages_workflow_converts_to_a_render_after_each_compile_and_a_run_of_it_adds_nothing()
    {
        List<WorkflowStep> saved = RecipeSteps.Of(VideoAppTemplates.LanguagesKey);

        SavedWorkflowConverter.Convert(VideoAppTemplates.LanguagesKey, saved, Guid.NewGuid()).Status.Should().Be(SavedWorkflowConversionStatus.Convertible);

        saved.Count(s => s.StepType == StepType.TimelineRender).Should().Be(3);
        for (int i = 0; i < saved.Count; i++)
        {
            if (saved[i].StepType == StepType.VideoCompile)
                saved[i + 1].StepType.Should().Be(StepType.TimelineRender, "each compile's own render follows it");
        }

        NewEngine.IsConverted(saved).Should().BeTrue();
        SavedWorkflowConverter.Analyze(VideoAppTemplates.LanguagesKey, saved).Status.Should().Be(SavedWorkflowConversionStatus.AlreadyConverted);

        List<int> orders = [.. saved.Select(s => s.StepOrder)];
        NewEngine.CheckStart(false, VideoAppTemplates.LanguagesKey, saved).Should().BeNull("a converted languages workflow starts on the new engine");
        NewEngine.Assessment atRun = NewEngine.Assess(VideoAppTemplates.LanguagesKey, saved);
        atRun.UnreadableConfig.Should().BeFalse();
        NewEngine.Apply(atRun, saved, Guid.NewGuid()).Should().BeFalse("the snapshot of a converted workflow is not rewritten again");
        saved.Select(s => s.StepOrder).Should().Equal(orders);
        saved.Count(s => s.StepType == StepType.TimelineRender).Should().Be(3);
    }
}
