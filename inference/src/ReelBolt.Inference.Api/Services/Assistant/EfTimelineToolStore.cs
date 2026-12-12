using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Engine.Agentic;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.EditTimelines;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The hosted <see cref="ITimelineToolStore"/>: EF over the change-set table, reusing the conditional primitives of
/// <see cref="EditChangeSets"/> and the document write of <see cref="EditTimelineCommit"/> rather than forking their SQL.
/// </summary>
public sealed class EfTimelineToolStore(
    InferenceApiDbContext db,
    ReelBolt.Inference.Api.Services.Storage.IFileStorageService? storage,
    ILogger logger,
    IOptionsMonitor<EditingRetentionOptions>? retention = null) : ITimelineToolStore
{
    private static readonly JsonSerializerOptions StagedJson = TimelineStagedSet.StagedJson;

    private sealed class ChangeSetNotAcceptedException(Guid changeSetId)
        : Exception($"Change set {changeSetId} was not accepted in the document write's transaction.");

    public async Task<TimelineToolDocument?> FindTimelineAsync(Guid projectId, Guid? timelineId, CancellationToken ct)
    {
        IQueryable<EditTimelineEntity> query = db.EditTimelines.AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.DeletedAt == null);
        var row = timelineId is { } id
            ? await query.Where(t => t.Id == id).Select(t => new { t.Id, t.Revision, t.DocumentJson }).FirstOrDefaultAsync(ct)
            : await query.OrderByDescending(t => t.UpdatedAt).Select(t => new { t.Id, t.Revision, t.DocumentJson }).FirstOrDefaultAsync(ct);
        return row is null ? null : new TimelineToolDocument(row.Id, row.Revision, row.DocumentJson);
    }

    public Task<int?> ReadHeadRevisionAsync(Guid projectId, Guid timelineId, CancellationToken ct) =>
        EditTimelineCommit.ReadCurrentRevisionAsync(db, projectId, timelineId, ct);

    public async Task<TimelineToolChangeSet?> FindOpenChangeSetAsync(
        Guid projectId, Guid timelineId, Guid userId, string agent, DateTime now, CancellationToken ct)
    {
        EditTimelineChangeSet? row = await db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.ProjectId == projectId && c.TimelineId == timelineId && c.UserId == userId
                && c.Agent == agent && c.Status == EditChangeSetStatus.Pending && (c.ExpiresAt == null || c.ExpiresAt > now))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : ToRecord(row);
    }

    public async Task<TimelineToolChangeSet?> FindChangeSetAsync(
        Guid projectId, Guid timelineId, Guid userId, string agent, Guid changeSetId, CancellationToken ct)
    {
        EditTimelineChangeSet? row = await db.EditTimelineChangeSets.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == changeSetId && c.ProjectId == projectId && c.TimelineId == timelineId
                && c.UserId == userId && c.Agent == agent, ct);
        return row is null ? null : ToRecord(row);
    }

    public async Task<TimelineToolChangeSet?> FindChangeSetByIdAsync(Guid changeSetId, CancellationToken ct)
    {
        EditTimelineChangeSet? row = await EditChangeSets.FindByIdAsync(db, changeSetId, ct);
        return row is null ? null : ToRecord(row);
    }

    public async Task<bool> WriteWindowFullAsync(Guid userId, Guid projectId, string agent, DateTime now, CancellationToken ct)
    {
        DateTime windowStart = now.AddMinutes(-1);
        List<string?> recentRows = await db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.UserId == userId && c.ProjectId == projectId && c.Agent == agent && c.UpdatedAt > windowStart)
            .Select(c => c.OutcomeJson).ToListAsync(ct);
        return recentRows.Sum(j => TimelineStagedSet.WriteTimes(j).Count(t => t > windowStart)) >= McpTimelineSessions.WritesPerMinute;
    }

    public async Task<bool> TakeWriteSlotAsync(
        Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now, bool ledger, CancellationToken ct)
    {
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx = null;
        try
        {
            if (LocksWithAdvisory(db) && db.Database.CurrentTransaction is null)
            {
                tx = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey(userId, projectId)})", ct);
            }

            if (await WriteWindowFullAsync(userId, projectId, agent, now, ct))
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                return false;
            }

            if (ledger)
            {
                db.EditTimelineChangeSets.Add(WriteSlotRow(userId, projectId, organizationId, agent, now));
                await db.SaveChangesAsync(ct);
            }

            if (tx is not null) await tx.CommitAsync(ct);
            return true;
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync();
        }
    }

    public async Task<TimelineStageOutcome> StageAsync(TimelineStageRequest request, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx =
                db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
            if (tx is not null && LocksWithAdvisory(db))
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey(request.UserId, request.ProjectId)})", ct);

            if (request.CheckWriteWindow && await WriteWindowFullAsync(request.UserId, request.ProjectId, request.Agent, request.Now, ct))
            {
                if (tx is not null) await tx.RollbackAsync(ct);
                return TimelineStageOutcome.RateLimited;
            }

            if (request.Ledger)
            {
                db.EditTimelineChangeSets.Add(WriteSlotRow(request.UserId, request.ProjectId, request.OrganizationId, request.Agent, request.Now));
                await db.SaveChangesAsync(ct);
            }

            TimelineStageOutcome outcome = await WriteAsync(request, relational: true, ct);
            if (tx is not null)
            {
                if (outcome == TimelineStageOutcome.Staged) await tx.CommitAsync(ct);
                else await tx.RollbackAsync(ct);
            }

            return outcome;
        }

        if (request.CheckWriteWindow && await WriteWindowFullAsync(request.UserId, request.ProjectId, request.Agent, request.Now, ct))
            return TimelineStageOutcome.RateLimited;
        if (request.Ledger)
        {
            db.EditTimelineChangeSets.Add(WriteSlotRow(request.UserId, request.ProjectId, request.OrganizationId, request.Agent, request.Now));
            await db.SaveChangesAsync(ct);
        }

        return await WriteAsync(request, relational: false, ct);
    }

    private async Task<TimelineStageOutcome> WriteAsync(TimelineStageRequest request, bool relational, CancellationToken ct)
    {
        if (request.Open is { } open)
        {
            if (relational)
            {
                int changed = await db.EditTimelineChangeSets
                    .Where(c => c.Id == open.Id && c.Status == EditChangeSetStatus.Pending && c.UpdatedAt == open.UpdatedAt)
                    .ExecuteUpdateAsync(u =>
                    {
                        u.SetProperty(c => c.OutcomeStatus, StatusCodes.Status200OK)
                            .SetProperty(c => c.OutcomeJson, request.OutcomeJson)
                            .SetProperty(c => c.UpdatedAt, request.Now)
                            .SetProperty(c => c.ExpiresAt, request.Now.AddHours(24));
                        if (request.UpdateBaseRevision)
                            u.SetProperty(c => c.BaseRevision, request.BaseRevision);
                    }, ct);
                return changed == 1 ? TimelineStageOutcome.Staged : TimelineStageOutcome.Conflict;
            }

            DateTime? current = await db.EditTimelineChangeSets.AsNoTracking()
                .Where(c => c.Id == open.Id && c.Status == EditChangeSetStatus.Pending)
                .Select(c => (DateTime?)c.UpdatedAt).FirstOrDefaultAsync(ct);
            if (current != open.UpdatedAt)
                return TimelineStageOutcome.Conflict;
            EditTimelineChangeSet tracked = await db.EditTimelineChangeSets.FirstAsync(c => c.Id == open.Id, ct);
            tracked.OutcomeStatus = StatusCodes.Status200OK;
            tracked.OutcomeJson = request.OutcomeJson;
            if (request.UpdateBaseRevision)
                tracked.BaseRevision = request.BaseRevision;
            tracked.UpdatedAt = request.Now;
            tracked.ExpiresAt = request.Now.AddHours(24);
            await db.SaveChangesAsync(ct);
            return TimelineStageOutcome.Staged;
        }

        if (await db.EditTimelineChangeSets.AsNoTracking().AnyAsync(
                c => c.ProjectId == request.ProjectId && c.TimelineId == request.TimelineId && c.UserId == request.UserId
                    && c.Agent == request.Agent && c.Status == EditChangeSetStatus.Pending && c.ExpiresAt > request.Now, ct))
            return TimelineStageOutcome.Conflict;

        db.EditTimelineChangeSets.Add(new EditTimelineChangeSet
        {
            Id = request.ChangeSetId,
            ProjectId = request.ProjectId,
            TimelineId = request.TimelineId,
            UserId = request.UserId,
            OrganizationId = request.OrganizationId,
            Agent = request.Agent,
            ClientLabel = McpClientLabel.Sanitize(request.ClientLabel) ?? McpClientLabel.Fallback,
            BaseRevision = request.BaseRevision,
            OwnerInstance = EditChangeSets.InstanceId,
            CreatedAt = request.Now,
            Status = EditChangeSetStatus.Pending,
            OutcomeStatus = StatusCodes.Status200OK,
            OutcomeJson = request.OutcomeJson,
            UpdatedAt = request.Now,
            ExpiresAt = request.Now.AddHours(24)
        });
        await db.SaveChangesAsync(ct);
        return TimelineStageOutcome.Staged;
    }

    public async Task<TimelineDecideOutcome> DecideAsync(TimelineDecideRequest request, CancellationToken ct)
    {
        EditChangeSetDecision decision = await EditChangeSets.DecideAsync(
            db, request.ProjectId, request.TimelineId, request.UserId, request.ChangeSetId, request.Accept, request.Now, ct,
            request.ExpectedUpdatedAt);
        return decision switch
        {
            EditChangeSetDecision.Decided => TimelineDecideOutcome.Decided,
            EditChangeSetDecision.NotFound => TimelineDecideOutcome.NotFound,
            _ => TimelineDecideOutcome.NotPending
        };
    }

    public async Task<TimelineStoreCommitResult> CommitAsync(TimelineStoreCommitRequest request, CancellationToken ct)
    {
        EditTimelineEntity? tracked = await db.EditTimelines.FirstOrDefaultAsync(
            t => t.Id == request.TimelineId && t.ProjectId == request.ProjectId && t.DeletedAt == null, ct);
        if (tracked is null)
            return new TimelineStoreCommitResult(TimelineStoreCommitStatus.Gone, 0);
        if (tracked.Revision != request.BaseRevision)
            return new TimelineStoreCommitResult(TimelineStoreCommitStatus.Conflict, tracked.Revision);

        try
        {
            EditCommitResult commit = await EditTimelineCommit.CommitAsync(
                db, tracked, request.BaseRevision, request.DocumentJson, request.OpsJson, restore: false, request.Now,
                request.UserId, (retention?.CurrentValue ?? new EditingRetentionOptions()).AutoCheckpointWindow, ct,
                async token =>
                {
                    bool accepted = await EditChangeSets.AcceptOnCommitAsync(
                        db, request.ProjectId, request.TimelineId, request.UserId, request.ChangeSetId, request.BaseRevision,
                        request.Now, token, request.ExpectedUpdatedAt);
                    if (!accepted)
                        throw new ChangeSetNotAcceptedException(request.ChangeSetId);
                });
            return commit.Status switch
            {
                EditCommitStatus.Gone => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Gone, commit.Revision),
                EditCommitStatus.Conflict => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Conflict, commit.Revision),
                _ => new TimelineStoreCommitResult(TimelineStoreCommitStatus.Committed, commit.Revision)
            };
        }
        catch (ChangeSetNotAcceptedException)
        {
            db.ChangeTracker.Clear();
            return new TimelineStoreCommitResult(TimelineStoreCommitStatus.NotAccepted, 0);
        }
    }

    public async Task<IReadOnlyList<TimelineAudioFile>> OfferedAudioAsync(Guid projectId, CancellationToken ct) =>
    [
        .. (await db.ProjectFiles.AsNoTracking()
            .Where(f => f.ProjectId == projectId && f.MimeType.StartsWith("audio/"))
            .Servable()
            .OrderBy(f => f.OriginalFileName)
            .Take(20)
            .Select(f => new { f.Id, f.OriginalFileName })
            .ToListAsync(ct)).Select(f => new TimelineAudioFile(f.Id, f.OriginalFileName))
    ];

    public async Task<TimelineProposalFacts> LoadProposalFactsAsync(Guid projectId, EditTimeline document, CancellationToken ct)
    {
        if (storage is null)
            return new TimelineProposalFacts(null, false);
        List<MediaClip> clips = document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().ToList();
        List<Guid> fileIds = clips.Select(c => c.AssetRef.ProjectFileId).OfType<Guid>().Distinct().ToList();
        List<Guid> stepIds = clips.Where(c => c.AssetRef.ProjectFileId is null && c.AssetRef.Kind == AssetRefKind.StepResult)
            .Select(c => c.AssetRef.StepResultId).OfType<Guid>().Distinct().ToList();
        ProposalFactsLoader.LoadResult loaded = await ProposalFactsLoader.LoadWithStatusAsync(db, storage, logger, projectId, fileIds, stepIds, ct);
        return new TimelineProposalFacts(loaded.Facts, loaded.ReadFailed);
    }

    private static bool LocksWithAdvisory(InferenceApiDbContext db) =>
        db.Database.IsRelational() && db.Database.IsNpgsql();

    private static long LockKey(Guid userId, Guid projectId) =>
        (BitConverter.ToInt64(userId.ToByteArray(), 0) ^ BitConverter.ToInt64(projectId.ToByteArray(), 8)) ^ 0x4D43505772697465L;

    private static EditTimelineChangeSet WriteSlotRow(Guid userId, Guid projectId, Guid organizationId, string agent, DateTime now) =>
        new()
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            TimelineId = Guid.Empty,
            UserId = userId,
            OrganizationId = organizationId,
            Agent = agent,
            ClientLabel = McpClientLabel.Fallback,
            BaseRevision = 0,
            Status = EditChangeSetStatus.Expired,
            OutcomeStatus = 0,
            OutcomeJson = new JsonObject { [TimelineStagedSet.WritesKey] = JsonSerializer.SerializeToNode(new[] { now }, StagedJson) }.ToJsonString(),
            OwnerInstance = EditChangeSets.InstanceId,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now
        };

    internal static TimelineToolChangeSet ToRecord(EditTimelineChangeSet row)
    {
        List<TimelineAction> actions = TimelineStagedSet.StagedActionsOf(row.OutcomeJson);
        List<List<JsonObject>> ops = TimelineStagedSet.StagedOpsOf(row.OutcomeJson);
        List<int> seqs = TimelineStagedSet.StagedSeqOf(row.OutcomeJson, actions.Count);
        return new TimelineToolChangeSet(
            row.Id, row.ProjectId, row.TimelineId, row.UserId, row.OrganizationId, row.Agent, row.ClientLabel,
            row.BaseRevision, Map(row.Status), row.UpdatedAt, row.ExpiresAt, row.OutcomeJson,
            actions, TimelineStagedSet.StagedBoundOf(row.OutcomeJson), seqs,
            TimelineStagedSet.NextSeqOf(row.OutcomeJson, seqs), ops,
            TimelineStagedSet.OpsAfterSeqOf(row.OutcomeJson),
            TimelineStagedSet.RevisionOf(row.OutcomeJson, actions, ops));
    }

    internal static TimelineSetStatus Map(EditChangeSetStatus status) => status switch
    {
        EditChangeSetStatus.Running => TimelineSetStatus.Running,
        EditChangeSetStatus.Pending => TimelineSetStatus.Pending,
        EditChangeSetStatus.Accepted => TimelineSetStatus.Accepted,
        EditChangeSetStatus.Rejected => TimelineSetStatus.Rejected,
        EditChangeSetStatus.Failed => TimelineSetStatus.Failed,
        EditChangeSetStatus.Expired => TimelineSetStatus.Expired,
        _ => TimelineSetStatus.Finished
    };
}
