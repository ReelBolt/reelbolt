namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// Maps a room (EditRoom, GraphicsRoom, ColorGradeRoom, DailiesRoom) onto the team machinery as a group of one craft (design "Four
/// shapes", A = migration path): the persona seats are advisers (they speak only when asked and write nothing), the room's director is
/// the lead, and the decision is the lead's close. A room has no member steps in the graph, so seats take synthetic StepOrders:
/// the director is <see cref="DirectorOrder"/> and seat i is <c>FirstSeatOrder + i</c>.
/// </summary>
public static class RoomTeamPlan
{
    public const int DirectorOrder = 0;
    public const int FirstSeatOrder = 1;
    public const string DirectorRole = "director";

    /// <summary>
    /// A room's spend is metered by the room's own usage and the step's hold, not by the team ceiling, so the session ceiling is set
    /// far above anything two turns plus asks can spend; the bounds that bind a room are its turn and ask counts.
    /// </summary>
    public const long UnmeteredCeilingMillis = long.MaxValue / 4;

    /// <summary>
    /// The room's own seat list and ceiling drive the bounds: every seat is asked once (a room of 4 seats asks 4), as long as the
    /// two director turns and the asks fit the room's turn ceiling. <paramref name="ceilingMillis"/> is the step's credit hold
    /// (null = no hold, so nothing to meter against). The per-turn ask bound is the seat count, not the step-team hard bound, because
    /// the roster is fixed by the room's seat list and the session is built here, never from stored config.
    /// </summary>
    public static TeamStepConfig BuildConfig(
        int seatCount, int roomMaxTurns = int.MaxValue, long? ceilingMillis = null, int synthesisAttempts = 1)
    {
        int seats = Math.Max(0, seatCount);
        int asks = Math.Min(seats, Math.Max(0, roomMaxTurns - 2));
        return new TeamStepConfig
        {
            MemberStepOrders = [DirectorOrder],
            LeadStepOrder = DirectorOrder,
            AdviserStepOrders = [.. Enumerable.Range(FirstSeatOrder, seats)],
            // Open + Close: the lead opens, asks its advisers, then closes with the decision.
            MaxTurns = 2,
            MaxTurnsPerMember = 2,
            MaxAsks = asks,
            MaxAsksPerTurn = asks,
            MaxPreviews = 0,
            SessionCeilingMillis = ceilingMillis is > 0
                ? SessionCeiling(ceilingMillis.Value, seats, synthesisAttempts)
                : UnmeteredCeilingMillis
        };
    }

    /// <summary>
    /// What the room's synthesis can cost at worst, reserved inside the hold. The step's hold covers the session's turns (the two
    /// director turns and one ask per seat) and up to <paramref name="synthesisAttempts"/> synthesis calls, so the synthesis gets its
    /// share of the hold at one call's worst case equal to a turn's.
    /// </summary>
    public static long SynthesisReserveMillis(long holdMillis, int seatCount, int synthesisAttempts)
    {
        long attempts = Math.Max(1, synthesisAttempts);
        long turns = Math.Max(0, seatCount) + 2;
        return holdMillis * attempts / (turns + attempts);
    }

    /// <summary>One call's share of the hold (a turn, an ask or a synthesis attempt): the worst case an ask is assumed to cost until one is measured.</summary>
    public static long CallShareMillis(long holdMillis, int seatCount, int synthesisAttempts) =>
        holdMillis / (Math.Max(0, seatCount) + 2 + Math.Max(1, synthesisAttempts));

    /// <summary>A step that was held for nothing (billing on, hold 0) cannot pay for a single turn: the session is not started.</summary>
    public static bool HoldEndsSession(long? holdMillis) => holdMillis is <= 0;

    /// <summary>Room events get their own sequence space per step, so two rooms of one execution never reuse a number the relay already saw.</summary>
    public static long EventSequenceBase(int stepOrder) => Math.Max(0, stepOrder) * 1_000_000L;

    /// <summary>The session ceiling: the hold less the synthesis reserve, never below 1 (a ceiling of 0 would read as unset).</summary>
    public static long SessionCeiling(long holdMillis, int seatCount, int synthesisAttempts) =>
        Math.Max(1, holdMillis - SynthesisReserveMillis(holdMillis, seatCount, synthesisAttempts));

    /// <summary>The seat names are the role words the director addresses its advisers by (case-insensitive, unique).</summary>
    public static TeamRoster BuildRoster(IReadOnlyList<string> seatNames)
    {
        TeamSeat lead = new(DirectorOrder, DirectorRole);
        List<TeamSeat> advisers = [];
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase) { DirectorRole };
        for (int i = 0; i < seatNames.Count; i++)
        {
            string role = string.IsNullOrWhiteSpace(seatNames[i]) ? $"seat{i + 1}" : seatNames[i].Trim();
            string unique = role;
            for (int n = 2; !used.Add(unique); n++)
                unique = $"{role}{n}";
            advisers.Add(new TeamSeat(FirstSeatOrder + i, unique));
        }

        return new TeamRoster(lead, [lead], null, advisers);
    }
}
