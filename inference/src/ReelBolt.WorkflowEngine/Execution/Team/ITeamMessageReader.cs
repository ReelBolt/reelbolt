using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Execution.Team;

/// <summary>A customer direction or answer, as the team's scheduler reads it. <see cref="Text"/> is UNTRUSTED: it reaches an agent only fenced, in a typed field, never as an instruction of the system.</summary>
public sealed record TeamMessageView(long Sequence, string Kind, string Text, string? AnchorItemId, long? AnchorRevision, Guid UserId, DateTime CreatedAt);

/// <summary>A deterministic control the customer pressed: <c>pause</c>, <c>finish</c> or <c>extend</c> (with the accepted figure in credit millis).</summary>
public sealed record TeamControlView(long Sequence, string Control, long? ExtensionMillis, Guid UserId, DateTime CreatedAt);

/// <summary>
/// The engine's read side of the customer in the room (docs/design/shared-project-engine.md "The customer in the room"): a read-only
/// view of the API-owned <c>team_messages</c> table. Every read filters on organization, project AND execution, and returns rows
/// after a sequence number in order, so a resumed run neither loses nor repeats one. Messages and controls are separate methods:
/// a control is never returned as a direction. Nothing calls this yet; the team scheduler (S17) reads it at each turn boundary.
/// </summary>
public interface ITeamMessageReader
{
    /// <summary>Directions and answers with a sequence above <paramref name="afterSequence"/>, oldest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<TeamMessageView>> ReadMessagesAsync(
        Guid organizationId, Guid projectId, Guid executionId, long afterSequence, int max, CancellationToken ct);

    /// <summary>Controls with a sequence above <paramref name="afterSequence"/>, oldest first, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<TeamControlView>> ReadControlsAsync(
        Guid organizationId, Guid projectId, Guid executionId, long afterSequence, int max, CancellationToken ct);
}

public sealed class TeamMessageReader(IDbContextFactory<WorkflowEngineDbContext> dbFactory) : ITeamMessageReader
{
    public async Task<IReadOnlyList<TeamMessageView>> ReadMessagesAsync(
        Guid organizationId, Guid projectId, Guid executionId, long afterSequence, int max, CancellationToken ct)
    {
        await using WorkflowEngineDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.TeamMessages.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.ProjectId == projectId && m.ExecutionId == executionId
                && m.Sequence > afterSequence && m.Kind != TeamMessage.ControlKind)
            .OrderBy(m => m.Sequence)
            .Take(Math.Clamp(max, 1, 200))
            .Select(m => new TeamMessageView(m.Sequence, m.Kind, m.Text, m.AnchorItemId, m.AnchorRevision, m.UserId, m.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<TeamControlView>> ReadControlsAsync(
        Guid organizationId, Guid projectId, Guid executionId, long afterSequence, int max, CancellationToken ct)
    {
        await using WorkflowEngineDbContext db = await dbFactory.CreateDbContextAsync(ct);
        return await db.TeamMessages.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && m.ProjectId == projectId && m.ExecutionId == executionId
                && m.Sequence > afterSequence && m.Kind == TeamMessage.ControlKind)
            .OrderBy(m => m.Sequence)
            .Take(Math.Clamp(max, 1, 200))
            .Select(m => new TeamControlView(m.Sequence, m.Text, m.ExtensionMillis, m.UserId, m.CreatedAt))
            .ToListAsync(ct);
    }
}
