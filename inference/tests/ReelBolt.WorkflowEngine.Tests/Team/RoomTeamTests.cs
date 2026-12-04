using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MassTransit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Agents.Rooms;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Team;

public class RoomTeamTests
{
    [Fact]
    public void Plan_config_is_valid_and_roster_names_seats()
    {
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(3);
        Assert.Empty(cfg.Validate());
        TeamRoster roster = RoomTeamPlan.BuildRoster(["Pacing", "pacing", ""]);
        Assert.Equal(3, roster.Advisers.Count);
        Assert.Equal(3, roster.Advisers.Select(a => a.Role.ToLowerInvariant()).Distinct().Count());
        Assert.Equal(RoomTeamPlan.DirectorOrder, roster.Lead.StepOrder);
    }

    [Fact]
    public void TeamMode_is_off_by_default_and_not_serialized()
    {
        var cfg = new EditRoomStepConfig();
        Assert.False(((IRoomStepConfig)cfg).TeamMode);
        Assert.DoesNotContain("teamMode", System.Text.Json.JsonSerializer.Serialize(cfg), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Session_runs_director_open_asks_each_seat_then_closes()
    {
        List<string> order = [];
        var runner = new RoomTeamTurnRunner(
            (kind, _, _) => { order.Add($"director:{kind}"); return Task.FromResult(new RoomTurnResult("Director", kind.ToString(), false, TimeSpan.Zero)); },
            (i, _, _, _) => { order.Add($"seat{i}"); return Task.FromResult(new RoomTurnResult($"S{i}", "view", false, TimeSpan.Zero)); });
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(2);
        TeamRoster roster = RoomTeamPlan.BuildRoster(["A", "B"]);

        TeamSessionResult result = await new TeamSessionRunner(cfg, roster, runner).RunAsync([], CancellationToken.None);

        Assert.Equal(["director:Open", "seat0", "seat1", "director:Close"], order);
        Assert.Equal(4, runner.Transcript.Count);
        Assert.Equal(TeamVerdict.Done, result.Verdict);
    }

    private static RoomTeamTurnRunner Runner(List<string> order, Func<(long Millis, int Unpriced)?>? probe = null, bool metered = false) => new(
        (kind, _, _) => { order.Add($"director:{kind}"); return Task.FromResult(new RoomTurnResult("Director", kind.ToString(), false, TimeSpan.Zero)); },
        (i, _, _, _) => { order.Add($"seat{i}"); return Task.FromResult(new RoomTurnResult($"S{i}", "view", false, TimeSpan.Zero)); },
        null, probe, metered);

    [Fact]
    public async Task A_room_of_four_seats_asks_all_four()
    {
        List<string> order = [];
        RoomTeamTurnRunner runner = Runner(order);
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(4, roomMaxTurns: 8);
        TeamRoster roster = RoomTeamPlan.BuildRoster(["A", "B", "C", "D"]);

        await new TeamSessionRunner(cfg, roster, runner).RunAsync([], CancellationToken.None);

        Assert.Equal(["director:Open", "seat0", "seat1", "seat2", "seat3", "director:Close"], order);
    }

    [Fact]
    public async Task The_rooms_turn_ceiling_bounds_the_asks()
    {
        List<string> order = [];
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(4, roomMaxTurns: 4);
        await new TeamSessionRunner(cfg, RoomTeamPlan.BuildRoster(["A", "B", "C", "D"]), Runner(order)).RunAsync([], CancellationToken.None);
        Assert.Equal(2, order.Count(o => o.StartsWith("seat", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_metered_turn_whose_cost_cannot_be_measured_closes_the_session_before_the_close_turn()
    {
        List<string> order = [];
        RoomTeamTurnRunner runner = Runner(order, probe: () => null, metered: true);
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(1, 8, ceilingMillis: 1_000);

        TeamSessionResult result = await new TeamSessionRunner(cfg, RoomTeamPlan.BuildRoster(["A"]), runner).RunAsync([], CancellationToken.None);

        Assert.DoesNotContain("director:Close", order);
        Assert.NotEqual(TeamVerdict.Done, result.Verdict);
    }

    [Fact]
    public async Task A_metered_turn_over_the_hold_closes_the_session()
    {
        List<string> order = [];
        long spent = 0;
        RoomTeamTurnRunner runner = Runner(order, probe: () => (spent += 600, 0), metered: true);
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(1, 8, ceilingMillis: 500);

        await new TeamSessionRunner(cfg, RoomTeamPlan.BuildRoster(["A"]), runner).RunAsync([], CancellationToken.None);

        Assert.DoesNotContain("director:Close", order);
    }

    [Fact]
    public async Task A_metered_session_within_the_hold_still_closes_normally()
    {
        List<string> order = [];
        long spent = 0;
        RoomTeamTurnRunner runner = Runner(order, probe: () => (spent += 10, 0), metered: true);
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(1, 8, ceilingMillis: 10_000);

        TeamSessionResult result = await new TeamSessionRunner(cfg, RoomTeamPlan.BuildRoster(["A"]), runner).RunAsync([], CancellationToken.None);

        Assert.Equal(TeamVerdict.Done, result.Verdict);
        Assert.Contains("director:Close", order);
    }

    [Fact]
    public void The_synthesis_worst_case_is_reserved_inside_the_hold()
    {
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(1, 8, ceilingMillis: 1_000, synthesisAttempts: 1);
        // 1 seat: 3 turns + 1 synthesis share the hold, so a quarter is reserved.
        Assert.Equal(750, cfg.SessionCeilingMillis);
        Assert.Equal(250, RoomTeamPlan.SynthesisReserveMillis(1_000, 1, 1));
        Assert.True(RoomTeamPlan.SessionCeiling(1, 1, 1) >= 1);
    }

    [Fact]
    public async Task A_ceiling_that_ends_the_room_early_leaves_room_for_the_synthesis_inside_the_hold()
    {
        const long hold = 1_000;
        List<string> order = [];
        long spent = 0;
        // Each turn costs 400: Open (with its ask) is spent, then Close would need 400 + 400 > the 750 ceiling.
        RoomTeamTurnRunner runner = Runner(order, probe: () => (spent += 400, 0), metered: true);
        TeamStepConfig cfg = RoomTeamPlan.BuildConfig(1, 8, ceilingMillis: hold, synthesisAttempts: 1);

        TeamSessionResult result = await new TeamSessionRunner(cfg, RoomTeamPlan.BuildRoster(["A"]), runner).RunAsync([], CancellationToken.None);

        Assert.DoesNotContain("director:Close", order);
        Assert.NotEqual(TeamVerdict.Done, result.Verdict);
        long sessionSpend = spent / 2; // two probes per turn, 400 apart
        long synthesisWorst = 400;     // one call at the dearest turn's cost
        Assert.True(sessionSpend + synthesisWorst <= hold, $"session {sessionSpend} + synthesis {synthesisWorst} must fit {hold}");
    }

    [Fact]
    public async Task An_asked_seat_runs_with_the_team_session_and_timeline_ambients_suspended_and_restored_after()
    {
        ITeamSession? sessionInside = new Mock<ITeamSession>().Object;
        ITimelineHost? hostInside = new Mock<ITimelineHost>().Object;
        var runner = new RoomTeamTurnRunner(
            (_, _, _) => Task.FromResult(new RoomTurnResult("Director", "d", false, TimeSpan.Zero)),
            async (_, _, _, _) =>
            {
                // Read after a real async hop, as a seat agent's tool call does: the suspension must flow down the awaited chain.
                await Task.Yield();
                sessionInside = TeamSessionAmbient.Session;
                hostInside = TimelineStepAmbient.Host;
                return new RoomTurnResult("A", "view", false, TimeSpan.Zero);
            });
        ITeamSession outer = new Mock<ITeamSession>().Object;
        ITimelineHost outerHost = new Mock<ITimelineHost>().Object;

        using (TeamSessionAmbient.Enter(outer))
        using (TimelineStepAmbient.Enter(outerHost))
        {
            string? answer = await runner.AskAsync(new TeamSeat(RoomTeamPlan.FirstSeatOrder, "A"), "q", outer, CancellationToken.None);

            Assert.Equal("view", answer);
            Assert.Same(outer, TeamSessionAmbient.Session);
            Assert.Same(outerHost, TimelineStepAmbient.Host);
        }

        Assert.Null(sessionInside);
        Assert.Null(hostInside);
    }

    [Fact]
    public async Task An_ask_the_remaining_budget_cannot_cover_is_skipped()
    {
        long spent = 0;
        int ran = 0;
        var runner = new RoomTeamTurnRunner(
            (_, _, _) => Task.FromResult(new RoomTurnResult("Director", "d", false, TimeSpan.Zero)),
            (_, _, _, _) =>
            {
                ran++;
                spent += 600;
                return Task.FromResult(new RoomTurnResult("A", "view", false, TimeSpan.Zero));
            },
            null, () => (spent, 0), metered: true, ceilingMillis: 1_000, askWorstMillis: 400);
        ITeamSession session = new Mock<ITeamSession>().Object;
        TeamSeat seat = new(RoomTeamPlan.FirstSeatOrder, "A");

        string? first = await runner.AskAsync(seat, "q", session, CancellationToken.None);
        string? second = await runner.AskAsync(seat, "q", session, CancellationToken.None);

        Assert.Equal("view", first);
        Assert.Null(second);   // 400 left, the dearest ask measured so far cost 600
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task An_ask_with_an_unreadable_meter_is_skipped_when_metered()
    {
        int ran = 0;
        var runner = new RoomTeamTurnRunner(
            (_, _, _) => Task.FromResult(new RoomTurnResult("Director", "d", false, TimeSpan.Zero)),
            (_, _, _, _) => { ran++; return Task.FromResult(new RoomTurnResult("A", "v", false, TimeSpan.Zero)); },
            null, () => null, metered: true, ceilingMillis: 1_000, askWorstMillis: 1);

        Assert.Null(await runner.AskAsync(new TeamSeat(RoomTeamPlan.FirstSeatOrder, "A"), "q", new Mock<ITeamSession>().Object, CancellationToken.None));
        Assert.Equal(0, ran);
    }

    [Fact]
    public void A_zero_hold_ends_the_session_but_no_hold_does_not()
    {
        Assert.True(RoomTeamPlan.HoldEndsSession(0));
        Assert.False(RoomTeamPlan.HoldEndsSession(null));
        Assert.False(RoomTeamPlan.HoldEndsSession(500));
        Assert.True(RoomTeamPlan.CallShareMillis(1_000, 2, 1) > 0);
    }

    [Fact]
    public void Each_rooms_team_events_have_their_own_sequence_space()
    {
        long a = RoomTeamPlan.EventSequenceBase(3);
        long b = RoomTeamPlan.EventSequenceBase(4);
        Assert.NotEqual(a, b);
        Assert.True(b - a >= 1_000_000);
    }

    [Fact]
    public async Task A_published_room_event_carries_prose_but_never_the_rooms_short_ids()
    {
        WorkflowTeamEvent? published = null;
        var bus = new Mock<IBus>();
        bus
            .Setup(e => e.Publish(It.IsAny<WorkflowTeamEvent>(), It.IsAny<CancellationToken>()))
            .Callback<WorkflowTeamEvent, CancellationToken>((evt, _) => published = evt)
            .Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        services.AddSingleton(bus.Object);
        using ServiceProvider provider = services.BuildServiceProvider();
        var publisher = new RoomTeamEventPublisher(provider);
        IReadOnlyDictionary<string, string> names = new Dictionary<string, string> { [RoomTeamPlan.DirectorRole] = "Director" };

        await publisher.PublishAsync(
            Guid.NewGuid(), 1, WorkflowTeamEventKind.Turn, RoomTeamPlan.DirectorRole,
            "Keep s1 through s2, cut the silence g3 and the take t12.", names, CancellationToken.None);

        Assert.NotNull(published);
        Assert.DoesNotContain("s1", published.Text);
        Assert.DoesNotContain("s2", published.Text);
        Assert.DoesNotContain("g3", published.Text);
        Assert.DoesNotContain("t12", published.Text);
        Assert.Contains("Keep", published.Text);
        Assert.Contains("cut the silence", published.Text);
    }
}
