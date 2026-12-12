#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

/// <summary>
/// A converted run holds a plan-mode resolve step where its compile planned and a render where its compile encoded. The plan step is estimated
/// and held at zero, the render carries the encode, and a Retry or Resume that charges only some of the steps never quotes the encode twice.
/// </summary>
public sealed class ConvertedRunEstimateTests
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static WorkflowStep Plan(int order) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.ResolveRunTimeline,
        PlanConfigJson = JsonSerializer.Serialize(
            new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0) with { ShadowOnly = true }, ConfigJson)
    };

    private static WorkflowStep Render(int order) => new() { Id = Guid.NewGuid(), StepOrder = order, StepType = StepType.TimelineRender };

    private static WorkflowStep Compile(int order) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = order,
        StepType = StepType.VideoCompile,
        PlanConfigJson = JsonSerializer.Serialize(new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 0), ConfigJson)
    };

    [Fact]
    public void The_estimate_prices_the_plan_step_at_zero_and_the_render_carries_the_encode()
    {
        WorkflowCostEstimate converted = WorkflowCostEstimator.EstimateFrom([], [Plan(1), Render(2)]);
        WorkflowCostEstimate rendered = WorkflowCostEstimator.EstimateFrom([], [Render(1)]);

        WorkflowStepCostEstimate plan = converted.Steps.Single(s => s.StepOrder == 1);
        WorkflowStepCostEstimate render = converted.Steps.Single(s => s.StepOrder == 2);
        plan.Basis.Should().Be(nameof(CreditEstimateBasis.NotCharged));
        plan.TypicalMillis.Should().Be(0);
        plan.HoldMillis.Should().Be(0);
        render.HoldMillis.Should().BePositive();
        converted.TypicalMillis.Should().Be(rendered.TypicalMillis, "the plan step adds nothing to the one encode");
        converted.RequiredMillis.Should().Be(rendered.RequiredMillis);
    }

    [Fact]
    public void A_retry_that_charges_only_the_render_quotes_the_one_encode()
    {
        IReadOnlyList<WorkflowStep> all = [Plan(1), Render(2)];
        WorkflowCostEstimate whole = WorkflowCostEstimator.EstimateFrom([], all);

        WorkflowCostEstimate charged = WorkflowCostEstimator.EstimateFrom([], [all[1]]);

        charged.TypicalMillis.Should().Be(whole.TypicalMillis);
        charged.RequiredMillis.Should().Be(whole.RequiredMillis, "retrying the render asks for exactly the encode the run asked for");
    }

    [Fact]
    public void A_resume_that_charges_only_the_plan_step_quotes_nothing()
    {
        WorkflowCostEstimate charged = WorkflowCostEstimator.EstimateFrom([], [Plan(1)]);

        charged.TypicalMillis.Should().Be(0);
        charged.HighMillis.Should().Be(0);
        charged.RequiredMillis.Should().Be(0);
    }

    [Fact]
    public void The_hold_plan_holds_nothing_for_the_plan_step_and_the_encode_once_for_the_render()
    {
        IReadOnlyList<WorkflowStep> converted = [Plan(1), Render(2)];

        RunHoldPlan convertedPlan = RunCreditHolds.Plan(
            converted, new StepCreditEstimator([]), null, ColdStartStepPricing.KnownAgentTypes(converted), SeedProfilePricer.Instance, null);

        convertedPlan.HoldsMillis[0].Should().Be(0, "a plan step records no usage, so it reserves nothing");
        convertedPlan.HoldsMillis[1].Should().BePositive();
        convertedPlan.RequiredMillis.Should().Be(convertedPlan.HoldsMillis[1], "the run is asked to afford the encode once");
    }
}
