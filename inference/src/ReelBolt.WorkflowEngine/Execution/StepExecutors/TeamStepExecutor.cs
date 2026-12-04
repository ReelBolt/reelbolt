using System.Diagnostics;
using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Team;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// Executes <see cref="StepType.Team"/>: a team session over the member steps named in <see cref="TeamStepConfig"/>. Never
/// step-cached as a whole (see StepCachePolicy); resumes from the last committed turn record; every ending leaves the step
/// Completed, so the run goes on to render the best revision. The member steps stay ordinary steps in the graph and are run by
/// the session, not by the graph walk, so the step after the team is the next step past the highest member.
/// </summary>
public sealed class TeamStepExecutor(
    ITeamTurnRunnerFactory? factory = null, ILogger<TeamStepExecutor>? logger = null) : IStepExecutor
{
    public StepType StepType => StepType.Team;

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
    {
        Stopwatch sw = Stopwatch.StartNew();
        TeamStepConfig? cfg = TeamStepConfig.Parse(context.Step.TeamConfigJson);
        if (cfg is null || cfg.Validate().Count > 0)
            return Fail(context, "INVALID_CONFIG: the team step's config is missing or invalid.");
        if (factory is null)
            return Fail(context, "TEAM_UNAVAILABLE: the run timeline is not available, so no team session can run.");
        if (cfg.IsWorkflow)
            return await ExecuteWorkflowAsync(context, cfg, sw);

        // The seats are the steps directly after the team: one before it would run twice, one past a gap would skip what sits between.
        if (TeamSeatPlacement.Check(cfg, context.Step.StepOrder, context.AllSteps.Select(s => s.StepOrder)) is { } placement)
            return Fail(context, $"INVALID_CONFIG: {placement}.");
        TeamRoster? roster = BuildRoster(cfg, context.AllSteps);
        if (roster is null)
            return Fail(context, "INVALID_CONFIG: a team member names a step that does not exist.");

        // A reserved hold with no seat prices behind it (the planner failed, or the org has no history and nothing could be priced) cannot be
        // checked turn by turn: the session refuses to start, with a typed answer that is refunded (the failure is ours, not the customer's).
        if (context.CreditHoldMillis is > 0 && (context.TeamSeatHoldsMillis is null || context.TeamSeatHoldsMillis.Values.All(v => v <= 0)))
            return HoldUnknown(context);

        TeamTurnRunnerBundle bundle = await factory.CreateAsync(context, cfg, roster, context.CancellationToken);
        TeamSessionResult result;
        try
        {
            result = await new TeamSessionRunner(cfg, roster, bundle.Runner, bundle.Publish, context.TeamSeatHoldsMillis, bundle.Steering, context.CreditHoldMillis, logger)
                .RunAsync(bundle.Committed, context.CancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // The plan gate, a seat rule or a lost lease refused the team: the step fails with the reason.
            return Fail(context, $"TEAM_REFUSED: {ex.Message}");
        }
        logger?.LogInformation(
            "Team step {StepOrder} ended {Verdict} ({Reason}) after {Turns} turns, best revision {Best}",
            context.Step.StepOrder, result.Verdict, result.Reason, result.TurnsRun, result.BestRevision);

        // A customer's Stop with no clean revision to end on is the customer's choice: the spend is kept (TEAM_STOPPED_NO_RENDER, UserCancelled).
        if (result.Verdict == TeamVerdict.Failed && result.Reason.StartsWith("stopped_here", StringComparison.Ordinal))
            return NoRenderToStopOn(context);
        if (result.Verdict == TeamVerdict.Failed)
            return NoCleanRevision(context, result.Reason, result.CustomerCause);

        bool stopHere = result.Reason.StartsWith("stopped_here", StringComparison.Ordinal);
        if (stopHere)
        {
            bool rendered;
            try
            {
                rendered = await bundle.Runner.HasRenderForCleanRevisionAsync(result.BestRevision, context.CancellationToken);
            }
            catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A lookup that cannot answer is no render: the customer's stop still keeps and settles what was metered, never a refund.
                logger?.LogWarning(ex, "Team step {StepOrder}: the render lookup failed after a stop", context.Step.StepOrder);
                rendered = false;
            }

            if (!rendered)
                return NoRenderToStopOn(context);
        }

        string output = JsonSerializer.Serialize(new
        {
            mode = stopHere ? "stop" : result.Reason == "finished" ? "finish" : "session",
            verdict = result.Verdict.ToString().ToLowerInvariant(),
            reason = result.Reason,
            turns = result.TurnsRun,
            revision = result.BestRevision,
            openNotes = result.OpenNotes.Select(n => new { n.Id, n.Addressee, kind = n.Kind.ToString().ToLowerInvariant(), severity = n.Severity.ToString().ToLowerInvariant(), n.Text })
        });
        int? nextOrder = TeamSeatPlacement.FirstStepAfter(cfg, context.Step.StepOrder, context.AllSteps.Select(s => s.StepOrder));
        int next = nextOrder is { } n ? context.AllSteps.FindIndex(s => s.StepOrder == n) : -1;
        return new StepExecutionResult
        {
            Output = output,
            NextStepIndex = stopHere || next < 0 ? context.AllSteps.Count : next,
            NewIterationCount = context.IterationCount,
            DurationMs = sw.ElapsedMilliseconds,
            Status = StepStatus.Completed
        };
    }

    /// <summary>
    /// Team shape two: every agent node in play is a member, every deterministic or paid node a station. Fixed analysis runs before
    /// turn 1, the session runs, the final render runs after the close. The whole workflow is the one session, so nothing follows it.
    /// </summary>
    private async Task<StepExecutionResult> ExecuteWorkflowAsync(StepExecutionContext context, TeamStepConfig cfg, Stopwatch sw)
    {
        if (factory is not ITeamWorkflowFactory workflow)
            return Fail(context, "TEAM_UNAVAILABLE: stations are not available, so no whole-workflow team can run.");
        if (context.AllSteps.Any(s => s.StepOrder < context.Step.StepOrder))
            return Fail(context, "INVALID_CONFIG: a whole-workflow team must be the first step of the workflow.");

        TeamWorkflowPlan plan = TeamWorkflowResolver.Plan(cfg, context.Step, context.AllSteps, logger);
        if (plan.MemberStepOrders.Count is 0 or > TeamStepConfig.HardMaxMembers)
            return Fail(context, $"INVALID_CONFIG: a whole-workflow team needs between 1 and {TeamStepConfig.HardMaxMembers} agent nodes in play (found {plan.MemberStepOrders.Count}).");
        if (context.CreditHoldMillis is > 0 && plan.Requestable.Any(s => TeamWorkflow.IsPaidStation(s.Type)
                && (context.TeamSeatHoldsMillis is null
                    || !context.TeamSeatHoldsMillis.TryGetValue(s.StepOrder, out long stationHold)
                    || stationHold <= 0)))
            return HoldUnknown(context);
        TeamStepConfig seats = cfg with { MemberStepOrders = [.. plan.MemberStepOrders] };
        TeamRoster? roster = BuildRoster(seats, context.AllSteps);
        if (roster is null)
            return Fail(context, "INVALID_CONFIG: a team member names a step that does not exist.");

        TeamWorkflowBundle bundle = await workflow.CreateWorkflowAsync(context, cfg, roster, plan, context.CancellationToken);
        TeamSessionResult result;
        try
        {
            // Analysis the roster needs runs before the first turn; neither it nor the render is the lead's choice.
            if (await bundle.Stations.RunFixedBeforeAsync(context.CancellationToken) is { } analysisFailed)
                return Fail(context, analysisFailed);
            result = await new TeamSessionRunner(cfg, roster, bundle.Turns.Runner, bundle.Turns.Publish, context.TeamSeatHoldsMillis,
                steering: bundle.Turns.Steering, logger: logger, stations: bundle.Stations)
                .RunAsync(bundle.Turns.Committed, context.CancellationToken);
            // A render that did not run leaves no film: the step fails with the reason instead of passing on a missing render.
            if (await bundle.Stations.RunFinalRenderAsync(context.CancellationToken) is { } renderFailed)
                return Fail(context, renderFailed);
        }
        catch (InvalidOperationException ex)
        {
            return Fail(context, $"PLAN_OR_SEAT_REFUSED: {ex.Message}");
        }

        logger?.LogInformation(
            "Whole-workflow team ended {Verdict} ({Reason}) after {Turns} turns, best revision {Best}, station spend {Spend}",
            result.Verdict, result.Reason, result.TurnsRun, result.BestRevision, bundle.Stations.StationSpendMillis);
        string output = JsonSerializer.Serialize(new
        {
            verdict = result.Verdict.ToString().ToLowerInvariant(),
            reason = result.Reason,
            turns = result.TurnsRun,
            revision = result.BestRevision,
            stations = plan.Stations.Select(s => new { id = s.Id, uses = s.Uses, used = bundle.Stations.Ledger.UsedOf(s.StepOrder) }),
            openNotes = result.OpenNotes.Select(n => new { n.Id, n.Addressee, kind = n.Kind.ToString().ToLowerInvariant(), severity = n.Severity.ToString().ToLowerInvariant(), n.Text })
        });
        return new StepExecutionResult
        {
            Output = output,
            NextStepIndex = context.AllSteps.Count,
            NewIterationCount = context.IterationCount,
            DurationMs = sw.ElapsedMilliseconds,
            Status = StepStatus.Completed
        };
    }

    /// <summary>
    /// Nothing the team made passes the free checks: no render, and the failure is the platform's. Class <see cref="FailureClass.PlatformInternal"/>
    /// charges nothing and releases the hold (a refund), and the code names the cause.
    /// </summary>
    internal static StepExecutionResult NoCleanRevision(StepExecutionContext context, string reason, bool customerCause = false) => new()
    {
        Output = context.AccumulatedOutput,
        NextStepIndex = context.CurrentStepIndex + 1,
        NewIterationCount = context.IterationCount,
        Status = StepStatus.Failed,
        // Refunded either way; the class says whose it is: the customer's own content (a moderation block) is UserInput, anything else is ours.
        FailureClass = customerCause ? FailureClass.UserInput : FailureClass.PlatformInternal,
        FailureCode = "TEAM_NO_CLEAN_REVISION",
        ErrorDetails = $"TEAM_NO_CLEAN_REVISION: {reason}. No revision passed the timeline checks, so nothing was rendered."
    };

    /// <summary>The session's hold exists but the seats' own holds are unknown: no turn can be priced, so none starts. A refund (platform class).</summary>
    internal static StepExecutionResult HoldUnknown(StepExecutionContext context) => new()
    {
        Output = context.AccumulatedOutput,
        NextStepIndex = context.CurrentStepIndex + 1,
        NewIterationCount = context.IterationCount,
        Status = StepStatus.Failed,
        FailureClass = FailureClass.PlatformInternal,
        FailureCode = "TEAM_HOLD_UNKNOWN",
        ErrorDetails = "TEAM_HOLD_UNKNOWN: the team's hold could not be priced per seat, so the session was not started."
    };

    /// <summary>
    /// "Stop here" with no render of a clean revision to end on. Stopping is the customer's choice, so this is NOT a refund (fail closed: otherwise
    /// anyone could stop and get the work free): class <see cref="FailureClass.UserCancelled"/> keeps and settles what was spent.
    /// </summary>
    internal static StepExecutionResult NoRenderToStopOn(StepExecutionContext context) => new()
    {
        Output = context.AccumulatedOutput,
        NextStepIndex = context.CurrentStepIndex + 1,
        NewIterationCount = context.IterationCount,
        Status = StepStatus.Failed,
        FailureClass = FailureClass.UserCancelled,
        FailureCode = "TEAM_STOPPED_NO_RENDER",
        ErrorDetails = "TEAM_STOPPED_NO_RENDER: the team was stopped before any clean version had a render, so there is nothing to show."
    };

    private static StepExecutionResult Fail(StepExecutionContext context, string error) => new()
    {
        Output = context.AccumulatedOutput,
        NextStepIndex = context.CurrentStepIndex + 1,
        NewIterationCount = context.IterationCount,
        Status = StepStatus.Failed,
        ErrorDetails = error
    };

    /// <summary>Seats from the member steps' agents: a role word is the agent type, numbered when two members share one.</summary>
    internal static TeamRoster? BuildRoster(TeamStepConfig cfg, IReadOnlyList<WorkflowStep> steps)
    {
        if (cfg.MemberStepOrders.Concat(cfg.AdviserStepOrders).Concat(cfg.ReviewerStepOrder is { } rv ? [rv] : [])
            .Any(o => steps.FirstOrDefault(s => s.StepOrder == o) is { } st && !TeamStepConfig.IsSeatType(st.StepType)))
            return null;
        Dictionary<string, int> used = new(StringComparer.OrdinalIgnoreCase);
        TeamSeat? Seat(int order)
        {
            WorkflowStep? step = steps.FirstOrDefault(s => s.StepOrder == order);
            if (step is null)
                return null;
            string role = (step.AgentDefinition?.AgentType.ToString() ?? $"step{order}").ToLowerInvariant();
            int n = used.GetValueOrDefault(role) + 1;
            used[role] = n;
            return new TeamSeat(order, n == 1 ? role : $"{role}{n}");
        }

        List<TeamSeat> members = [];
        foreach (int o in cfg.MemberStepOrders)
        {
            TeamSeat? seat = Seat(o);
            if (seat is null)
                return null;
            members.Add(seat);
        }

        TeamSeat? reviewer = null;
        if (cfg.ReviewerStepOrder is { } ro && (reviewer = Seat(ro)) is null)
            return null;
        List<TeamSeat> advisers = [];
        foreach (int o in cfg.AdviserStepOrders)
        {
            TeamSeat? seat = Seat(o);
            if (seat is null)
                return null;
            advisers.Add(seat);
        }

        TeamSeat lead = members.First(m => m.StepOrder == cfg.EffectiveLead);
        return new TeamRoster(lead, members, reviewer, advisers);
    }
}
