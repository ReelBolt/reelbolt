using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>The result of trying to decide (accept or reject) a pending change set.</summary>
public enum EditChangeSetDecision
{
    /// <summary>This caller decided it.</summary>
    Decided,

    /// <summary>No such change set for this project, timeline and caller (one indistinguishable answer).</summary>
    NotFound,

    /// <summary>It exists but is no longer pending (decided elsewhere, expired, failed or still running).</summary>
    NotPending
}

/// <summary>
/// The persisted side of a staged proposal (<see cref="EditTimelineChangeSet"/>). Every query here matches the project,
/// the timeline and the caller, so a foreign id is a plain not-found. State changes are single conditional updates
/// ("only from this status"), so two API replicas can never both claim the same transition.
/// </summary>
public static class EditChangeSets
{
    /// <summary>This API process; stored on a running row so another replica can tell a live job from an orphan.</summary>
    public static readonly string InstanceId = Guid.NewGuid().ToString("N");

    /// <summary>The most pending change sets one list call returns.</summary>
    public const int MaxListed = 50;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Records a background job the moment it starts (state Running, id = the job id).</summary>
    public static async Task StartAsync(
        InferenceApiDbContext db, Guid id, Guid projectId, Guid timelineId, Guid userId, Guid organizationId, string agent, int baseRevision,
        DateTime nowUtc, DateTime deadlineUtc, string? launchJson, CancellationToken ct)
    {
        db.EditTimelineChangeSets.Add(new EditTimelineChangeSet
        {
            Id = id,
            ProjectId = projectId,
            TimelineId = timelineId,
            UserId = userId,
            OrganizationId = organizationId,
            LaunchJson = launchJson,
            Agent = agent.Length > 16 ? agent[..16] : agent,
            BaseRevision = baseRevision,
            Status = EditChangeSetStatus.Running,
            OwnerInstance = InstanceId,
            DeadlineAt = deadlineUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The wall clock a job gets before its worker is presumed lost: its own timeout plus the abandon window plus a grace.</summary>
    public static DateTime DeadlineFor(DateTime nowUtc, EditProposalOptions o, double jobSeconds) =>
        nowUtc.AddSeconds(jobSeconds + o.AbandonAfterSeconds + o.ChangeSetOrphanGraceSeconds);

    /// <summary>Whether a Running row is still alive: its own deadline, else (legacy rows) the default window from its last touch.</summary>
    public static bool IsAlive(EditTimelineChangeSet c, DateTime nowUtc, double defaultStaleSeconds) =>
        c.DeadlineAt is { } d ? d > nowUtc : c.UpdatedAt > nowUtc.AddSeconds(-defaultStaleSeconds);

    /// <summary>Background jobs of this user still running on OTHER replicas (rows past their own deadline are orphans, not running).</summary>
    public static Task<int> CountRunningElsewhereAsync(InferenceApiDbContext db, Guid userId, DateTime nowUtc, double staleSeconds, CancellationToken ct)
    {
        DateTime freshAfter = nowUtc.AddSeconds(-staleSeconds);
        // Across organizations: a user's running limit is theirs, whichever workspace the job belongs to (the Tenant filter would hide the others).
        return db.EditTimelineChangeSets.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(c => c.UserId == userId && c.Status == EditChangeSetStatus.Running && c.OwnerInstance != InstanceId
                && (c.DeadlineAt != null ? c.DeadlineAt > nowUtc : c.UpdatedAt > freshAfter), ct);
    }

    /// <summary>
    /// Any replica answering a poll for this job says so in the database; the owner decides abandonment from this, so non-sticky routing
    /// (polls answered elsewhere) cannot make a job that is being waited for look abandoned.
    /// </summary>
    public static async Task TouchPolledAsync(InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid id, DateTime nowUtc, CancellationToken ct)
    {
        System.Linq.Expressions.Expression<Func<EditTimelineChangeSet, bool>> mine =
            c => c.Id == id && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId && c.Status == EditChangeSetStatus.Running;
        if (db.Database.IsRelational())
        {
            await db.EditTimelineChangeSets.Where(mine).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastPolledAt, nowUtc), ct);
            return;
        }

        EditTimelineChangeSet? row = await db.EditTimelineChangeSets.Where(mine).FirstOrDefaultAsync(ct);
        if (row is null) return;
        row.LastPolledAt = nowUtc;
        await db.SaveChangesAsync(ct);
        db.Entry(row).State = EntityState.Detached;
    }

    /// <summary>By id alone: only for the owner's own closure, never reachable from a request.</summary>
    public static Task<EditTimelineChangeSet?> FindByIdAsync(InferenceApiDbContext db, Guid id, CancellationToken ct) =>
        db.EditTimelineChangeSets.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

    public static Task<EditTimelineChangeSet?> FindAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid id, CancellationToken ct) =>
        db.EditTimelineChangeSets.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId, ct);

    /// <summary>The caller's pending, unexpired change sets on one timeline, newest first.</summary>
    public static Task<List<EditTimelineChangeSet>> ListPendingAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, DateTime nowUtc, CancellationToken ct) =>
        db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId
                && c.Status == EditChangeSetStatus.Pending && (c.ExpiresAt == null || c.ExpiresAt > nowUtc))
            .OrderByDescending(c => c.CreatedAt)
            .Take(MaxListed)
            // Not the launch placements (up to 512 KB each): the list is refetched often; Review reads the one set it opens.
            .Select(c => new EditTimelineChangeSet
            {
                Id = c.Id,
                ProjectId = c.ProjectId,
                TimelineId = c.TimelineId,
                UserId = c.UserId,
                OrganizationId = c.OrganizationId,
                Agent = c.Agent,
                BaseRevision = c.BaseRevision,
                Status = c.Status,
                OutcomeStatus = c.OutcomeStatus,
                OutcomeJson = c.OutcomeJson,
                CreatedAt = c.CreatedAt,
                UpdatedAt = c.UpdatedAt,
                ExpiresAt = c.ExpiresAt
            })
            .ToListAsync(ct);

    /// <summary>
    /// Stores the delivered outcome of a running change set: a 200 becomes Pending (with its expiry), anything else Failed.
    /// Only a Running row moves, so a re-read of the same answer changes nothing.
    /// </summary>
    public static async Task RecordOutcomeAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid id, int status, object body,
        DateTime nowUtc, TimeSpan pendingFor, JsonSerializerOptions? json, CancellationToken ct)
    {
        string bodyJson = JsonSerializer.Serialize(body, json ?? Web);
        EditChangeSetStatus next = status == StatusCodes.Status200OK ? EditChangeSetStatus.Pending : EditChangeSetStatus.Failed;
        DateTime? expires = next == EditChangeSetStatus.Pending ? nowUtc + pendingFor : null;
        await TransitionAsync(
            db, c => c.Id == id && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId
                && (c.Status == EditChangeSetStatus.Running || c.Status == EditChangeSetStatus.Finished),
            next, nowUtc, expires, decided: false, status, bodyJson, ct);
    }

    /// <summary>
    /// A helper finished and its answer carries a pending charge: store the outcome and what to settle, so any replica can deliver it
    /// (and settle once) on first read, and the sweep can release it when nobody does. Only a Running row moves.
    /// </summary>
    public static Task<bool> RecordFinishedAsync(
        InferenceApiDbContext db, Guid id, int status, object body, string? settlementJson, DateTime nowUtc, JsonSerializerOptions? json, CancellationToken ct) =>
        TransitionAsync(
            db, c => c.Id == id && c.Status == EditChangeSetStatus.Running,
            EditChangeSetStatus.Finished, nowUtc, null, false, status, JsonSerializer.Serialize(body, json ?? Web), ct, settlementJson);

    /// <summary>
    /// The first read of a finished, unread answer: exactly one caller (across replicas) wins the move to Pending (a 200) or Failed
    /// and must settle <see cref="EditTimelineChangeSet.SettlementJson"/>. Losers just read the stored outcome.
    /// </summary>
    public static Task<bool> ClaimFinishedAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid id, int outcomeStatus, DateTime nowUtc, TimeSpan pendingFor, CancellationToken ct)
    {
        EditChangeSetStatus next = outcomeStatus == StatusCodes.Status200OK ? EditChangeSetStatus.Pending : EditChangeSetStatus.Failed;
        return TransitionAsync(
            db, c => c.Id == id && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId && c.Status == EditChangeSetStatus.Finished,
            next, nowUtc, next == EditChangeSetStatus.Pending ? nowUtc + pendingFor : null, false, null, null, ct);
    }

    /// <summary>Finished answers nobody read within <paramref name="abandonSeconds"/>: claimed one by one (to Expired); the caller releases each hold.</summary>
    public static async Task<List<EditTimelineChangeSet>> ClaimAbandonedFinishedAsync(
        InferenceApiDbContext db, DateTime nowUtc, double abandonSeconds, int max, CancellationToken ct)
    {
        DateTime before = nowUtc.AddSeconds(-abandonSeconds);
        List<EditTimelineChangeSet> candidates = await db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.Status == EditChangeSetStatus.Finished && c.UpdatedAt < before)
            .OrderBy(c => c.UpdatedAt).Take(max).ToListAsync(ct);
        List<EditTimelineChangeSet> won = [];
        foreach (EditTimelineChangeSet c in candidates)
        {
            if (await TransitionAsync(db, x => x.Id == c.Id && x.Status == EditChangeSetStatus.Finished, EditChangeSetStatus.Expired, nowUtc, null, false, null, null, ct))
                won.Add(c);
        }

        return won;
    }

    /// <summary>A running row whose answer was released unread: nothing was charged, nothing is kept.</summary>
    public static Task<bool> ExpireRunningAsync(InferenceApiDbContext db, Guid id, DateTime nowUtc, CancellationToken ct) =>
        TransitionAsync(db, c => c.Id == id && (c.Status == EditChangeSetStatus.Running || c.Status == EditChangeSetStatus.Finished), EditChangeSetStatus.Expired, nowUtc, null, false, null, null, ct);

    /// <summary>
    /// Called INSIDE the document write's transaction: marks the change set accepted only when the write committed on the set's own base
    /// revision (the revision before the write equals <paramref name="baseRevision"/> and the set's base, so the result is base + 1). A set
    /// not pending, expired, someone else's or based on another revision is left alone and the write goes on. When
    /// <paramref name="expectedUpdatedAt"/> is given the set must still be the snapshot the caller read: a set another writer staged into
    /// since then is not accepted.
    /// </summary>
    public static Task<bool> AcceptOnCommitAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid changeSetId, int baseRevision, DateTime nowUtc, CancellationToken ct,
        DateTime? expectedUpdatedAt = null) =>
        TransitionAsync(
            db,
            c => c.Id == changeSetId && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId
                && c.Status == EditChangeSetStatus.Pending && c.BaseRevision == baseRevision && (c.ExpiresAt == null || c.ExpiresAt > nowUtc)
                && (expectedUpdatedAt == null || c.UpdatedAt == expectedUpdatedAt.Value),
            EditChangeSetStatus.Accepted, nowUtc, null, decided: true, null, null, ct);

    /// <summary>Accepts (the client applied it) or rejects a pending change set, exactly once across replicas. A snapshot the caller read may be named so a set staged into since then is left alone.</summary>
    public static async Task<EditChangeSetDecision> DecideAsync(
        InferenceApiDbContext db, Guid projectId, Guid timelineId, Guid userId, Guid id, bool accept, DateTime nowUtc, CancellationToken ct,
        DateTime? expectedUpdatedAt = null)
    {
        bool won = await TransitionAsync(
            db,
            c => c.Id == id && c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId
                && c.Status == EditChangeSetStatus.Pending && (c.ExpiresAt == null || c.ExpiresAt > nowUtc)
                && (expectedUpdatedAt == null || c.UpdatedAt == expectedUpdatedAt.Value),
            accept ? EditChangeSetStatus.Accepted : EditChangeSetStatus.Rejected, nowUtc, null, decided: true, null, null, ct);
        if (won) return EditChangeSetDecision.Decided;
        return await FindAsync(db, projectId, timelineId, userId, id, ct) is null ? EditChangeSetDecision.NotFound : EditChangeSetDecision.NotPending;
    }

    /// <summary>
    /// One sweep: pending change sets past their expiry and running ones whose worker is gone become Expired; settled rows
    /// older than the retention are deleted. Returns how many rows changed. Idempotent, safe on several replicas.
    /// </summary>
    public static async Task<int> SweepAsync(InferenceApiDbContext db, EditProposalOptions options, DateTime nowUtc, CancellationToken ct)
    {
        int changed = 0;
        DateTime orphanBefore = nowUtc - TimeSpan.FromSeconds(options.TimeoutSeconds + options.AbandonAfterSeconds + options.ChangeSetOrphanGraceSeconds);
        DateTime deleteBefore = nowUtc - TimeSpan.FromDays(options.ChangeSetRetentionDays);

        async Task<int> Expire(System.Linq.Expressions.Expression<Func<EditTimelineChangeSet, bool>> where)
        {
            if (db.Database.IsRelational())
            {
                return await db.EditTimelineChangeSets.Where(where)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.Status, EditChangeSetStatus.Expired)
                        .SetProperty(c => c.UpdatedAt, nowUtc), ct);
            }

            List<EditTimelineChangeSet> rows = await db.EditTimelineChangeSets.Where(where).ToListAsync(ct);
            foreach (EditTimelineChangeSet r in rows)
            {
                r.Status = EditChangeSetStatus.Expired;
                r.UpdatedAt = nowUtc;
            }

            await db.SaveChangesAsync(ct);
            return rows.Count;
        }

        changed += await Expire(c => c.Status == EditChangeSetStatus.Pending && c.ExpiresAt != null && c.ExpiresAt <= nowUtc);
        changed += await Expire(c => c.Status == EditChangeSetStatus.Running
            && (c.DeadlineAt != null ? c.DeadlineAt <= nowUtc : c.UpdatedAt < orphanBefore));

        System.Linq.Expressions.Expression<Func<EditTimelineChangeSet, bool>> settled =
            c => c.Status != EditChangeSetStatus.Pending && c.Status != EditChangeSetStatus.Running && c.UpdatedAt < deleteBefore;
        if (db.Database.IsRelational())
        {
            changed += await db.EditTimelineChangeSets.Where(settled).ExecuteDeleteAsync(ct);
        }
        else
        {
            List<EditTimelineChangeSet> gone = await db.EditTimelineChangeSets.Where(settled).ToListAsync(ct);
            db.EditTimelineChangeSets.RemoveRange(gone);
            await db.SaveChangesAsync(ct);
            changed += gone.Count;
        }

        return changed;
    }

    // One conditional update: relational stores run it as a single UPDATE ... WHERE (the claim); a store that cannot
    // (the in-memory test provider) loads the row, checks the same predicate and saves.
    private static async Task<bool> TransitionAsync(
        InferenceApiDbContext db, System.Linq.Expressions.Expression<Func<EditTimelineChangeSet, bool>> where, EditChangeSetStatus next,
        DateTime nowUtc, DateTime? expiresAt, bool decided, int? outcomeStatus, string? outcomeJson, CancellationToken ct, string? settlementJson = null)
    {
        if (db.Database.IsRelational())
        {
            int rows = await db.EditTimelineChangeSets.Where(where).ExecuteUpdateAsync(s =>
            {
                s.SetProperty(c => c.Status, next).SetProperty(c => c.UpdatedAt, nowUtc);
                if (expiresAt is { } expiry) s.SetProperty(c => c.ExpiresAt, expiry);
                if (decided) s.SetProperty(c => c.DecidedAt, nowUtc);
                if (outcomeStatus is { } os) s.SetProperty(c => c.OutcomeStatus, os);
                if (outcomeJson is not null) s.SetProperty(c => c.OutcomeJson, outcomeJson);
                if (settlementJson is not null) s.SetProperty(c => c.SettlementJson, settlementJson);
            }, ct);
            return rows == 1;
        }

        EditTimelineChangeSet? row = await db.EditTimelineChangeSets.Where(where).FirstOrDefaultAsync(ct);
        if (row is null) return false;
        row.Status = next;
        row.UpdatedAt = nowUtc;
        if (expiresAt is not null) row.ExpiresAt = expiresAt;
        if (decided) row.DecidedAt = nowUtc;
        if (outcomeStatus is not null) row.OutcomeStatus = outcomeStatus;
        if (outcomeJson is not null) row.OutcomeJson = outcomeJson;
        if (settlementJson is not null) row.SettlementJson = settlementJson;
        await db.SaveChangesAsync(ct);
        db.Entry(row).State = EntityState.Detached;
        return true;
    }
}
