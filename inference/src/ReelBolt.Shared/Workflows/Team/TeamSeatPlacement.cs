using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// Where a team's seats sit in the graph. A Team step runs its seats itself, so they must be the steps directly after it, with nothing
/// else between: a seat before the team would run twice (once in the walk, once as a seat) and a step between the team and a later seat
/// would be skipped silently. One rule, checked at save, by the linter and again by the executor.
/// </summary>
public static class TeamSeatPlacement
{
    /// <summary>
    /// Null when the layout is right, else a short sentence. <paramref name="stepOrders"/> are the workflow's step orders in graph order.
    /// </summary>
    public static string? Check(TeamStepConfig cfg, int teamStepOrder, IEnumerable<int> stepOrders)
    {
        List<int> seats = [.. cfg.MemberStepOrders.Concat(cfg.AdviserStepOrders).Concat(cfg.ReviewerStepOrder is { } r ? [r] : [])];
        if (seats.Count == 0)
            return null;
        List<int> after = [.. stepOrders.OrderBy(o => o).SkipWhile(o => o <= teamStepOrder)];
        if (seats.Any(s => s <= teamStepOrder))
            return "a seat comes before the team step, so it would run twice";
        if (after.Count < seats.Count)
            return "a seat is missing from the steps after the team step";
        HashSet<int> expected = [.. after.Take(seats.Count)];
        if (!expected.SetEquals(seats))
            return "the seats must be the steps directly after the team step, with no other step between them";
        return null;
    }

    /// <summary>The first step order after the team and its seats (null when the seats end the workflow).</summary>
    public static int? FirstStepAfter(TeamStepConfig cfg, int teamStepOrder, IEnumerable<int> stepOrders)
    {
        int last = cfg.MemberStepOrders.Concat(cfg.AdviserStepOrders).Concat(cfg.ReviewerStepOrder is { } r ? [r] : []).DefaultIfEmpty(teamStepOrder).Max();
        List<int> later = [.. stepOrders.Where(o => o > last).OrderBy(o => o)];
        return later.Count == 0 ? null : later[0];
    }

    /// <summary>The same check over loaded steps (the team's own order is its StepOrder).</summary>
    public static string? Check(TeamStepConfig cfg, WorkflowStep team, IEnumerable<WorkflowStep> steps) =>
        Check(cfg, team.StepOrder, steps.Select(s => s.StepOrder));
}
