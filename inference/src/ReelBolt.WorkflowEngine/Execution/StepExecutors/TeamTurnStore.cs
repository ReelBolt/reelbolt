using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows.Team;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>The committed turn records of one team session.</summary>
public interface ITeamTurnStore
{
    Task<IReadOnlyList<TeamTurnRecord>> ListAsync(Guid executionId, int teamStepOrder, CancellationToken ct);

    /// <summary>Writes the "started" marker of turn <paramref name="turnNumber"/> before its seat runs (lease-checked); a crash mid-turn leaves it.</summary>
    Task<bool> MarkStartedAsync(Guid executionId, Guid? organizationId, int teamStepOrder, int turnNumber, int seatStepOrder, Guid turnId, CancellationToken ct);

    /// <summary>The seat of a turn that started and never committed, or null: a Resume counts that seat's worst case as spent.</summary>
    Task<(int Seat, Guid TurnId)?> PendingStartedAsync(Guid executionId, int teamStepOrder, int turnNumber, CancellationToken ct);

    /// <summary>
    /// Appends the record at <paramref name="sequence"/> (1-based, the turn's position). Written in one transaction with a check that this
    /// instance still holds the run's lease: a run handed over meanwhile writes nothing (false). A record already stored at that
    /// sequence (a replayed commit) is left as it is and counts as written.
    /// </summary>
    Task<bool> AppendAsync(Guid executionId, Guid? organizationId, int teamStepOrder, int sequence, TeamTurnRecord record, CancellationToken ct);
}

/// <summary>EF store over <c>team_turn_records</c>; the unique (execution, step, sequence) index is what keeps two writers from both appending.</summary>
public sealed class EfTeamTurnStore(IServiceScopeFactory scopes, ExecutionLeaseService? leases = null) : ITeamTurnStore
{
    public async Task<IReadOnlyList<TeamTurnRecord>> ListAsync(Guid executionId, int teamStepOrder, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        List<TeamTurnRecordEntity> rows = await db.TeamTurnRecords.AsNoTracking()
            .Where(r => r.ExecutionId == executionId && r.TeamStepOrder == teamStepOrder && r.Sequence > 0)
            .OrderBy(r => r.Sequence).ToListAsync(ct);
        return [.. rows.Select(r => new TeamTurnRecord(
            r.MemberStepOrder, Enum.TryParse(r.Kind, true, out TeamTurnKind k) ? k : TeamTurnKind.Work, r.SpentMillis, r.Revision,
            r.Score, r.FactsFailed, r.BoardJson, r.LeadDeclared, r.Unmeasured, r.Asks, r.TurnId,
            r.MessageCursor, r.ControlCursor, r.ExtensionMillis, r.Extensions, r.ExtensionHolds))];
    }

    // A started marker is a row at sequence -turnNumber (kind "started"): unique like any record, and never listed as a committed turn.
    public async Task<bool> MarkStartedAsync(Guid executionId, Guid? organizationId, int teamStepOrder, int turnNumber, int seatStepOrder, Guid turnId, CancellationToken ct)
    {
        // The marker carries the turn's batch id, so a restore can supersede what a crashed turn wrote even though no record names it. A resumed
        // run re-marks the same turn number under its own new batch id: the marker is rewritten, never refused.
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx =
            db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await HoldLeaseAsync(db, executionId, ct))
            return false;
        TeamTurnRecordEntity? existing = await db.TeamTurnRecords.FirstOrDefaultAsync(
            r => r.ExecutionId == executionId && r.TeamStepOrder == teamStepOrder && r.Sequence == -turnNumber, ct);
        if (existing is null)
        {
            db.TeamTurnRecords.Add(new TeamTurnRecordEntity
            {
                Id = Guid.NewGuid(),
                ExecutionId = executionId,
                OrganizationId = organizationId,
                TeamStepOrder = teamStepOrder,
                Sequence = -turnNumber,
                MemberStepOrder = seatStepOrder,
                Kind = "started",
                TurnId = turnId,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.MemberStepOrder = seatStepOrder;
            existing.TurnId = turnId;
            existing.CreatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return true;
    }

    public async Task<(int Seat, Guid TurnId)?> PendingStartedAsync(Guid executionId, int teamStepOrder, int turnNumber, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        bool committed = await db.TeamTurnRecords.AsNoTracking().AnyAsync(
            r => r.ExecutionId == executionId && r.TeamStepOrder == teamStepOrder && r.Sequence == turnNumber, ct);
        if (committed)
            return null;
        var row = await db.TeamTurnRecords.AsNoTracking()
            .Where(r => r.ExecutionId == executionId && r.TeamStepOrder == teamStepOrder && r.Sequence == -turnNumber)
            .Select(r => new { r.MemberStepOrder, r.TurnId }).FirstOrDefaultAsync(ct);
        return row is null ? null : (row.MemberStepOrder, row.TurnId);
    }

    public async Task<bool> AppendAsync(
        Guid executionId, Guid? organizationId, int teamStepOrder, int sequence, TeamTurnRecord record, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx =
            db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await HoldLeaseAsync(db, executionId, ct))
            return false;
        db.TeamTurnRecords.Add(new TeamTurnRecordEntity
        {
            Id = Guid.NewGuid(),
            ExecutionId = executionId,
            OrganizationId = organizationId,
            TeamStepOrder = teamStepOrder,
            Sequence = sequence,
            MemberStepOrder = record.StepOrder,
            Kind = record.Kind.ToString().ToLowerInvariant(),
            SpentMillis = record.SpentMillis,
            Revision = record.Revision,
            Score = record.Score,
            FactsFailed = record.FactsFailed,
            LeadDeclared = record.LeadDeclared,
            Unmeasured = record.Unmeasured,
            Asks = record.Asks,
            TurnId = record.TurnId,
            MessageCursor = record.MessageCursor,
            ControlCursor = record.ControlCursor,
            ExtensionMillis = record.ExtensionMillis,
            Extensions = record.Extensions,
            ExtensionHolds = record.ExtensionHolds,
            BoardJson = record.BoardJson,
            CreatedAt = DateTimeOffset.UtcNow
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The unique index refused a second writer of the same turn: the stored record stands (the new context reads it back).
            using IServiceScope check = scopes.CreateScope();
            WorkflowEngineDbContext reader = check.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            if (await reader.TeamTurnRecords.AsNoTracking().AnyAsync(
                    r => r.ExecutionId == executionId && r.TeamStepOrder == teamStepOrder && r.Sequence == sequence, CancellationToken.None))
                return true;
            throw;
        }

        if (tx is not null)
            await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// The lease check, inside the write's own transaction (as the run timeline's commit does): a conditional UPDATE of the lease row for a
    /// run this instance holds. No lease service, or a lost lease, means no write.
    /// </summary>
    private async Task<bool> HoldLeaseAsync(WorkflowEngineDbContext db, Guid executionId, CancellationToken ct)
    {
        if (leases is null || leases.IsLost(executionId))
            return false;
        DateTime now = DateTime.UtcNow;
        DateTime expires = now + leases.Options.LeaseDuration;
        string owner = leases.InstanceId;
        if (db.Database.IsRelational())
        {
            return await db.WorkflowExecutions
                .Where(e => e.Id == executionId && e.LeaseOwner == owner)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.LeaseExpiresAt, expires).SetProperty(e => e.HeartbeatAt, now), ct) > 0;
        }

        WorkflowExecution? row = await db.WorkflowExecutions.FirstOrDefaultAsync(e => e.Id == executionId && e.LeaseOwner == owner, ct);
        if (row is null)
            return false;
        row.LeaseExpiresAt = expires;
        row.HeartbeatAt = now;
        return true;
    }
}
