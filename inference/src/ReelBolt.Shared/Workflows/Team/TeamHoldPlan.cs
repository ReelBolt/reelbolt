using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// The Team step's place in the run's hold plan (<c>RunCreditHolds.Plan</c>, the one the API's pre-run check and the engine's
/// reservation both read, so they cannot disagree). The team holds the sum of its seats' turn worst cases under the session
/// ceiling (<see cref="TeamHold.ForSeats"/>); its seat steps are run by the session and hold nothing of their own.
/// </summary>
public static class TeamHoldPlan
{
    /// <summary>
    /// Rewrites <paramref name="holds"/> (aligned with <paramref name="steps"/>) in place and returns the seats' own holds by StepOrder
    /// (what each seat would hold as an ordinary step), null when the run has no valid team.
    /// </summary>
    public static IReadOnlyDictionary<int, long>? Apply(IReadOnlyList<WorkflowStep> steps, long[] holds)
    {
        Dictionary<int, long>? seatHolds = null;
        // Step order to index, once: the loop below looks seats up by order for every team.
        Dictionary<int, int> indexOf = [];
        for (int i = 0; i < steps.Count; i++)
            indexOf[steps[i].StepOrder] = i;
        List<int> orders = [.. indexOf.Keys];

        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].StepType != StepType.Team
                || TeamStepConfig.Parse(steps[i].TeamConfigJson) is not { } cfg || cfg.Validate().Count > 0)
                continue;
            if (cfg.IsWorkflow)
            {
                // Shape two: the whole workflow is the session. Members take turns under the ceiling, every station is held at its
                // worst case times its uses, and no other step holds anything of its own (the team runs them all).
                // No input values here, so every Conditional keeps both branches in play (the larger, safe hold).
                TeamWorkflowPlan plan = TeamWorkflow.Plan(
                    cfg, steps[i].StepOrder,
                    [.. steps.Select(s => new TeamNode(s.StepOrder, s.StepType, s.TrueBranchStepOrder, s.FalseBranchStepOrder))], _ => null);
                Dictionary<int, long> memberHolds = [];
                Dictionary<int, long> stationHolds = [];
                Dictionary<int, long>? stationOwn = null;
                for (int k = 0; k < steps.Count; k++)
                {
                    if (k == i)
                        continue;
                    long own = Math.Max(0, holds[k]);
                    if (plan.MemberStepOrders.Contains(steps[k].StepOrder))
                        memberHolds[steps[k].StepOrder] = own;
                    else if (plan.Find(steps[k].StepOrder) is not null)
                        stationHolds[steps[k].StepOrder] = own;
                    if (plan.Find(steps[k].StepOrder) is not null)
                    {
                        // The broker reads a station's own hold from here: a paid station with none is refused as unpriced.
                        stationOwn ??= [];
                        stationOwn[steps[k].StepOrder] = own;
                    }
                    holds[k] = 0;
                }

                holds[i] = TeamHold.ForWorkflow(cfg, plan, memberHolds, stationHolds);
                seatHolds ??= [];
                foreach ((int order, long hold) in memberHolds.Concat(stationOwn ?? []))
                    seatHolds[order] = hold;
                continue;
            }

            // Fail closed: a team whose seats are not exactly the steps after it (the executor would refuse to run it) keeps every seat's
            // own hold, so nothing a misplaced layout can still run goes unheld.
            if (TeamSeatPlacement.Check(cfg, steps[i].StepOrder, orders) is not null)
                continue;
            Dictionary<int, long> mine = [];
            foreach (int order in cfg.MemberStepOrders.Concat(cfg.AdviserStepOrders).Concat(cfg.ReviewerStepOrder is { } r ? [r] : []))
            {
                if (indexOf.TryGetValue(order, out int at))
                    mine[order] = Math.Max(0, holds[at]);
            }

            holds[i] = TeamHold.ForSeats(cfg, mine);
            foreach (int order in mine.Keys)
                holds[indexOf[order]] = 0;
            seatHolds ??= [];
            foreach ((int order, long hold) in mine)
                seatHolds[order] = hold;
        }

        return seatHolds;
    }

    /// <summary>
    /// The dearest single turn of each valid, correctly placed team by the team step's StepOrder, from the seats' own holds (<c>RunHoldPlan.TeamSeatHolds</c>).
    /// What one extension is priced from: its turns at their worst case.
    /// </summary>
    public static IReadOnlyDictionary<int, long> DearestTurnByTeam(IReadOnlyList<WorkflowStep> steps, IReadOnlyDictionary<int, long>? seatHolds)
    {
        Dictionary<int, long> result = [];
        if (seatHolds is null)
            return result;
        foreach (WorkflowStep team in steps.Where(s => s.StepType == StepType.Team))
        {
            if (TeamStepConfig.Parse(team.TeamConfigJson) is not { } cfg || cfg.Validate().Count > 0
                || TeamSeatPlacement.Check(cfg, team.StepOrder, steps.Select(s => s.StepOrder)) is not null)
                continue;
            long worst = cfg.MemberStepOrders.Concat(cfg.AdviserStepOrders).Concat(cfg.ReviewerStepOrder is { } r ? [r] : [])
                .Select(o => seatHolds.GetValueOrDefault(o)).DefaultIfEmpty(0).Max();
            result[team.StepOrder] = worst;
        }

        return result;
    }
}
