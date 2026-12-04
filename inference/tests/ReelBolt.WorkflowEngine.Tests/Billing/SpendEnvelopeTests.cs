using System;
using AwesomeAssertions;
using ReelBolt.Shared.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

public class SpendEnvelopeTests
{
    [Fact]
    public void An_unknown_round_cost_refuses_the_plan()
    {
        SpendRefusal? refusal = SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Unknown("no chat price row"), 4), out SpendEnvelope? envelope);

        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(SpendEnvelopeRefusal.Unpriced);
        refusal.Reason.Should().Be("no chat price row");
        envelope.Should().BeNull();
    }

    [Fact]
    public void An_unknown_cost_refuses_when_its_cap_can_spend_it()
    {
        SpendRefusal? refusal = SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 4, AskWorst: PricedMillis.Unknown("seat unpriced"), MaxAsksPerTurn: 1, MaxAsks: 2),
            out SpendEnvelope? envelope);

        refusal!.Code.Should().Be(SpendEnvelopeRefusal.Unpriced);
        envelope.Should().BeNull();
    }

    [Fact]
    public void An_unknown_cost_with_a_zero_cap_does_not_refuse()
    {
        SpendRefusal? refusal = SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 4, AskWorst: PricedMillis.Unknown("seat unpriced"), MaxAsks: 0),
            out SpendEnvelope? envelope);

        refusal.Should().BeNull();
        envelope!.HoldMillis.Should().Be(4_000);
    }

    [Fact]
    public void A_bring_your_own_provider_is_an_explicit_zero_and_holds_nothing()
    {
        Guid org = Guid.NewGuid();
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.ByoZeroFor(org), 8, OrganizationId: org), out SpendEnvelope? envelope).Should().BeNull();

        envelope!.HoldMillis.Should().Be(0);
        envelope.MaxRounds.Should().Be(8);
        envelope.CanAfford(0, SpendActionKind.Round).Should().BeTrue();
        envelope.SettleMillis(0, platformManaged: true).Should().Be(0);
        envelope.SettleMillis(null, platformManaged: false).Should().Be(0);
    }

    [Fact]
    public void A_bring_your_own_zero_from_another_org_is_refused()
    {
        Guid mine = Guid.NewGuid();
        SpendRefusal? refusal = SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.ByoZeroFor(Guid.NewGuid()), 4, OrganizationId: mine), out SpendEnvelope? envelope);

        refusal!.Code.Should().Be(SpendEnvelopeRefusal.CrossOrg);
        envelope.Should().BeNull();

        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.ByoZeroFor(mine), 4), out SpendEnvelope? unbound)!.Code.Should().Be(SpendEnvelopeRefusal.CrossOrg);
        unbound.Should().BeNull("a bring-your-own zero without the caller's org is not bound");
    }

    [Fact]
    public void A_zero_known_price_is_not_a_price()
    {
        Action zero = () => PricedMillis.Of(0);
        zero.Should().Throw<ArgumentOutOfRangeException>();
        PricedMillis.ByoZeroFor(Guid.NewGuid()).Millis.Should().Be(0);
        PricedMillis.ByoZeroFor(Guid.NewGuid()).IsByoZero.Should().BeTrue();
        PricedMillis.Unknown("x").IsPriced.Should().BeFalse();
    }

    [Fact]
    public void Loop_bounds_and_the_hold_come_from_the_same_plan()
    {
        SpendEnvelope.TryPlanEditorAgent(1_000, configuredMaxRounds: 8, holdCeilingFactor: 4, out SpendEnvelope? envelope).Should().BeNull();

        envelope!.MaxRounds.Should().Be(4);
        envelope.HoldMillis.Should().Be(4_000, "four rounds at the single-call worst case");

        SpendEnvelope.TryPlanEditorAgent(1_000, configuredMaxRounds: 8, holdCeilingFactor: 16, out SpendEnvelope? wider).Should().BeNull();
        wider!.MaxRounds.Should().Be(8);
        wider.HoldMillis.Should().Be(8_000);
    }

    [Fact]
    public void The_round_cap_stops_the_loop_at_the_hold()
    {
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.Of(1_000), 4), out SpendEnvelope? envelope).Should().BeNull();

        for (int round = 0; round < 4; round++)
            envelope!.TryTake(round * 1_000, SpendActionKind.Round).Should().BeTrue();
        envelope!.TryTake(4_000, SpendActionKind.Round).Should().BeFalse();
        envelope.RoundsTaken.Should().Be(4);
    }

    [Fact]
    public void Can_afford_refuses_the_round_that_would_leave_the_hold_short()
    {
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.Of(1_000), 4), out SpendEnvelope? envelope).Should().BeNull();

        envelope!.CanAfford(3_000, SpendActionKind.Round).Should().BeTrue();
        envelope.CanAfford(3_001, SpendActionKind.Round).Should().BeFalse();
        envelope.CanAfford(-1, SpendActionKind.Round).Should().BeFalse();
    }

    [Fact]
    public void Ask_caps_bound_one_turn_and_the_whole_session()
    {
        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 1, AskWorst: PricedMillis.Of(100), MaxAsksPerTurn: 1, MaxAsks: 2),
            out SpendEnvelope? envelope).Should().BeNull();

        envelope!.TryTake(0, SpendActionKind.Ask).Should().BeTrue();
        envelope.TryTake(100, SpendActionKind.Ask).Should().BeFalse("the per-turn cap is one");
        envelope.NewTurn();
        envelope.TryTake(100, SpendActionKind.Ask).Should().BeTrue();
        envelope.NewTurn();
        envelope.TryTake(200, SpendActionKind.Ask).Should().BeFalse("the session cap is two");
    }

    [Fact]
    public void Station_and_extension_caps_are_part_of_the_hold()
    {
        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(
                PricedMillis.Of(1_000), 2,
                StationWorst: PricedMillis.Of(500), MaxStations: 2,
                ExtensionWorst: PricedMillis.Of(300), MaxExtensions: 1),
            out SpendEnvelope? envelope).Should().BeNull();

        envelope!.HoldMillis.Should().Be(3_300);
        envelope.CanAfford(0, SpendActionKind.Station).Should().BeTrue();
        envelope.TryTake(0, SpendActionKind.Station).Should().BeTrue();
        envelope.TryTake(500, SpendActionKind.Station).Should().BeTrue();
        envelope.TryTake(1_000, SpendActionKind.Station).Should().BeFalse();
        envelope.TryTake(1_000, SpendActionKind.Extension).Should().BeTrue();
        envelope.TryTake(1_300, SpendActionKind.Extension).Should().BeFalse();
    }

    [Fact]
    public void A_minimum_hold_raises_the_plan_without_raising_the_caps()
    {
        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 1, MinimumHoldMillis: 5_000), out SpendEnvelope? envelope).Should().BeNull();

        envelope!.HoldMillis.Should().Be(5_000);
        envelope.MaxRounds.Should().Be(1);
    }

    [Fact]
    public void Zero_usage_on_a_platform_call_settles_to_the_estimate()
    {
        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 4, Estimate: PricedMillis.Of(700)), out SpendEnvelope? envelope).Should().BeNull();

        envelope!.SettleMillis(null, platformManaged: true).Should().Be(700);
        envelope.SettleMillis(0, platformManaged: true).Should().Be(700);
        envelope.SettleMillis(420, platformManaged: true).Should().Be(420);
        envelope.SettleMillis(0, platformManaged: false).Should().Be(0);
        envelope.SettleMillis(null, platformManaged: false).Should().Be(0);
    }

    [Fact]
    public void Settle_never_exceeds_the_hold()
    {
        SpendEnvelope.TryPlan(
            new SpendEnvelopePlan(PricedMillis.Of(1_000), 4, Estimate: PricedMillis.Of(900)), out SpendEnvelope? envelope).Should().BeNull();

        envelope!.SettleMillis(40_000, platformManaged: true).Should().Be(4_000);
        envelope.SettleMillis(null, platformManaged: true).Should().Be(900);
    }

    [Fact]
    public void A_contradictory_plan_is_refused()
    {
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.Of(1), 0), out _)!.Code.Should().Be(SpendEnvelopeRefusal.InvalidPlan);
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.Of(1), 4, MaxAsksPerTurn: 2, MaxAsks: 1), out _)!.Code.Should().Be(SpendEnvelopeRefusal.InvalidPlan);
        SpendEnvelope.TryPlan(new SpendEnvelopePlan(PricedMillis.Of(1), 4, MaxStations: 1), out _)!.Code.Should().Be(SpendEnvelopeRefusal.InvalidPlan);
    }
}
