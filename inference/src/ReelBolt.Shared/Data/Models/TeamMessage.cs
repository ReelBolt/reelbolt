namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// One thing the customer said to a running team, or one deterministic control they pressed (docs/design/shared-project-engine.md
/// "The customer in the room"). API-owned table <c>team_messages</c> (migration <c>AddTeamMessages</c>); the engine reads it
/// through the turn-boundary seam, filtering on org, project AND execution, and consumes rows by <see cref="Sequence"/>.
///
/// <para>
/// Untrusted text: <see cref="Text"/> is request-level intent for the lead, never tool authority. It is sanitized, length-capped
/// and moderated before it is stored and reaches an agent only fenced, in a typed field. No tenant query filter: a project child
/// reached only through the project-authorized team routes (<c>TenantBoundaryInventoryTests</c>); <see cref="OrganizationId"/>
/// is denormalized for the engine's three-way filter, never a guard. No FK to <c>workflow_executions</c> (engine-owned).
/// </para>
/// </summary>
public class TeamMessage
{
    public const string DirectionKind = "direction";
    public const string AnswerKind = "answer";
    /// <summary>A deterministic control (pause, finish, extend). Not a message; it shares the channel so order is kept.</summary>
    public const string ControlKind = "control";

    public const string PendingStatus = "pending";
    public const string ConsumedStatus = "consumed";

    public const string PauseControl = "pause";
    public const string FinishControl = "finish";
    public const string ExtendControl = "extend";

    public const int MaxTextLength = 2000;

    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid ExecutionId { get; set; }
    /// <summary>Per-execution order, from 1; unique with <see cref="ExecutionId"/>. The engine consumes by it.</summary>
    public long Sequence { get; set; }
    /// <summary><c>direction</c>, <c>answer</c> or <c>control</c>.</summary>
    public string Kind { get; set; } = DirectionKind;
    /// <summary>The sanitized text; for a control, its name (<c>pause</c>, <c>finish</c>, <c>extend</c>).</summary>
    public string Text { get; set; } = string.Empty;
    /// <summary>The timeline item the customer pointed at (an offered id, never a time); null = unanchored.</summary>
    public string? AnchorItemId { get; set; }
    /// <summary>The timeline revision the page showed when the anchor was built.</summary>
    public long? AnchorRevision { get; set; }
    /// <summary>For an <c>extend</c> control: the accepted extension in credit millis (null when billing is off).</summary>
    public long? ExtensionMillis { get; set; }
    /// <summary><c>pending</c> until the scheduler reads it at a turn boundary, then <c>consumed</c>.</summary>
    public string Status { get; set; } = PendingStatus;
    public Guid UserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ConsumedAt { get; set; }
}
