namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// One committed turn of a team session (table <c>team_turn_records</c>, engine-owned, expand-only). A Resume replays these rows in
/// <see cref="Sequence"/> order to rebuild the scheduler state and the board, so no turn runs twice. Deliberately no foreign keys, like
/// <see cref="DecisionObservation"/>: rows are keyed by the denormalized execution and step ids.
/// </summary>
public class TeamTurnRecordEntity
{
    public Guid Id { get; set; }
    public Guid ExecutionId { get; set; }
    public Guid? OrganizationId { get; set; }

    /// <summary>The StepOrder of the Team step the session belongs to.</summary>
    public int TeamStepOrder { get; set; }

    /// <summary>The turn's position in the session, from 1.</summary>
    public int Sequence { get; set; }

    /// <summary>The StepOrder of the member that took the turn.</summary>
    public int MemberStepOrder { get; set; }

    /// <summary>open, work, review, refine or close.</summary>
    public string Kind { get; set; } = "";

    public long SpentMillis { get; set; }
    public long Revision { get; set; }
    public int? Score { get; set; }
    public bool FactsFailed { get; set; }
    /// <summary>The lead's declaration was accepted by the done rule on this turn (a refused one is not recorded as a close).</summary>
    public bool LeadDeclared { get; set; }

    /// <summary>The turn's cost could not be measured: a Resume fails closed on it.</summary>
    public bool Unmeasured { get; set; }

    /// <summary>Asks used by the session up to and including this turn.</summary>
    public int Asks { get; set; }

    /// <summary>The last customer message (direction or answer) the session had read after this turn: a Resume never replays one.</summary>
    public long MessageCursor { get; set; }

    /// <summary>The last control row (pause, finish, extend) the session had applied after this turn.</summary>
    public long ControlCursor { get; set; }

    /// <summary>The credit ceiling accepted extensions have added so far (millicredits).</summary>
    public long ExtensionMillis { get; set; }

    /// <summary>The extension holds taken so far as control-sequence:millis pairs, comma separated (a Resume re-takes each through the gate).</summary>
    public string ExtensionHolds { get; set; } = "";

    /// <summary>How many extensions have been applied (each adds turns).</summary>
    public int Extensions { get; set; }

    /// <summary>The step-result id the turn's timeline batches were written under (what a restore supersedes).</summary>
    public Guid TurnId { get; set; }

    /// <summary>The board after the turn (jsonb).</summary>
    public string BoardJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }
}
