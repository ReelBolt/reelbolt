using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Styles;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Styles;

/// <summary>
/// Golden step-cache keys: a run without a resolution must keep exactly these keys (no cache invalidation for existing runs).
/// They are re-recorded whenever StepCacheKeyInputs.SchemaVersion or the step's algorithm revision moves.
/// </summary>
public class RunStyleCacheKeyGoldenTests
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static List<WorkflowStep> Steps() =>
    [
        new WorkflowStep { StepOrder = 1, StepType = StepType.VideoAnalyze },
        new WorkflowStep
        {
            StepOrder = 2,
            StepType = StepType.VideoCompile,
            PlanConfigJson = JsonSerializer.Serialize(
                new RunTimelineStepConfig(Version: 1, Decision: new ExtractInputRef(ExtractInputSource.Previous), AnalysisStepOrder: 1),
                ConfigJson)
        }
    ];

    private static string Key(WorkflowExecution execution) =>
        new StepCacheKeyBuilder().Build(new StepCacheKeyInputs
        {
            ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            StepType = StepType.VideoCompile,
            AgentType = AgentType.VideoStoryEditor,
            AgentDefinitionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AgentInputContextMode = AgentInputContextMode.PreviousStepOnly,
            PlanConfigJson = "{\"version\":1}",
            MaxIterations = 0,
            ResolvedInput = "in",
            ProjectFileFingerprint = "fp",
            ResolvedProviderFingerprint = "prov",
            UpstreamDigest = "up",
            RunStyle = RunStyleOverrides.CacheKeyComponent(execution, Steps())
        });

    private static WorkflowExecution Styled() => new()
    {
        StyleConfigJson = StyleJson.Serialize(new RunStyleSnapshot("s", null, null, new StyleConfig(Pacing: StylePacing.Fast)))
    };

    [Fact]
    public void A_run_with_no_style_format_or_resolution_keeps_its_recorded_key()
    {
        Key(new WorkflowExecution()).Should().StartWith("8e31fc17b86aa125bfd93d9380cbf2add765574fe93c6bb4").And.HaveLength(64);
    }

    [Fact]
    public void A_styled_run_without_a_resolution_keeps_its_recorded_component_and_key()
    {
        RunStyleOverrides.CacheKeyComponent(Styled(), Steps()).Should().Be("style=17:{\"pacing\":\"Fast\"}|format=-|target=-");
        Key(Styled()).Should().StartWith("5eaffca2e222e84ae0fb3a17f149e48edaf9e80dca9f5aca").And.HaveLength(64);
    }
}
