#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// A VideoGenerate step is fixed-price ("up to") and used to leave the shown usual range at 0-0. An inline step orders exactly
/// takes x seconds, so its priced cost is what the run usually costs: the usual range carries it, "up to" stays the cap, and the
/// hold (RequiredMillis) is untouched.
/// </summary>
public sealed class VideoGenerateUsualRangeTests
{
    private const long H3PerSecond = 16_000; // MiniMax H3: 96 credits for 6 s
    private const long LitePerSecond = 8_000; // H3 Lite: 48 credits for 6 s

    private static WorkflowStep Video(int order, string json) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.VideoGenerate,
        AgentDefinitionId = Guid.NewGuid(),
        VideoGenerateConfigJson = json
    };

    private static string Inline(string model, int seconds, int takes) =>
        $$"""{"planSource":"Inline","inlinePrompt":"x","model":"{{model}}","resolution":"768P","durationSeconds":{{seconds}},"takes":{{takes}},"maxClips":2}""";

    private static WorkflowCostEstimate Estimate(WorkflowStep step, long hold) => WorkflowCostEstimator.EstimateFrom(
        [], [step], new Dictionary<int, long> { [step.StepOrder] = hold }, DisplayCreditInputs.Empty, SeedProfilePricer.Instance);

    [Fact]
    public void One_six_second_H3_clip_is_usually_96_credits_and_up_to_96()
    {
        long hold = 6 * H3PerSecond;
        WorkflowCostEstimate estimate = Estimate(Video(1, Inline("MiniMax-H3", 6, 1)), hold);

        estimate.LowMillis.Should().Be(96_000);
        estimate.HighMillis.Should().Be(96_000);
        estimate.TypicalMillis.Should().Be(96_000);
        estimate.FixedMaxMillis.Should().Be(0, "the price is in the usual range, not counted again in the fixed total");
        (estimate.HighMillis + estimate.FixedMaxMillis).Should().Be(hold, "high + fixed stays the worst case");
        estimate.RequiredMillis.Should().Be(hold, "display only: the hold does not move");
    }

    [Fact]
    public void One_six_second_H3_Lite_clip_is_usually_48_credits()
    {
        WorkflowCostEstimate estimate = Estimate(Video(1, Inline("MiniMax-H3-Lite", 6, 1)), 6 * LitePerSecond);

        estimate.LowMillis.Should().Be(48_000);
        estimate.HighMillis.Should().Be(48_000);
        estimate.FixedMaxMillis.Should().Be(0);
    }

    [Fact]
    public void Takes_multiply_the_priced_seconds()
    {
        // Two 10 s takes = 20 s of the pricing's own shape; the hold the engine sizes is seconds x per-second price.
        VideoGenerateCreditHold? shape = VideoGenerateCreditPricing.TryShape(Inline("MiniMax-H3", 10, 2), null);
        shape.Should().NotBeNull();
        long hold = shape!.Value.Seconds * H3PerSecond;

        WorkflowCostEstimate estimate = Estimate(Video(1, Inline("MiniMax-H3", 10, 2)), hold);

        shape.Value.Clips.Should().Be(2);
        estimate.TypicalMillis.Should().Be(320_000);
        estimate.HighMillis.Should().Be(320_000);
        estimate.FixedMaxMillis.Should().Be(0);
    }

    [Fact]
    public void A_plan_sourced_step_keeps_a_zero_usual_range_and_only_the_ceiling()
    {
        const string planned = """{"planSource":"StepRef","model":"MiniMax-H3","resolution":"768P","maxClips":4}""";

        WorkflowCostEstimate estimate = Estimate(Video(1, planned), 384_000);

        estimate.HighMillis.Should().Be(0, "its clip count is unknown until the planner runs");
        estimate.FixedMaxMillis.Should().Be(384_000);
    }

    [Fact]
    public void A_zero_zero_range_has_no_usual_wording_in_the_assistant_summary()
    {
        CreditCostWording.RunCost(0, 0, 96, 96)!.Should().NotContain("usually").And.Contain("up to 96");
    }

    [Fact]
    public void On_the_past_runs_basis_the_video_stays_in_the_fixed_total_so_high_plus_fixed_never_understates()
    {
        long hold = 320_000; // best of two 10 s takes
        WorkflowStep step = Video(1, Inline("MiniMax-H3", 10, 2));
        DisplayCreditInputs display = DisplayCreditInputs.Empty with { RunTotals = [96_000, 96_000, 96_000, 96_000, 96_000], MinRuns = 5 };

        WorkflowCostEstimate estimate = WorkflowCostEstimator.EstimateFrom(
            [], [step], new Dictionary<int, long> { [1] = hold }, display, SeedProfilePricer.Instance);

        estimate.RangeBasis.Should().Be(CreditRangeBasis.PastRuns);
        estimate.HighMillis.Should().Be(96_000);
        estimate.FixedMaxMillis.Should().Be(hold);
        (estimate.HighMillis + estimate.FixedMaxMillis).Should().BeGreaterThanOrEqualTo(estimate.RequiredMillis);
        estimate.Steps.Single().FixedMaxMillis.Should().Be(hold);
    }
}
