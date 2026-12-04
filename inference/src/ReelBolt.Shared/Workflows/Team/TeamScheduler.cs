namespace ReelBolt.Shared.Workflows.Team;

/// <summary>One seat of the roster: its step and the role word the others address it by.</summary>
public sealed record TeamSeat(int StepOrder, string Role);

/// <summary>The roster a template fixes: the lead and members (default turn order), the reviewer, the advisers.</summary>
public sealed record TeamRoster(TeamSeat Lead, IReadOnlyList<TeamSeat> Members, TeamSeat? Reviewer, IReadOnlyList<TeamSeat> Advisers)
{
    public TeamSeat? FindByRole(string role) =>
        Members.Concat(Reviewer is null ? [] : [Reviewer]).Concat(Advisers)
            .FirstOrDefault(s => string.Equals(s.Role, role, StringComparison.OrdinalIgnoreCase));
}

public enum TeamTurnKind
{
    /// <summary>The lead opens: reads the request and posts the plan.</summary>
    Open,
    /// <summary>A member's first work pass.</summary>
    Work,
    /// <summary>The reviewer reads the preview and the free checks, then leaves notes.</summary>
    Review,
    /// <summary>The owner of the oldest blocker, then open hand-offs, then should-notes.</summary>
    Refine,
    /// <summary>The lead ends the session or opens new tasks.</summary>
    Close,
    /// <summary>The lead reads what the customer said and turns it into tasks (a turn of its own, before any other work).</summary>
    Triage,
    /// <summary>
    /// Not a turn: a record that only saves the control cursor when a Stop or Finish is applied, so a Resume does not apply the same control again.
    /// Replay skips it for the turn counts.
    /// </summary>
    Control,
    /// <summary>Not a turn: the customer's Stop here was applied before this record; a Resume ends the session the same way rather than spending on.</summary>
    Stop,
    /// <summary>Not a turn: the customer's Finish now was applied before this record; a Resume ends the session at its best revision and goes on to render.</summary>
    Finish,
    /// <summary>No turn: the session is over; <see cref="TeamNextTurn.EndReason"/> says why.</summary>
    End
}

/// <summary>A record that carries a customer control or the cursors rather than a team turn: replay never counts it and never restores it.</summary>
public static class TeamTurnKindExtensions
{
    public static bool IsControlRecord(this TeamTurnKind kind) => kind is TeamTurnKind.Control or TeamTurnKind.Stop or TeamTurnKind.Finish;
}

/// <summary>The next turn, or the end. <see cref="PreviewFirst"/> asks the engine for a preview render before the turn.</summary>
public sealed record TeamNextTurn(TeamTurnKind Kind, int? StepOrder, bool PreviewFirst = false, string? EndReason = null);

/// <summary>What the scheduler needs to know about the session so far; the executor keeps it in step with the committed turn records.</summary>
public sealed class TeamSessionState
{
    public Dictionary<int, int> TurnsByStep { get; } = [];
    public int TotalTurns { get; set; }
    public bool LeadOpened { get; set; }
    public bool LeadClosed { get; set; }
    public int Reviews { get; set; }
    public int PreviewsUsed { get; set; }
    public int Asks { get; set; }
    public long SpentMillis { get; set; }
    public bool FinishNow { get; set; }

    /// <summary>True when work or a refinement happened since the last review, so the last score is stale.</summary>
    public bool ReviewDirty { get; set; }

    /// <summary>The most one turn of each seat can cost (its hold), by StepOrder; empty means unknown (the observed maximum is used).</summary>
    public Dictionary<int, long> SeatWorstMillis { get; } = [];

    /// <summary>
    /// What the session actually holds (the reserved hold, which is min(the seats' sum, the ceiling)); null when nothing is reserved (billing
    /// off). Turns are checked against the smaller of this and the ceiling, so a turn is never started that the hold cannot cover.
    /// </summary>
    public long? HoldMillis { get; set; }

    /// <summary>The dearest turn measured so far.</summary>
    public long MaxObservedTurnMillis { get; set; }

    /// <summary>The lead's plan: StepOrders in the order to work. Null means the template's default order.</summary>
    public List<int>? PlanOrder { get; set; }

    /// <summary>StepOrders the lead skipped.</summary>
    public HashSet<int> Skipped { get; } = [];

    /// <summary>StepOrders that have had their work-pass turn.</summary>
    public HashSet<int> Worked { get; } = [];

    public int Turns(int stepOrder) => TurnsByStep.GetValueOrDefault(stepOrder);

    public void RecordTurn(int stepOrder, TeamTurnKind kind)
    {
        TurnsByStep[stepOrder] = Turns(stepOrder) + 1;
        TotalTurns++;
        if (kind == TeamTurnKind.Review)
        {
            Reviews++;
            ReviewDirty = false;
        }
        else if (kind is TeamTurnKind.Work or TeamTurnKind.Refine)
        {
            // Only a member's work changes the film; the lead's turns write notes and hand-offs, not lanes.
            ReviewDirty = true;
            if (kind == TeamTurnKind.Work)
                Worked.Add(stepOrder);
        }
        else if (kind == TeamTurnKind.Open)
        {
            LeadOpened = true;
        }
    }
}

/// <summary>
/// The deterministic scheduler: the board drives the turns and no model picks the next speaker (docs "Scheduling: the board drives
/// the turns"). Opening, work, review, refine, close; a member with nothing open does not speak; every bound ends the session.
/// </summary>
public static class TeamScheduler
{
    public static TeamNextTurn Next(TeamStepConfig cfg, TeamRoster roster, TeamBoard board, TeamSessionState s)
    {
        TeamNextTurn next = Pick(cfg, roster, board, s);
        // The ceiling is checked BEFORE a turn against that turn's worst case (its seat's hold, else the dearest turn seen so far), so
        // a turn is never started that the hold could not cover. The Close turn is no exception: a session out of money just ends.
        long limit = Limit(cfg, s);
        if (next.Kind != TeamTurnKind.End && next.StepOrder is { } seat && limit > 0)
        {
            // The dearest seat hold known: what a seat with no (or a zero) worst case is priced at, and what an ask inside the turn can cost.
            long highest = Math.Max(s.SeatWorstMillis.Values.DefaultIfEmpty(0).Max(), s.MaxObservedTurnMillis);
            long worst = s.SeatWorstMillis.TryGetValue(seat, out long w) && w > 0 ? w : highest;
            // The asks the turn may make: at most the per-turn count and what is left of the session's, each at the dearest seat.
            long asks = Math.Max(0, Math.Min(cfg.MaxAsksPerTurn, cfg.MaxAsks - s.Asks)) * highest;
            if (s.SpentMillis + worst + asks > limit)
                return End("credit_ceiling");
        }

        return next;
    }

    private static TeamNextTurn Pick(TeamStepConfig cfg, TeamRoster roster, TeamBoard board, TeamSessionState s)
    {
        if (s.LeadClosed)
            return End("lead_done");
        if (s.TotalTurns >= cfg.MaxTurns)
            return End("max_turns");
        long cap = Limit(cfg, s);
        if (cap > 0 && s.SpentMillis >= cap)
            return End("credit_ceiling");

        int lead = roster.Lead.StepOrder;
        if (s.FinishNow)
            return End("finished");
        if (!s.LeadOpened)
            return new(TeamTurnKind.Open, lead);

        // The lead is a member like any other: its turns count against MaxTurnsPerMember, so the hold (seats x that cap) covers it.
        bool leadCanSpeak = CanSpeak(cfg, s, lead);

        // The lead's last turn is kept for the close, so a bound never ends the session without it.
        if (s.TotalTurns == cfg.MaxTurns - 1)
            return leadCanSpeak ? new(TeamTurnKind.Close, lead) : End("lead_turns");

        // The customer's words come first: the lead triages them before any member works again.
        // A triage turn is a lead turn like any other: it counts against the lead's cap and needs it to be able to speak, so customer notes
        // can never drive more paid turns than the hold covers. Notes left open when the lead is spent keep blocking its declaration.
        if (leadCanSpeak && board.HasUntriagedCustomerNote(roster.Lead.Role))
            return new(TeamTurnKind.Triage, lead);

        // Work: members in the plan order, once each, the lead excluded (it opened).
        foreach (int step in WorkOrder(cfg, roster, s))
        {
            if (!s.Worked.Contains(step) && !s.Skipped.Contains(step) && CanSpeak(cfg, s, step))
                return new(TeamTurnKind.Work, step);
        }

        // Refine: the oldest open blocker's owner, then open hand-offs, then should-notes.
        int? refine = RefineOwner(cfg, roster, board, s);

        // Review: after the first work pass, and again when work or a refinement has changed the film since the last score and no
        // refinement is waiting (so a declaration is judged on a current score). Each review follows a preview and the free checks.
        if (roster.Reviewer is { } reviewer && cfg.MaxPreviews > s.PreviewsUsed && CanSpeak(cfg, s, reviewer.StepOrder)
            && (s.Reviews == 0 || (s.ReviewDirty && refine is null)))
            return new(TeamTurnKind.Review, reviewer.StepOrder, PreviewFirst: true);

        if (refine is { } owner)
            return new(TeamTurnKind.Refine, owner);

        // An empty queue closes.
        return leadCanSpeak ? new(TeamTurnKind.Close, lead) : End("lead_turns");
    }

    /// <summary>The spend the session may reach: the ceiling, or the reserved hold when that is smaller (0 = unlimited, billing off).</summary>
    private static long Limit(TeamStepConfig cfg, TeamSessionState s)
    {
        long ceiling = cfg.SessionCeilingMillis > 0 ? cfg.SessionCeilingMillis : 0;
        if (s.HoldMillis is { } h && h > 0)
            return ceiling > 0 ? Math.Min(ceiling, h) : h;
        return ceiling;
    }

    private static TeamNextTurn End(string reason) => new(TeamTurnKind.End, null, EndReason: reason);

    private static bool CanSpeak(TeamStepConfig cfg, TeamSessionState s, int step) => s.Turns(step) < cfg.MaxTurnsPerMember;

    private static IEnumerable<int> WorkOrder(TeamStepConfig cfg, TeamRoster roster, TeamSessionState s)
    {
        IEnumerable<int> defaults = roster.Members.Select(m => m.StepOrder).Where(o => o != roster.Lead.StepOrder);
        if (s.PlanOrder is null)
            return defaults;
        // The lead may reorder and skip inside the roster, never add: unknown steps are dropped, unnamed members keep their place after.
        HashSet<int> known = [.. defaults];
        List<int> planned = [.. s.PlanOrder.Where(known.Contains).Distinct()];
        return planned.Concat(defaults.Where(o => !planned.Contains(o)));
    }

    private static int? RefineOwner(TeamStepConfig cfg, TeamRoster roster, TeamBoard board, TeamSessionState s)
    {
        int? Owner(string role)
        {
            TeamSeat? seat = roster.FindByRole(role);
            if (seat is null || roster.Advisers.Contains(seat) || !CanSpeak(cfg, s, seat.StepOrder))
                return null;
            return seat.StepOrder == roster.Lead.StepOrder ? null : seat.StepOrder;
        }

        foreach (TeamNote n in board.OpenNotes.Where(n => n.Severity == TeamNoteSeverity.Blocker))
            if (Owner(n.Addressee) is { } o)
                return o;
        foreach (TeamTask t in board.Tasks.Where(t => !t.Done))
            if (Owner(t.Role) is { } o)
                return o;
        foreach (TeamNote n in board.OpenNotes.Where(n => n.Severity == TeamNoteSeverity.Should))
            if (Owner(n.Addressee) is { } o)
                return o;
        return null;
    }
}
