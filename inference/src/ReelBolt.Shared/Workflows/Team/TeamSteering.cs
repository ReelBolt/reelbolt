namespace ReelBolt.Shared.Workflows.Team;

/// <summary>
/// What a customer control row asks of the session. <c>Stop</c> is the row the API stores as "pause" (its wire word and column value stay, which
/// costs no migration); everything a customer reads says "Stop here": no real pause exists.
/// </summary>
public enum TeamControlKind { Stop, Finish, Extend }

/// <summary>A customer message that reached the team: a direction, or the answer to a question the lead asked.</summary>
public sealed record TeamDirection(long Sequence, bool IsAnswer, string Text);

/// <summary>A control row. <see cref="ExtensionMillis"/> is the quote the customer accepted (extend only).</summary>
public sealed record TeamControl(long Sequence, TeamControlKind Kind, long? ExtensionMillis);

/// <summary>Everything new since the cursors, in sequence order, and the cursors after it.</summary>
public sealed record TeamSteeringBatch(
    IReadOnlyList<TeamDirection> Directions, IReadOnlyList<TeamControl> Controls, long MessageCursor, long ControlCursor)
{
    public static TeamSteeringBatch Empty(long messageCursor, long controlCursor) => new([], [], messageCursor, controlCursor);
}

/// <summary>
/// The customer's channel into a team session, read at every turn boundary. Read-only for messages (the API writes them); the one
/// write is the hold an accepted extension needs, taken fail-closed: false means the extension is ignored and nothing was held.
/// </summary>
public interface ITeamSteering
{
    /// <summary>True on a run started interactively; a public-API or scheduled start cannot be asked a question (nothing waits for a person).</summary>
    bool CanAsk { get; }

    Task<TeamSteeringBatch> PollAsync(long messageCursor, long controlCursor, CancellationToken ct);

    /// <summary>One hold per extend, at the accepted quote. False when it cannot be taken.</summary>
    Task<bool> TryHoldExtensionAsync(long controlSequence, long millis, CancellationToken ct);

    /// <summary>
    /// Closes every extension hold when the session ends by releasing it as a refund: a hold is only a guard on the balance, and the charge for
    /// the extra turns is the step's own metered total, so a release never charges.
    /// </summary>
    Task ReleaseExtensionHoldsAsync(CancellationToken ct);
}

/// <summary>
/// The extensions a session applied, kept in the turn record as <c>sequence:millis</c> pairs (not reservation ids: a hold from before a restart is
/// already released, so a Resume re-takes each one at its amount and counts only the ones the gate gives).
/// </summary>
public static class TeamExtensionEntries
{
    public static string Format(IEnumerable<(long Sequence, long Millis)> entries) =>
        string.Join(',', entries.Select(e => FormattableString.Invariant($"{e.Sequence}:{e.Millis}")));

    public static IReadOnlyList<(long Sequence, long Millis)> Parse(string? text)
    {
        List<(long, long)> result = [];
        foreach (string part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] pair = part.Split(':');
            if (pair.Length == 2 && long.TryParse(pair[0], out long seq) && long.TryParse(pair[1], out long ms) && ms >= 0)
                result.Add((seq, ms));
        }

        return result;
    }
}
