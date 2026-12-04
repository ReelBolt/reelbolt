using MassTransit;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// Publishes <see cref="WorkflowTeamEvent"/>s for a room run as a team, through the same publisher S17's team step uses. Best effort:
/// a publish failure never touches the room. The relay shows names, never ids, so every role (the director and every seat, each
/// alias included) maps to its display name, and the text is scrubbed of the room's short offered ids and GUIDs exactly as S17's
/// producer does, because the Go relay's own pattern only strips GUIDs and long hex.
/// </summary>
public sealed class RoomTeamEventPublisher(IServiceProvider services, ILogger<RoomTeamEventPublisher>? logger = null)
{
    public async Task PublishAsync(
        Guid executionId, long sequence, WorkflowTeamEventKind kind, string author, string text,
        IReadOnlyDictionary<string, string> names, CancellationToken ct)
    {
        try
        {
            IBus? bus = services.GetService<IBus>();
            if (bus is null)
                return;
            string clean = TeamTurnRunnerFactory.NamelessIds(text, names);
            await bus.Publish(
                new WorkflowTeamEvent(executionId, sequence, WorkflowTeamEventKinds.Wire(kind), author, clean, null, false, names, DateTime.UtcNow), ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && ex is not OperationCanceledException)
        {
            logger?.LogDebug(ex, "Room team event publish failed (best effort)");
        }
    }
}
