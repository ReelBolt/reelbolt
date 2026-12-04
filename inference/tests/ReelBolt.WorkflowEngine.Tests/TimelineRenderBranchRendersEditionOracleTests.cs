#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// An oracle that shares nothing with StepRenumbering: the languages-timeline edition is built by the catalogue from named steps
/// (@@name@@ resolved after the renders are placed). Applying the new engine to the plain languages recipe must give exactly that
/// shape: the same step types in the same order, and every order-holding field and config equal to the edition's.
/// </summary>
public class TimelineRenderBranchRendersEditionOracleTests
{
    private static readonly string[] OrderFields =
        [nameof(WorkflowStep.LoopTargetStepOrder), nameof(WorkflowStep.TrueBranchStepOrder), nameof(WorkflowStep.FalseBranchStepOrder), nameof(WorkflowStep.SelectedPriorStepOrdersJson)];

    private static bool IsJson(string text) => text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');

    [Theory]
    [InlineData(VideoAppTemplates.LanguagesKey, VideoAppTemplates.LanguagesTimelineKey)]
    [InlineData(VideoAppTemplates.EditMyVideoKey, VideoAppTemplates.EditMyVideoTimelineKey)]
    [InlineData(VideoAppTemplates.EffectsOnAClipKey, VideoAppTemplates.EffectsOnAClipTimelineKey)]
    public void Applying_a_covered_app_gives_the_catalogues_own_timeline_edition_field_for_field(string key, string editionKey)
    {
        List<WorkflowStep> run = RecipeSteps.Of(key);
        NewEngine.Assessment assessment = NewEngine.Assess(key, run);
        assessment.Supported.Should().BeTrue();
        NewEngine.Apply(assessment, run, Guid.NewGuid()).Should().BeTrue();

        List<WorkflowStep> edition = RecipeSteps.Of(WorkflowTemplateCatalog.GetEditionByKey(editionKey)!);
        NewEngine.AddResolveSteps(edition);

        run.Select(s => s.StepType).Should().Equal(edition.Select(s => s.StepType));
        run.Select(s => s.StepOrder).Should().Equal(edition.Select(s => s.StepOrder));
        PropertyInfo[] texts = [.. typeof(WorkflowStep).GetProperties().Where(p => p.CanWrite
            && (OrderFields.Contains(p.Name) || (p.PropertyType == typeof(string) && p.Name.EndsWith("Json", StringComparison.Ordinal)))
            && p.Name != nameof(WorkflowStep.ParallelAgentIdsJson))];
        List<string> diffs = [];
        for (int i = 0; i < run.Count; i++)
        {
            foreach (PropertyInfo p in texts)
            {
                object? mine = p.GetValue(run[i]), theirs = p.GetValue(edition[i]);
                bool same = mine is string a && theirs is string b && IsJson(a) && IsJson(b)
                    ? JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b))
                    : Equals(mine, theirs);
                if (!same)
                    diffs.Add($"step {i + 1} ({run[i].Label}) {p.Name}: applied={mine} edition={theirs}");
            }
        }

        diffs.Should().BeEmpty("the applied run and the catalogue's edition are the same recipe");
    }
}
