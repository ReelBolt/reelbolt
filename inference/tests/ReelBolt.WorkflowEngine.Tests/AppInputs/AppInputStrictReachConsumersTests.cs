using System;
using System.Collections.Generic;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.AppInputs.AppInputsTestKit;

namespace ReelBolt.WorkflowEngine.Tests.AppInputs;

/// <summary>
/// The media-egress requirement and the plan check judge the strict reach: past a step with output the engine can take the
/// branch the input-only reach rules out, so a step there still needs its permission and its plan.
/// </summary>
public class AppInputStrictReachConsumersTests
{
    private static readonly MediaEgressGate FromApp = new(false, MediaEgressPermission.ByApp);

    private const string SegmentOff =
        """{"version":1,"source":{"kind":"ProjectFile"},"transcription":"Off","trackObjects":[{"label":"the plate","method":"Segmentation"}],"allowSourceMediaEgress":false}""";

    private const string Audio =
        """{"kind":"Music","prompt":"fine","durationSec":30,"takes":1,"maxSpendCredits":1500,"registerProjectFile":true}""";

    private static WorkflowStep Row(int order, StepType type, string? config = null, string? expression = null, string? whenTrue = null, string? whenFalse = null)
    {
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = order,
            StepType = type,
            AgentDefinitionId = Guid.NewGuid(),
            ConditionExpression = expression,
            TrueBranchStepOrder = whenTrue,
            FalseBranchStepOrder = whenFalse
        };
        if (config is not null)
            AppBindingStep.SetConfigJson(step, config);
        return step;
    }

    private static readonly AppManifest Page = Manifest(Input("track", "toggle", "Track the plate"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Egress_is_required_for_a_step_on_the_branch_a_conditional_after_output_seems_to_rule_out(bool afterOutput)
    {
        // track=true: the input-only reach skips step 3 (the tracking step); after a step with output the engine may still take it.
        WorkflowStep[] steps = afterOutput
            ? [Row(1, StepType.AudioGenerate, Audio), Row(2, StepType.Conditional, null, "input.track", "4", "3"), Row(3, StepType.VideoAnalyze, SegmentOff), Row(4, StepType.VideoCompile, """{"mode":"Reencode"}""")]
            : [Row(1, StepType.Conditional, null, "input.track", "3", "2"), Row(2, StepType.VideoAnalyze, SegmentOff), Row(3, StepType.VideoCompile, """{"mode":"Reencode"}""")];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(Page, steps, Values(("track", "true")), null, mediaEgress: FromApp);

        if (afterOutput)
            gate.Code.Should().Be(AppInputValueProblem.Missing, "the engine may still reach the tracking step");
        else
            gate.Refused.Should().BeFalse("a Conditional that reads no output decides the branch exactly");
    }

    private static readonly Guid Video = Guid.Parse("11111111-0000-0000-0000-0000000000f3");
    private const string Generate =
        """{"planSource":"Inline","inlinePrompt":"A barista","resolution":"768P","durationSeconds":6,"takes":1,"maxClips":1,"maxSpendCredits":5,"appInputs":{"@model":"videoModel"}}""";

    private static readonly OrganizationEntitlementSet NoVideo = OrganizationEntitlementSet.Unlimited with { VideoGenAllowed = false };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_model_outside_the_plan_is_refused_on_a_branch_a_conditional_after_output_seems_to_rule_out(bool afterOutput)
    {
        AppManifest app = Manifest(Input("go", "toggle", "Go", def: "true"), Input("videoModel", "model", "Video model", capability: "VideoGeneration"));
        WorkflowStep[] steps = afterOutput
            ? [Row(1, StepType.AudioGenerate, Audio), Row(2, StepType.Conditional, null, "input.go == true", "4", "3"), Row(3, StepType.VideoGenerate, Generate), Row(4, StepType.AudioGenerate, Audio)]
            : [Row(1, StepType.Conditional, null, "input.go == true", "3", "2"), Row(2, StepType.VideoGenerate, Generate), Row(3, StepType.AudioGenerate, Audio)];
        IReadOnlyList<AppModelCandidate> candidates = [new(Video, "VideoGeneration", "MiniMax", "MiniMax-H3", "Hailuo", IsPlatform: true, IsDefault: true)];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(
            app, steps, Values(("go", "true"), ("videoModel", $"\"{Video}\"")), null, candidates: candidates, plan: NoVideo);

        if (afterOutput)
            gate.Code.Should().Be(AppInputValueValidator.ModelNotInPlanCode);
        else
            gate.Refused.Should().BeFalse("the video step is ruled out exactly");
    }

    [Fact]
    public void The_receipt_lists_a_needing_step_outside_the_reach_because_the_binder_grants_every_step()
    {
        WorkflowStep[] steps = [Row(1, StepType.Conditional, null, "input.track", "3", "2"), Row(2, StepType.VideoAnalyze, SegmentOff), Row(3, StepType.VideoCompile, """{"mode":"Reencode"}""")];

        AppInputGateResult gate = AppInputValueValidator.Evaluate(Page, steps, Values(("track", "true"), (MediaEgressPermission.InputId, "true")), null, mediaEgress: FromApp);

        gate.Refused.Should().BeFalse(gate.Message);
        gate.MediaEgress!.Steps.Should().ContainSingle(n => n.StepOrder == 2);
    }
}
