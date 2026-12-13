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
/// A stored <see cref="StepType.VideoCompile"/> step is never dispatched: it is held and estimated at nothing, like the
/// render plan step, and only the render beside it is priced and scaled by the output resolution.
/// </summary>
public class StoredCompileBillingTests
{
    private static readonly Guid Agent = Guid.Parse("c0c0c0c0-0000-4000-8000-0000000000c1");

    [Fact]
    public void A_stored_compile_has_the_same_zero_hold_as_the_plan_step()
    {
        StepCreditDefaults.MillisFor(StepType.VideoCompile).Should().Be(StepCreditDefaults.MillisFor(StepType.ResolveRunTimeline));
        StepCreditDefaults.IsNotCharged(StepType.VideoCompile).Should().BeTrue();
        StepCreditDefaults.IsNotCharged(StepType.TimelineRender).Should().BeFalse();
    }

    [Fact]
    public void A_stored_compile_has_no_usage_profile_quantities()
    {
        StepUsageProfiles.For(StepType.VideoCompile, null).Quantities.Should().BeEmpty();
        StepUsageProfiles.For(StepType.TimelineRender, null).Quantities.Should().NotBeEmpty();
    }

    [Fact]
    public void A_stored_compile_does_not_render_the_output_but_the_render_does()
    {
        ResolutionHoldScaling.RendersOutput(StepType.VideoCompile, null).Should().BeFalse();
        ResolutionHoldScaling.RendersOutput(StepType.TimelineRender, null).Should().BeTrue();
    }

    [Fact]
    public void A_stored_compile_beside_a_render_holds_nothing_and_the_render_holds_its_price()
    {
        WorkflowStep[] steps =
        [
            new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoCompile, AgentDefinitionId = Agent },
            new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.TimelineRender, AgentDefinitionId = Agent }
        ];
        var estimator = new StepCreditEstimator([]);
        IReadOnlyDictionary<Guid, AgentType> types = ColdStartStepPricing.KnownAgentTypes(steps);

        RunHoldPlan plan = RunCreditHolds.Plan(steps, estimator, null, types, SeedProfilePricer.Instance, null);

        plan.HoldsMillis[0].Should().Be(0);
        plan.HoldsMillis[1].Should().BePositive();
        plan.RendersOutput.Should().Equal(false, true);
    }
}
