namespace ReelBolt.Shared.Workflows.Team;

public enum TeamVerdict
{
    /// <summary>The session goes on.</summary>
    Continue,
    /// <summary>The film is done: layers 1 to 3 agree.</summary>
    Done,
    /// <summary>A bound or Finish now closed the session: restore the best revision; the run ends Passed.</summary>
    ClosedAtBest,
    /// <summary>The lead declared done but a layer refused; <see cref="TeamVerdictResult.Reason"/> says which.</summary>
    Refused,
    /// <summary>No revision passes layer 1, so there is nothing safe to render: the step fails and the executor classes it for a refund. Appended last.</summary>
    Failed
}

public sealed record TeamVerdictResult(TeamVerdict Verdict, string? Reason = null);

/// <summary>The facts the four layers read. Layer 1 are facts in code, layer 2 the reviewer's score, layer 3 the lead's call.</summary>
public sealed record TeamDoneInputs(
    bool CheckTimelineErrors, bool RenderProblem, bool ModerationBlocked,
    bool ReviewerConfigured, int? Score, int MinScore, bool HasOpenBlocker, bool LeadDeclared, bool BoundHit, bool FinishNow);

/// <summary>
/// Who decides the film is done: four layers, each able to stop the one above it. The session never fails a run for not
/// converging: a bound or Finish now ends it at the best revision, as a review loop's adjustments end today.
/// </summary>
public static class TeamDoneRule
{
    public static TeamVerdictResult Evaluate(TeamDoneInputs i)
    {
        if (i.BoundHit || i.FinishNow)
            return new(TeamVerdict.ClosedAtBest, i.FinishNow ? "finished" : "bound");
        if (!i.LeadDeclared)
            return new(TeamVerdict.Continue);

        // Layer 1: facts in code. No agent overrides them.
        if (i.CheckTimelineErrors)
            return new(TeamVerdict.Refused, "check_errors");
        if (i.RenderProblem)
            return new(TeamVerdict.Refused, "render_problem");
        if (i.ModerationBlocked)
            return new(TeamVerdict.Refused, "moderation");

        // Layer 2: the reviewer's score against the template's MinScore (no reviewer, no layer).
        if (i.ReviewerConfigured && (i.Score is null || i.Score < i.MinScore))
            return new(TeamVerdict.Refused, i.Score is null ? "not_scored" : "score_below_min");

        // Layer 3: the lead's call, with no open blocker.
        if (i.HasOpenBlocker)
            return new(TeamVerdict.Refused, "open_blocker");
        return new(TeamVerdict.Done);
    }

    /// <summary>
    /// The revision to restore when a bound, Finish now or a pause closes the session: the highest-scoring revision that passes layer 1
    /// (no validator error, no definite render problem, no moderation block), ties to the later; with none scored, the last layer-1-clean
    /// revision; with none clean at all, null (the session then fails: a film that breaks layer 1 is never rendered, a moderated one least of all).
    /// </summary>
    public static long? BestRevision(IEnumerable<(long Revision, int? Score, bool HasFactErrors)> scored)
    {
        List<(long Revision, int? Score, bool HasFactErrors)> clean = [.. scored.Where(r => !r.HasFactErrors)];
        (long Revision, int? Score, bool HasFactErrors)? best = null;
        foreach ((long Revision, int? Score, bool HasFactErrors) r in clean.Where(r => r.Score is not null))
        {
            if (best is null || r.Score >= best.Value.Score)
                best = r;
        }

        if (best is not null)
            return best.Value.Revision;
        return clean.Count > 0 ? clean[^1].Revision : null;
    }
}

/// <summary>The hold of a team session: the members' turn worst cases plus the counted add-ons, under the session ceiling.</summary>
public static class TeamHold
{
    public static long Compute(
        TeamStepConfig cfg, IReadOnlyList<long> memberTurnWorstMillis, long askWorstMillis, long previewWorstMillis)
    {
        // Every member could take MaxTurnsPerMember turns, but the session as a whole takes MaxTurns: the dearest turns count.
        long turns = memberTurnWorstMillis
            .SelectMany(w => Enumerable.Repeat(w, cfg.MaxTurnsPerMember))
            .OrderByDescending(w => w)
            .Take(cfg.MaxTurns)
            .Sum();
        long total = turns + cfg.MaxAsks * askWorstMillis + cfg.MaxPreviews * previewWorstMillis;
        return cfg.SessionCeilingMillis > 0 ? Math.Min(total, cfg.SessionCeilingMillis) : total;
    }

    /// <summary>
    /// The hold from each seat's own hold (by StepOrder): the members and the reviewer take turns; an ask is priced at the dearest
    /// seat's own hold (an adviser's, or a member's or the reviewer's when that is higher), never a fraction of a turn.
    /// </summary>
    public static long ForSeats(TeamStepConfig cfg, IReadOnlyDictionary<int, long> seatHoldMillis)
    {
        List<long> turnTakers = [];
        foreach (int order in cfg.MemberStepOrders.Concat(cfg.ReviewerStepOrder is { } r ? [r] : []))
            if (seatHoldMillis.TryGetValue(order, out long held))
                turnTakers.Add(held);
        long askWorst = turnTakers.Count == 0 ? 0 : turnTakers.Max();
        foreach (int order in cfg.AdviserStepOrders)
            if (seatHoldMillis.TryGetValue(order, out long held))
                askWorst = Math.Max(askWorst, held);
        return Compute(cfg, turnTakers, askWorst, previewWorstMillis: 0);
    }

    /// <summary>
    /// The hold of a whole-workflow team: the members' turns under the session ceiling, plus every station with a use count above zero
    /// at its worst case times its uses. The stations sit beside the ceiling, not under it: each keeps its own cap.
    /// </summary>
    public static long ForWorkflow(
        TeamStepConfig cfg, TeamWorkflowPlan plan, IReadOnlyDictionary<int, long> seatHoldMillis, IReadOnlyDictionary<int, long> stationHoldMillis)
    {
        TeamStepConfig seats = cfg with { MemberStepOrders = [.. plan.MemberStepOrders], AdviserStepOrders = [], ReviewerStepOrder = null, LeadStepOrder = null };
        return ForSeats(seats, seatHoldMillis) + StationsHold(plan, stationHoldMillis);
    }

    public static long StationsHold(TeamWorkflowPlan plan, IReadOnlyDictionary<int, long> stationHoldMillis) =>
        plan.Stations.Where(s => s.Uses > 0).Sum(s => stationHoldMillis.TryGetValue(s.StepOrder, out long h) ? Math.Max(0, h) * s.Uses : 0);

    /// <summary>What a closing session gives back: the worst case of every use that was never bought.</summary>
    public static long UnusedStationRelease(TeamWorkflowPlan plan, TeamStationLedger ledger, IReadOnlyDictionary<int, long> stationHoldMillis) =>
        plan.Stations.Where(s => s.Uses > 0)
            .Sum(s => stationHoldMillis.TryGetValue(s.StepOrder, out long h) ? Math.Max(0, h) * Math.Max(0, s.Uses - ledger.UsedOf(s.StepOrder)) : 0);
}
