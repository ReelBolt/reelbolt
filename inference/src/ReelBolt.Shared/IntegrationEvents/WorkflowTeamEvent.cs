namespace ReelBolt.Shared.IntegrationEvents;

/// <summary>What a team event shows the customer.</summary>
public enum WorkflowTeamEventKind { Turn, Board, Note, DirectionAck, Question, Preview }

/// <summary>The wire words of <see cref="WorkflowTeamEventKind"/>, the closed set the Go relay accepts.</summary>
public static class WorkflowTeamEventKinds
{
    public static string Wire(WorkflowTeamEventKind kind) => kind switch
    {
        WorkflowTeamEventKind.Turn => "turn",
        WorkflowTeamEventKind.Board => "board",
        WorkflowTeamEventKind.Note => "note",
        WorkflowTeamEventKind.DirectionAck => "directionAck",
        WorkflowTeamEventKind.Question => "question",
        WorkflowTeamEventKind.Preview => "preview",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown team event kind.")
    };
}

/// <summary>
/// One line of a team session for the run page (docs/design/shared-project-engine.md "The customer in the room"), in the payload the
/// Go relay projects (api/services/rabbitmq_team_event.go). Keyed by the execution and the session <see cref="Sequence"/>; carries no
/// StepOrder. <see cref="Author"/> and <see cref="Text"/> may name seats and offered ids as aliases; <see cref="Names"/> maps each alias
/// to a display name so the relay replaces them and never sends an id to the browser. <see cref="Kind"/> is a wire word from
/// <see cref="WorkflowTeamEventKinds"/>. Published only. <c>WorkflowStepChatTurn</c> stays for EditRoom.
/// </summary>
public sealed record WorkflowTeamEvent(
    Guid ExecutionId, long Sequence, string Kind, string Author, string Text, string? Title, bool FromCustomer,
    IReadOnlyDictionary<string, string> Names, DateTime OccurredAt);
