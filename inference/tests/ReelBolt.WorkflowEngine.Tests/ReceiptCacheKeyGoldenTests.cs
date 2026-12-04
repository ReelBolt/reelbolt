using System;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Execution.Caching;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The step-cache keys of steps that do not opt in to the receipt view, pinned exactly: a Full VideoAnalyze config and a downstream
/// agent step. They move only with a deliberate revision bump; adding the receipt view mode must not move them.
/// </summary>
public class ReceiptCacheKeyGoldenTests
{
    private static readonly IStepCacheKeyBuilder Builder = new StepCacheKeyBuilder();

    private static StepCacheKeyInputs Inputs() => new()
    {
        ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        StepType = StepType.VideoAnalyze,
        AgentType = AgentType.VideoStoryEditor,
        AgentDefinitionId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        AgentInputContextMode = AgentInputContextMode.PreviousStepOnly,
        MaxIterations = 3,
        ProjectFileFingerprint = "abc123",
        VideoAnalyzeConfigJson = """{"version":1,"outline":true,"offerSfxClips":true}""",
        WorkflowDefinitionId = Guid.Parse("44444444-4444-4444-4444-444444444444")
    };

    [Fact]
    public void A_full_VideoAnalyze_config_keeps_its_exact_key()
    {
        // Re-pinned on purpose for the VideoAnalyze revision tag +word-timings-1 (earlier 6b390fe6...).
        Builder.Build(Inputs()).Should().Be("c25125c0777b9098a2b7da83d32be5d77d5786a34d12bf5c096aaa270ab39a81");
    }

    [Fact]
    public void A_full_config_with_the_default_view_mode_named_has_the_key_of_one_without_it_only_if_the_json_is_the_same()
    {
        // The key hashes the raw config JSON: a config that never names the member is exactly the pinned key above.
        Builder.Build(Inputs() with { VideoAnalyzeConfigJson = """{"version":1,"outline":true,"offerSfxClips":true,"viewMode":"Receipt"}""" })
            .Should().NotBe(Builder.Build(Inputs()));
    }

    [Fact]
    public void A_downstream_agent_step_keeps_its_exact_key()
    {
        StepCacheKeyInputs agent = Inputs() with
        {
            StepType = StepType.Agent,
            AgentType = AgentType.VideoStoryEditor,
            AgentSystemPrompt = "You decide which shots to keep.",
            AgentOutputSchemaName = "VideoEditDecisionOutput",
            AgentInputContextMode = AgentInputContextMode.PreviousStepOnly,
            VideoAnalyzeConfigJson = null,
            ResolvedInput = """["begin"]""",
            UserRequest = "make it punchy"
        };
        Builder.Build(agent).Should().Be("8430c436b2801d3264a67686613e834513fedbb6188300d3f9c4af588620c055");
    }
}
