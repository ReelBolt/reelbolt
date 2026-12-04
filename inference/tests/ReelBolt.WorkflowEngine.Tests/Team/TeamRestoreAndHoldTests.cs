using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Team.TeamSessionTests;
using static ReelBolt.WorkflowEngine.Tests.RunTimelineServiceTests;

namespace ReelBolt.WorkflowEngine.Tests.Team;

public class TeamRestoreAndHoldTests
{
    private sealed class PendingStore(int pendingNumber, Guid pendingTurn) : ITeamTurnStore
    {
        public Task<IReadOnlyList<TeamTurnRecord>> ListAsync(Guid executionId, int teamStepOrder, CancellationToken ct) => Task.FromResult<IReadOnlyList<TeamTurnRecord>>([]);
        public Task<bool> MarkStartedAsync(Guid executionId, Guid? organizationId, int teamStepOrder, int turnNumber, int seatStepOrder, Guid turnId, CancellationToken ct) => Task.FromResult(true);
        public Task<(int Seat, Guid TurnId)?> PendingStartedAsync(Guid executionId, int teamStepOrder, int turnNumber, CancellationToken ct) =>
            Task.FromResult<(int Seat, Guid TurnId)?>(turnNumber == pendingNumber ? (2, pendingTurn) : null);
        public Task<bool> AppendAsync(Guid executionId, Guid? organizationId, int teamStepOrder, int sequence, TeamTurnRecord record, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class NeverFactory : ITeamTurnRunnerFactory
    {
        public Task<TeamTurnRunnerBundle> CreateAsync(StepExecutionContext context, TeamStepConfig cfg, TeamRoster roster, CancellationToken ct) =>
            throw new InvalidOperationException("the refusal must come before any session is built");
    }

    private static StepExecutionContext Team(Guid execution) => new()
    {
        Execution = new WorkflowExecution { Id = execution },
        Step = new WorkflowStep { StepOrder = 10, StepType = StepType.Team },
        AllSteps = [],
        AccumulatedOutput = "",
        CurrentStepIndex = 0,
        IterationCount = 0,
        CorrelationId = "c",
        StepOutputHistory = []
    };

    [Fact]
    public async Task Restore_with_the_real_writer_supersedes_a_crashed_turns_batches_that_no_record_names()
    {
        Env e = await SetupAsync();
        Guid t1 = Guid.NewGuid();
        Guid crashed = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, t1, 0, Act(Guid.NewGuid(), "e1")), default);       // revision 1, recorded
        await e.Svc.CommitAsync(Req(e, crashed, 1, Act(Guid.NewGuid(), "e2")), default);  // revision 2, the turn died before its record
        TeamTurnRecord[] records = [new TeamTurnRecord(2, TeamTurnKind.Work, 10, 1, 90, false, "{}", false, TurnId: t1)];
        TeamTurnRunner runner = new(e.Svc, e.Svc, [], new PendingStore(2, crashed), Team(e.Exec), Roster, records);

        Assert.True(await runner.RestoreRevisionAsync(1, records, default));
        RunTimelineHead head = (await e.Svc.GetHeadAsync(e.Exec, default))!;
        // Only the recorded turn's item is left in the film; the orphan batch is superseded by the turn's own id.
        Assert.Single(RunTimelineService.ReadDoc(head.DocumentJson).Tracks);
        Assert.Single(await e.Svc.ListBatchesAsync(e.Exec, false, default));
    }

    [Fact]
    public async Task Restore_with_the_real_writer_supersedes_later_recorded_turns_by_their_stored_ids_and_skips_turns_that_wrote_nothing()
    {
        Env e = await SetupAsync();
        Guid t1 = Guid.NewGuid();
        Guid t2 = Guid.NewGuid();
        await e.Svc.CommitAsync(Req(e, t1, 0, Act(Guid.NewGuid(), "e1")), default);
        await e.Svc.CommitAsync(Req(e, t2, 1, Act(Guid.NewGuid(), "e2")), default);
        TeamTurnRecord[] records =
        [
            new(2, TeamTurnKind.Work, 10, 1, 90, false, "{}", false, TurnId: t1),
            new(3, TeamTurnKind.Work, 10, 2, 70, false, "{}", false, TurnId: t2),
            // A turn that wrote nothing keeps the revision of the one before it: nothing of its own to supersede.
            new(2, TeamTurnKind.Refine, 10, 2, null, false, "{}", false, TurnId: Guid.NewGuid())
        ];
        TeamTurnRunner runner = new(e.Svc, e.Svc, [], new PendingStore(99, Guid.Empty), Team(e.Exec), Roster, records);
        Assert.True(await runner.RestoreRevisionAsync(1, records, default));
        Assert.Single(await e.Svc.ListBatchesAsync(e.Exec, false, default));
    }

    [Fact]
    public void The_scheduler_checks_turns_against_the_reserved_hold_not_only_the_ceiling()
    {
        // Ceiling 1M but only 500k is held: a 300k turn after 300k spent would pass the hold, so it does not start.
        TeamSessionState s = new() { LeadOpened = true, SpentMillis = 300_000, HoldMillis = 500_000 };
        s.SeatWorstMillis[2] = 300_000;
        Assert.Equal("credit_ceiling", TeamScheduler.Next(Cfg() with { MaxAsks = 0 }, Roster, new TeamBoard(), s).EndReason);
        s.HoldMillis = 900_000;
        Assert.Equal(TeamTurnKind.Work, TeamScheduler.Next(Cfg() with { MaxAsks = 0 }, Roster, new TeamBoard(), s).Kind);
        // Nothing reserved (billing off): the ceiling alone applies, as before.
        s.HoldMillis = null;
        Assert.Equal(TeamTurnKind.Work, TeamScheduler.Next(Cfg() with { MaxAsks = 0 }, Roster, new TeamBoard(), s).Kind);
    }

    [Fact]
    public async Task A_reserved_hold_with_no_seat_prices_refuses_to_start_with_a_refunded_answer()
    {
        StepExecutionContext context = Team(Guid.NewGuid());
        context.CreditHoldMillis = 800_000;
        context.TeamSeatHoldsMillis = new Dictionary<int, long>();
        TeamStepConfig cfg = Cfg() with { MemberStepOrders = [11, 12], LeadStepOrder = 11, ReviewerStepOrder = 13 };
        context.Step.TeamConfigJson = System.Text.Json.JsonSerializer.Serialize(cfg);
        context.AllSteps.Add(context.Step);
        foreach (int o in new[] { 11, 12, 13 })
            context.AllSteps.Add(new WorkflowStep { StepOrder = o, StepType = StepType.Agent });
        StepExecutionResult result = await new TeamStepExecutor(new NeverFactory()).ExecuteAsync(context);
        Assert.Equal(StepStatus.Failed, result.Status);
        Assert.Equal("TEAM_HOLD_UNKNOWN", result.FailureCode);
        Assert.Equal(FailureClass.PlatformInternal, result.FailureClass);
    }

    [Fact]
    public void No_clean_revision_is_the_platforms_unless_the_customers_own_content_caused_it_and_event_numbers_never_repeat()
    {
        StepExecutionContext context = Team(Guid.NewGuid());
        Assert.Equal(FailureClass.PlatformInternal, TeamStepExecutor.NoCleanRevision(context, "bound").FailureClass);
        Assert.Equal(FailureClass.UserInput, TeamStepExecutor.NoCleanRevision(context, "bound", customerCause: true).FailureClass);

        // Two sessions (a run and its Resume) on the same millisecond, and a clock that goes back: still strictly increasing per session.
        EventSequence a = new();
        long first = a.Next(1_000);
        Assert.True(a.Next(1_000) > first);
        long back1 = a.Next(500);
        Assert.True(a.Next(500) > back1);
        EventSequence resumed = new();
        Assert.True(resumed.Next(2_000) > first);
    }

    [Fact]
    public async Task A_resume_takes_back_a_crashed_turns_batches_before_the_turn_runs_again_even_under_a_new_step_result()
    {
        Env e = await SetupAsync();
        EfTeamTurnStore store = new(e.Services.GetRequiredService<IServiceScopeFactory>(), e.Lease);
        Guid firstRow = Guid.NewGuid();
        Guid orphanTurn = TeamTurnRunner.TurnId(firstRow, 1);

        // The first process marked turn 1 as started, wrote a batch under its turn id, and died before it recorded the turn.
        Assert.True(await store.MarkStartedAsync(e.Exec, null, 10, 1, 2, orphanTurn, default));
        await e.Svc.CommitAsync(Req(e, orphanTurn, 0, Act(Guid.NewGuid(), "e1")), default);
        Assert.Single(RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson).Tracks);

        // The resume runs under a NEW step-result row, so the orphan cannot be found by the new row's ids: the marker finds it.
        StepExecutionContext resumed = Team(e.Exec);
        resumed.StepResultId = Guid.NewGuid();
        TeamTurnRunner runner = new(e.Svc, e.Svc, [], store, resumed, Roster, []);
        Assert.Equal(2, await runner.PendingStartedSeatAsync(1, default));
        Assert.True(await runner.DiscardCrashedTurnAsync(1, default));
        Assert.Empty(RunTimelineService.ReadDoc((await e.Svc.GetHeadAsync(e.Exec, default))!.DocumentJson).Tracks);

        // The turn then re-marks itself under its own new id: the marker is rewritten, not refused, so a second crash is found too.
        Guid newTurn = TeamTurnRunner.TurnId(resumed.StepResultId, 1);
        Assert.True(await store.MarkStartedAsync(e.Exec, null, 10, 1, 2, newTurn, default));
        Assert.Equal(newTurn, (await store.PendingStartedAsync(e.Exec, 10, 1, default))!.Value.TurnId);
    }

    [Fact]
    public async Task A_turn_that_costs_more_than_its_seats_hold_ends_the_session_cleanly_after_it()
    {
        // The runner flags the turn: spend 500 against a hold of 100.
        FakeExecutor ex = new(StepType.Agent);
        StepExecutionContext team = Team(Guid.NewGuid());
        team.AllSteps.Add(new WorkflowStep { StepOrder = 2, StepType = StepType.Agent });
        team.TeamSeatHoldsMillis = new Dictionary<int, long> { [2] = 100 };
        long credits = 0;
        TeamTurnRunner runner = new(new FakeStore(), null!, [new FakeExecutor(StepType.Agent, () => credits += 500)], new FakeTurnStore(), team, Roster, [], null, null, () => (credits, 0));
        TeamTurnOutcome o = await runner.RunTurnAsync(new TeamNextTurn(TeamTurnKind.Work, 2), new FakeSession { Self = Editor }, default);
        Assert.True(o.OverBudget);
        Assert.Equal(500, o.SpentMillis);

        // The session then ends at the best revision with the spend counted, and starts no further turn.
        FakeRunner r = new() { OnTurn = (t, sess) => new TeamTurnOutcome(500, 0, null, true, default, OverBudget: t.Kind == TeamTurnKind.Work) };
        TeamSessionResult res = await new TeamSessionRunner(Cfg(), Roster, r).RunAsync([], default);
        Assert.Equal("turn_over_budget", res.Reason);
        Assert.Equal(TeamVerdict.ClosedAtBest, res.Verdict);
        Assert.Equal(2, r.Records.Count); // the lead's opening turn, then the work turn that passed its hold
    }
}
