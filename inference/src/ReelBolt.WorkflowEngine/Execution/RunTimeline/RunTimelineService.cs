using System.Text.Json;
using System.Text.Json.Serialization;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;

namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// The engine-owned run timeline: <see cref="IRunTimelineStore"/> reads (judged by <see cref="ContentQuarantineRule"/>) and
/// <see cref="IRunTimelineWriter"/> commits. A commit re-checks the execution lease, then takes the base revision,
/// folds, validates with <see cref="EditTimelineValidator"/> and stores batch, snapshot and head in one save.
/// Nothing calls it yet and nothing is registered for a step: off means no table writes.
/// </summary>
public sealed class RunTimelineService : IRunTimelineStore, IRunTimelineWriter, IRunTimelinePreview
{
    internal static readonly JsonSerializerOptions ActionJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new TimelineDropReasonConverter(), new JsonStringEnumConverter() }
    };

    private readonly IServiceScopeFactory _scopes;
    private readonly ITimelineFold _fold;
    private readonly Services.Video.Timeline.Anchors.ITimelineAnchorsResolver? _anchors;
    private readonly ExecutionLeaseService? _leases;

    /// <summary>
    /// Every operation opens its OWN scope and DbContext: it never saves, clears or shares the engine's context
    /// of the step that calls it, so a refusal or a collision cannot disturb the caller's tracked rows.
    /// </summary>
    public RunTimelineService(
        IServiceScopeFactory scopes, ITimelineFold fold, ExecutionLeaseService? leases = null,
        Services.Video.Timeline.Anchors.ITimelineAnchorsResolver? anchors = null)
    {
        _anchors = anchors;
        _scopes = scopes;
        _fold = fold;
        _leases = leases;
    }

    /// <summary>
    /// Held by the shared rules: the content quarantine marker (<see cref="ContentQuarantineRule"/>) and the output hold
    /// (<see cref="ProjectOutputHold"/>: the stored CSAM marker, or "now" when a CSAM-flagged file exists without one; an
    /// unreadable state holds everything). A failed check means held.
    /// </summary>
    private static async Task<bool> QuarantinedAsync(WorkflowEngineDbContext db, Guid executionId, CancellationToken ct)
    {
        try
        {
            var run = await db.WorkflowExecutions.AsNoTracking()
                .Where(e => e.Id == executionId)
                .Select(e => new { e.ProjectId, e.FirstStartedAt, e.StartedAt })
                .FirstOrDefaultAsync(ct);
            if (run is null)
            {
                return false;
            }

            // Two markers, two rules: the content quarantine marker (ContentQuarantineRule) and the output hold (CSAM).
            DateTime? contentMarker = await db.Projects.AsNoTracking()
                .Where(p => p.Id == run.ProjectId).Select(p => p.ContentQuarantinedAt).FirstOrDefaultAsync(ct);
            DateTime? start = ProjectOutputHold.RunStart(run.FirstStartedAt, run.StartedAt);
            if (ContentQuarantineRule.Predates(contentMarker, start))
            {
                return true;
            }

            ProjectOutputHoldState state = await ProjectOutputHold.ReadAsync(db, run.ProjectId, ct);
            return state.HoldsOutput(start, start);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    public async Task<bool> IsQuarantinedAsync(Guid executionId, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        return await QuarantinedAsync(scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>(), executionId, ct);
    }

    public async Task<RunTimelineHead?> GetHeadAsync(Guid executionId, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await QuarantinedAsync(db, executionId, ct))
        {
            return null;
        }

        RunTimelineRow? row = await db.RunTimelines.AsNoTracking().FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
        return row is null ? null : new RunTimelineHead(row.ExecutionId, row.ProjectId, row.Revision, row.CompilerRevision, row.DocumentJson);
    }

    public async Task<RunTimelineHead?> GetSnapshotAsync(Guid executionId, long revision, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await QuarantinedAsync(db, executionId, ct))
        {
            return null;
        }

        RunTimelineSnapshotRow? snap = await db.RunTimelineSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ExecutionId == executionId && s.Revision == revision, ct);
        if (snap is null)
        {
            return null;
        }

        Guid projectId = await db.RunTimelines.AsNoTracking().Where(r => r.ExecutionId == executionId)
            .Select(r => r.ProjectId).FirstOrDefaultAsync(ct);
        return new RunTimelineHead(executionId, projectId, snap.Revision, snap.CompilerRevision, snap.DocumentJson);
    }

    public async Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(Guid executionId, bool includeSuperseded, CancellationToken ct) =>
        (await ListBatchesWithFactsAsync(executionId, includeSuperseded, ct)).Batches;

    /// <summary>
    /// History order: a superseded row sorts where it was dispatched (its original sequence, kept when its sequence was renumbered),
    /// its replacement right after it by revision. Unreadable rows are reported by id, never thrown and never silently dropped.
    /// </summary>
    public async Task<TimelineBatchListing> ListBatchesWithFactsAsync(Guid executionId, bool includeSuperseded, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await QuarantinedAsync(db, executionId, ct))
        {
            return new TimelineBatchListing([], []);
        }

        IQueryable<RunTimelineBatchRow> q = db.RunTimelineBatches.AsNoTracking().Where(b => b.ExecutionId == executionId);
        if (!includeSuperseded)
        {
            q = q.Where(b => b.SupersededAt == null);
        }

        List<RunTimelineBatchRow> rows = await q.ToListAsync(ct);
        List<TimelineBatch> batches = [];
        List<Guid> unreadable = [];
        foreach (RunTimelineBatchRow row in rows.OrderBy(b => b.OriginalSequence ?? b.Sequence).ThenBy(b => b.ResultRevision))
        {
            try
            {
                batches.Add(ToBatch(row));
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
            {
                unreadable.Add(row.Id);
            }
        }

        return new TimelineBatchListing(batches, unreadable);
    }

    public async Task<RunTimelineScopedView?> GetScopedAsync(Guid executionId, IReadOnlySet<Guid> leftOut, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await QuarantinedAsync(db, executionId, ct))
        {
            return null;
        }

        RunTimelineRow? row = await db.RunTimelines.AsNoTracking().FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
        if (row is null)
        {
            return null;
        }

        TimelineBatchListing listing = await ListBatchesWithFactsAsync(executionId, false, ct);
        if (listing.UnreadableBatchIds.Count > 0)
        {
            return null;
        }

        List<TimelineBatch> kept = [.. listing.Batches.Where(b => !RunTimelineScope.IsLeftOut(b, leftOut)).OrderBy(b => b.Sequence)];
        if (kept.Any(b => !_fold.Supports(b.CompilerRevision)))
        {
            return new RunTimelineScopedView(ToHead(row, row.DocumentJson), kept, new Dictionary<long, EditTimeline>(), TimelineRefusalReason.CompilerRevisionUnavailable);
        }

        ITimelineAnchors? runAnchors = await ResolveAnchorsAsync(executionId, row.ProjectId, ct);
        EditTimeline seed = ReadDoc(row.SeedDocumentJson);
        Dictionary<long, EditTimeline> committed = [];
        TimelineFoldResult folded = new(seed, [], []);
        for (int i = 0; i < kept.Count; i++)
        {
            folded = FoldWith(seed, kept.Take(i + 1).ToList(), runAnchors);
            if (folded.Refusal is not null)
            {
                return new RunTimelineScopedView(ToHead(row, row.DocumentJson), kept, committed, folded.Refusal);
            }

            committed[kept[i].ResultRevision] = folded.Document;
        }

        return new RunTimelineScopedView(ToHead(row, WriteDoc(folded.Document)), kept, committed);
    }

    private static RunTimelineHead ToHead(RunTimelineRow row, string documentJson) =>
        new(row.ExecutionId, row.ProjectId, row.Revision, row.CompilerRevision, documentJson);

    private static bool IsStoreFailure(Exception ex) =>
        ex is DbException or DbUpdateException || (ex.InnerException is not null && IsStoreFailure(ex.InnerException));

    private static bool IsUnreadable(Exception ex) => ex is JsonException or FormatException or ArgumentException or InvalidOperationException;

    /// <summary>
    /// A write that lost to another writer (the revision token, a unique key, a serialization failure) is a race: StaleBase. Any
    /// other database failure (a lost connection, a timeout) is the store being unavailable, not a stale base.
    /// </summary>
    private static bool IsRace(Exception ex) =>
        ex is DbUpdateConcurrencyException or ArgumentException
        || (ex.InnerException is DbException { SqlState: "23505" or "40001" or "40P01" });

    public async Task<RunTimelineHead?> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
    {
        try
        {
            return await EnsureCoreAsync(executionId, seedDocumentJson, ct);
        }
        catch (Exception ex) when (IsStoreFailure(ex) || IsUnreadable(ex))
        {
            return null;
        }
    }

    private async Task<RunTimelineHead?> EnsureCoreAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
    {
        // The seed is the start of every fold, so only the run's lease holder may plant it, and it is checked like a commit:
        // not held, not over the size cap, parsed and validated against the run's project.
        if (seedDocumentJson is null || seedDocumentJson.Length > TimelineCommitRequest.MaxDocumentChars)
        {
            return null;
        }

        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (await QuarantinedAsync(db, executionId, ct) || !await HoldLeaseAsync(db, executionId, ct))
        {
            return null;
        }

        RunTimelineRow? row = await db.RunTimelines.FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
        if (row is null)
        {
            Guid? owner = await db.WorkflowExecutions.Where(e => e.Id == executionId).Select(e => (Guid?)e.ProjectId).FirstOrDefaultAsync(ct);
            if (owner is null)
            {
                return null;
            }

            Guid projectId = owner.Value;
            EditTimeline seed = ReadDoc(seedDocumentJson);
            if (!EditTimelineValidator.Validate(seed, await BuildValidationContextAsync(db, projectId, seed, ct, _scopes)).IsValid)
            {
                return null;
            }

            row = new RunTimelineRow
            {
                ExecutionId = executionId,
                ProjectId = projectId,
                Revision = 0,
                CompilerRevision = TimelineCompilerRevision.Current,
                DocumentJson = seedDocumentJson,
                SeedDocumentJson = seedDocumentJson,
                SnapshotChars = seedDocumentJson.Length
            };
            db.RunTimelines.Add(row);
            db.RunTimelineSnapshots.Add(new RunTimelineSnapshotRow
            {
                ExecutionId = executionId,
                Revision = 0,
                DocumentJson = seedDocumentJson,
                CompilerRevision = TimelineCompilerRevision.Current
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                // A concurrent EnsureAsync created it first: the existing row is the answer.
                using IServiceScope again = _scopes.CreateScope();
                row = await again.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>().RunTimelines.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
                if (row is null)
                {
                    return null;
                }
            }
        }

        return new RunTimelineHead(row.ExecutionId, row.ProjectId, row.Revision, row.CompilerRevision, row.DocumentJson);
    }

    /// <summary>
    /// The lease check, inside the commit's own transaction: for a run this instance holds, a conditional UPDATE of the
    /// lease row (it takes the row lock until the transaction ends, so the sweeper cannot hand the run over between the
    /// check and the write). The run must name this instance as its lease owner: a run no one leased is refused too.
    /// </summary>
    private async Task<bool> HoldLeaseAsync(WorkflowEngineDbContext db, Guid executionId, CancellationToken ct)
    {
        // No lease service means no real lease: refused, never allowed.
        if (_leases is null || _leases.IsLost(executionId))
        {
            return false;
        }

        DateTime now = DateTime.UtcNow;
        DateTime expires = now + _leases.Options.LeaseDuration;
        string owner = _leases.InstanceId;
        if (db.Database.IsRelational())
        {
            return await db.WorkflowExecutions
                .Where(e => e.Id == executionId && e.LeaseOwner == owner)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.LeaseExpiresAt, expires).SetProperty(e => e.HeartbeatAt, now), ct) > 0;
        }

        WorkflowExecution? row = await db.WorkflowExecutions.FirstOrDefaultAsync(e => e.Id == executionId && e.LeaseOwner == owner, ct);
        if (row is null)
        {
            return false;
        }

        row.LeaseExpiresAt = expires;
        row.HeartbeatAt = now;
        return true;
    }

    private static async Task<IDbContextTransaction?> BeginAsync(WorkflowEngineDbContext db, CancellationToken ct) =>
        db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

    /// <summary>
    /// What an id or an enum word may be: 1 to 100 of ASCII letters, digits, underscore, dot, colon and hyphen, and nothing else
    /// (\z, not $: a trailing newline is not accepted).
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex TokenPattern =
        new("^[A-Za-z0-9_.:\\-]{1,100}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The store's own checks of an action list: nulls, caps, the character rule, lane against kind, author against step.</summary>
    private static TimelineRefusalReason? CheckActions(TimelineCommitRequest request)
    {
        if (request.Actions.Any(a => a is null || a.Text is null || a.Reason is null || a.AuthorAgent is null || a.Ids is null || a.Words is null
                || a.Ids.Any(i => i is null) || a.Words.Any(w => w.Key is null || w.Value is null)))
        {
            return TimelineRefusalReason.InvalidAction;
        }

        if (request.Actions.Any(TooLong))
        {
            return TimelineRefusalReason.ActionTooLong;
        }

        Guid expectedAuthor = request.WorkflowStepId != Guid.Empty ? request.WorkflowStepId : request.StepResultId;
        foreach (TimelineAction a in request.Actions)
        {
            if (a.Ids.Any(i => !TokenPattern.IsMatch(i))
                || a.Words.Any(w => !TokenPattern.IsMatch(w.Key) || !TokenPattern.IsMatch(w.Value))
                || (TimelineActionKinds.DefaultLane(a.Kind) is { } lane && lane != a.Lane)
                || a.AuthorStep != expectedAuthor)
            {
                return TimelineRefusalReason.InvalidAction;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<TimelineCommitResult> PreviewAsync(TimelineCommitRequest request, CancellationToken ct)
    {
        try
        {
            return await CommitCoreAsync(request, ct, dryRun: true);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or DbUpdateException
            or System.Data.Common.DbException or TimeoutException)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.StoredDataUnreadable, 0);
        }
    }

    public async Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
    {
        try
        {
            return await CommitCoreAsync(request, ct);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.StoreUnavailable, await SafeHeadRevisionAsync(request.ExecutionId));
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.StoredDataUnreadable, await SafeHeadRevisionAsync(request.ExecutionId));
        }
    }

    private async Task<TimelineCommitResult> CommitCoreAsync(TimelineCommitRequest request, CancellationToken ct, bool dryRun = false)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

        // ---- Phase 1: read, fold and validate. No transaction and no lock is held while the fold and the validator run. ----
        RunTimelineRow? head = await db.RunTimelines.FirstOrDefaultAsync(r => r.ExecutionId == request.ExecutionId, ct);
        if (head is null)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.UnknownRun, 0);
        }

        if (request.Actions.Count == 0)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.EmptyBatch, head.Revision);
        }

        if (request.Actions.Count > TimelineCommitRequest.MaxActionsPerBatch)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.TooManyActions, head.Revision);
        }

        if (request.WritableLanes is { } lanes && request.Actions.Any(a => a is not null && !lanes.Contains(a.Lane)))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.LaneNotWritable, head.Revision);
        }

        if (CheckActions(request) is { } invalid)
        {
            return TimelineCommitResult.Refused(invalid, head.Revision);
        }

        if (head.Revision >= TimelineCommitRequest.MaxRevisionsPerRun)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.RunTimelineFull, head.Revision);
        }

        if (await QuarantinedAsync(db, request.ExecutionId, ct))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.Quarantined, head.Revision);
        }

        // The batch is compiled under the run's stamped compiler revision (a Retry inside the run keeps it).
        if (!_fold.Supports(head.CompilerRevision))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.CompilerRevisionUnavailable, head.Revision);
        }

        string actionsJson = JsonSerializer.Serialize(request.Actions, ActionJson);
        string actionsHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(actionsJson)));
        List<RunTimelineBatchRow> live = await db.RunTimelineBatches
            .Where(b => b.ExecutionId == request.ExecutionId && b.SupersededAt == null).ToListAsync(ct);

        // Idempotent: the same dispatch sending the same batch again gets the answer it already had, not a second batch.
        RunTimelineBatchRow? twin = live.FirstOrDefault(b =>
            b.StepResultId == request.StepResultId && b.Mode == request.Mode.ToString() && b.ActionsHash == actionsHash
            && b.TurnIndex == request.TurnIndex && b.LoopSlot == request.LoopSlot && b.StationStep == request.StationStep
            && b.StationUseIndex == request.StationUseIndex && b.ContainerStepResultId == request.ContainerStepResultId);
        if (twin is not null)
        {
            TimelineBatch known = ToBatch(twin);
            return new TimelineCommitResult(true, known.AppliedKeys ?? [], known.Drops ?? [], twin.ResultRevision, null, null, twin.Id);
        }

        if (request.BaseRevision != head.Revision)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.StaleBase, head.Revision);
        }

        long newRevision = head.Revision + 1;
        RunTimelineBatchRow row = new()
        {
            Id = Guid.NewGuid(),
            ExecutionId = request.ExecutionId,
            StepResultId = request.StepResultId,
            WorkflowStepId = request.WorkflowStepId,
            ContainerStepResultId = request.ContainerStepResultId,
            TurnIndex = request.TurnIndex,
            LoopSlot = request.LoopSlot,
            StationStep = request.StationStep,
            StationUseIndex = request.StationUseIndex,
            Mode = request.Mode.ToString(),
            BaseRevision = request.BaseRevision,
            ResultRevision = newRevision,
            CompilerRevision = head.CompilerRevision,
            Sequence = head.NextSequence,
            ActionsJson = actionsJson,
            ActionsHash = actionsHash
        };

        // A Replace pushes the earlier live batch of the same workflow step and slot out of the fold. An Amend that is the first
        // batch of a new dispatch (a Retry wrote a new step-result row) does the same to the earlier dispatch's batches.
        List<RunTimelineBatchRow> replaced = request.Mode == TimelineBatchMode.Replace
            ? live.Where(b => SameSlot(b, row)).ToList()
            : live.Any(b => b.StepResultId == request.StepResultId)
                ? []
                : live.Where(b => b.StepResultId != request.StepResultId && SameSlot(b, row)).ToList();

        // A retried container writes a new container row: the first batch of it supersedes every turn of the earlier container
        // run of the same workflow step and slot, including later turns the retry never reaches.
        if (request.ContainerStepResultId is { } container && request.WorkflowStepId != Guid.Empty
            && !live.Any(b => b.ContainerStepResultId == container))
        {
            replaced = replaced.Union(live.Where(b =>
                b.WorkflowStepId == request.WorkflowStepId && b.ContainerStepResultId != null && b.ContainerStepResultId != container
                && b.LoopSlot == request.LoopSlot && b.StationStep == request.StationStep && b.StationUseIndex == request.StationUseIndex)).ToList();
        }

        ITimelineAnchors? runAnchors = request.Anchors as ITimelineAnchors ?? await ResolveAnchorsAsync(request.ExecutionId, head.ProjectId, ct);
        List<RunTimelineBatchRow> survivors = [];
        TimelineFoldResult folded;
        if (replaced.Count == 0)
        {
            // The common path: only the new batch is folded, onto the head document.
            folded = FoldWith(ReadDoc(head.DocumentJson), [ToBatch(row)], runAnchors);
        }
        else
        {
            // The new batch takes the replaced batch's place in the fold order, so what was placed after it (sound, captions
            // anchored on a cut) still finds it. Everything live replays from the seed in that order.
            row.Sequence = replaced.Min(b => b.Sequence);
            survivors = live.Except(replaced).ToList();
            List<TimelineBatch> ordered = survivors.Select(ToBatch).Append(ToBatch(row)).OrderBy(b => b.Sequence).ToList();
            (TimelineFoldResult? replay, TimelineRefusalReason? replayRefusal) = Replay(head, ordered, runAnchors);
            if (replay is null)
            {
                return TimelineCommitResult.Refused(replayRefusal!.Value, head.Revision);
            }

            folded = replay;
        }

        if (folded.Refusal is { } foldRefusal)
        {
            return TimelineCommitResult.Refused(foldRefusal, head.Revision);
        }

        ValidationResult verdict = EditTimelineValidator.Validate(folded.Document, await BuildValidationContextAsync(db, head.ProjectId, folded.Document, ct, _scopes));
        if (!verdict.IsValid)
        {
            return TimelineCommitResult.Refused(
                TimelineRefusalReason.ValidatorRefused,
                head.Revision,
                verdict.Violations.Select(v => $"{v.Path}: {v.Message}").ToList());
        }

        // The tool answer covers this batch only; what a replay did to the other batches is written into their own facts.
        HashSet<string> ownKeys = TimelineItemKeys.KeysFor(request.Actions, TimelineItemKeys.SaltFor(ToBatch(row))).ToHashSet();
        // Without a replay the fold saw this batch alone, so its whole result is this batch's; after a replay the result also holds
        // the survivors', and only this batch's content keys are its own.
        List<string> ownApplied = replaced.Count == 0 ? folded.Applied.ToList() : folded.Applied.Where(ownKeys.Contains).ToList();
        List<TimelineActionDrop> ownDropped = replaced.Count == 0 ? folded.Dropped.ToList() : folded.Dropped.Where(d => ownKeys.Contains(d.Id)).ToList();
        if (dryRun)
        {
            // A preview ends here: folded and validated, nothing stored. It still runs the size check, so it never says ok
            // for a document the real commit would refuse as full.
            if (WriteDoc(folded.Document).Length > TimelineCommitRequest.MaxDocumentChars)
                return TimelineCommitResult.Refused(TimelineRefusalReason.RunTimelineFull, head.Revision);
            return new TimelineCommitResult(true, ownApplied, ownDropped, head.Revision);
        }

        if (ownApplied.Count == 0 && replaced.Count == 0)
        {
            // Everything dropped: nothing to store, and the head does not move.
            return new TimelineCommitResult(true, [], ownDropped, head.Revision);
        }

        string json = WriteDoc(folded.Document);
        if (json.Length > TimelineCommitRequest.MaxDocumentChars || head.SnapshotChars + json.Length > TimelineCommitRequest.MaxSnapshotCharsPerRun)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.RunTimelineFull, head.Revision);
        }

        // Persist what each live batch landed and lost under this document: the new batch's, and (after a replay) the survivors'.
        if (replaced.Count == 0)
        {
            row.AppliedKeysJson = JsonSerializer.Serialize(ownApplied, ActionJson);
            row.DropsJson = JsonSerializer.Serialize(ownDropped, ActionJson);
        }
        else
        {
            AttributeFacts(survivors.Append(row), folded);
        }

        // ---- Phase 2: the short transaction: lease, revision recheck, writes. ----
        await using IDbContextTransaction? tx = await BeginAsync(db, ct);
        if (!await HoldLeaseAsync(db, request.ExecutionId, ct))
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.LeaseLost, head.Revision);
        }

        long observed = head.Revision;
        long current = await db.RunTimelines.AsNoTracking().Where(r => r.ExecutionId == request.ExecutionId).Select(r => r.Revision).FirstAsync(ct);
        if (current != observed)
        {
            return TimelineCommitResult.Refused(TimelineRefusalReason.StaleBase, current);
        }

        DateTime now = DateTime.UtcNow;
        try
        {
            if (replaced.Count > 0)
            {
                // A replaced row hands its sequence to its replacement; it takes a fresh negative number so the unique index
                // holds, and is written first so the slot is free when the replacement is inserted.
                long next = head.NextSequence;
                foreach (RunTimelineBatchRow old in replaced)
                {
                    old.OriginalSequence = old.Sequence;
                    old.Sequence = -next++;
                }

                head.NextSequence = next;
                await SupersedeRowsAsync(db, replaced, now, ct);
                await db.SaveChangesAsync(ct);
            }
            else
            {
                head.NextSequence = row.Sequence + 1;
            }

            db.RunTimelineBatches.Add(row);
            db.RunTimelineSnapshots.Add(new RunTimelineSnapshotRow
            {
                ExecutionId = request.ExecutionId,
                Revision = newRevision,
                BatchId = row.Id,
                DocumentJson = json,
                CompilerRevision = row.CompilerRevision
            });
            head.Revision = newRevision;
            head.DocumentJson = json;
            head.SnapshotChars += json.Length;
            head.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // (ArgumentException: the in-memory provider reports a duplicate key that way.) A lost race is a typed StaleBase; any
            // other database failure is the store being unavailable. Never a DB exception.
            return TimelineCommitResult.Refused(
                IsRace(ex) ? TimelineRefusalReason.StaleBase : TimelineRefusalReason.StoreUnavailable,
                await SafeHeadRevisionAsync(request.ExecutionId, request.BaseRevision + 1));
        }

        return new TimelineCommitResult(true, ownApplied, ownDropped, newRevision, null, null, row.Id);
    }

    public async Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct)
    {
        try
        {
            return await SupersedeCoreAsync(executionId, stepResultId, ct);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, await SafeHeadRevisionAsync(executionId), TimelineRefusalReason.StoreUnavailable);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, await SafeHeadRevisionAsync(executionId), TimelineRefusalReason.StoredDataUnreadable);
        }
    }

    private async Task<TimelineSupersedeResult> SupersedeCoreAsync(Guid executionId, Guid stepResultId, CancellationToken ct)
    {
        using IServiceScope scope = _scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        RunTimelineRow? head = await db.RunTimelines.FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
        if (head is null)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, 0, TimelineRefusalReason.UnknownRun);
        }

        if (head.Revision >= TimelineCommitRequest.MaxRevisionsPerRun)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, head.Revision, TimelineRefusalReason.RunTimelineFull);
        }

        if (await QuarantinedAsync(db, executionId, ct))
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, head.Revision, TimelineRefusalReason.Quarantined);
        }

        List<RunTimelineBatchRow> live = await db.RunTimelineBatches
            .Where(b => b.ExecutionId == executionId && b.SupersededAt == null).ToListAsync(ct);

        // A retried container keys its turn batches to the container row, so either id names a batch.
        List<RunTimelineBatchRow> gone = live.Where(b => b.StepResultId == stepResultId || b.ContainerStepResultId == stepResultId).ToList();
        if (gone.Count == 0)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, head.Revision);
        }

        List<RunTimelineBatchRow> remaining = live.Except(gone).ToList();
        (TimelineFoldResult? folded, TimelineRefusalReason? refusal) = Replay(head, remaining.Select(ToBatch).OrderBy(b => b.Sequence).ToList(), await ResolveAnchorsAsync(executionId, head.ProjectId, ct));
        if (folded is null)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, head.Revision, refusal);
        }

        ValidationResult verdict = EditTimelineValidator.Validate(folded.Document, await BuildValidationContextAsync(db, head.ProjectId, folded.Document, ct, _scopes));
        if (!verdict.IsValid)
        {
            return new TimelineSupersedeResult(
                TimelineSupersedeOutcome.Refused, 0, head.Revision, TimelineRefusalReason.ValidatorRefused,
                verdict.Violations.Select(v => $"{v.Path}: {v.Message}").ToList());
        }

        // A NEW revision, so a revision number is never reused.
        string json = WriteDoc(folded.Document);
        if (json.Length > TimelineCommitRequest.MaxDocumentChars || head.SnapshotChars + json.Length > TimelineCommitRequest.MaxSnapshotCharsPerRun)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, head.Revision, TimelineRefusalReason.RunTimelineFull);
        }

        await using IDbContextTransaction? tx = await BeginAsync(db, ct);
        if (!await HoldLeaseAsync(db, executionId, ct))
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, head.Revision, TimelineRefusalReason.LeaseLost);
        }

        long observed = head.Revision;
        long current = await db.RunTimelines.AsNoTracking().Where(r => r.ExecutionId == executionId).Select(r => r.Revision).FirstAsync(ct);
        if (current != observed)
        {
            return new TimelineSupersedeResult(TimelineSupersedeOutcome.Refused, 0, current, TimelineRefusalReason.StaleBase);
        }

        DateTime now = DateTime.UtcNow;
        long revision = head.Revision + 1;
        AttributeFacts(remaining, folded);
        try
        {
            await SupersedeRowsAsync(db, gone, now, ct);
            db.RunTimelineSnapshots.Add(new RunTimelineSnapshotRow
            {
                ExecutionId = executionId,
                Revision = revision,
                DocumentJson = json,
                CompilerRevision = head.CompilerRevision
            });
            head.Revision = revision;
            head.DocumentJson = json;
            head.SnapshotChars += json.Length;
            head.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            return new TimelineSupersedeResult(
                TimelineSupersedeOutcome.Refused, 0, await SafeHeadRevisionAsync(executionId, head.Revision),
                IsRace(ex) ? TimelineRefusalReason.StaleBase : TimelineRefusalReason.StoreUnavailable);
        }

        return new TimelineSupersedeResult(TimelineSupersedeOutcome.Superseded, gone.Count, revision, null, null, folded.Dropped);
    }

    /// <summary>The run's anchors, once per commit or refold; null when no resolver is wired (the fold keeps its own).</summary>
    private async Task<ITimelineAnchors?> ResolveAnchorsAsync(Guid executionId, Guid projectId, CancellationToken ct) =>
        _anchors is null ? null : await _anchors.ForExecutionAsync(executionId, projectId, ct);

    /// <summary>Folds with the run's anchors when the fold takes them, otherwise as before.</summary>
    private TimelineFoldResult FoldWith(EditTimeline document, IReadOnlyList<TimelineBatch> batches, ITimelineAnchors? runAnchors) =>
        runAnchors is not null && _fold is IAnchoredTimelineFold anchored
            ? anchored.Fold(document, batches, runAnchors)
            : _fold.Fold(document, batches);

    /// <summary>
    /// Replays batches (already in fold order) from the seed, each under the compiler revision it was committed under; refuses
    /// with a typed reason when the running fold does not carry one of them. This is the only refold from the seed. The result
    /// keeps every drop, so the caller can report what a changed slot cost the batches placed after it.
    /// </summary>
    private (TimelineFoldResult? Result, TimelineRefusalReason? Refusal) Replay(RunTimelineRow head, IReadOnlyList<TimelineBatch> batches, ITimelineAnchors? runAnchors)
    {
        if (batches.Any(b => !_fold.Supports(b.CompilerRevision)))
        {
            return (null, TimelineRefusalReason.CompilerRevisionUnavailable);
        }

        TimelineFoldResult folded = FoldWith(ReadDoc(head.SeedDocumentJson), batches, runAnchors);
        return folded.Refusal is { } r ? (null, r) : (folded, null);
    }

    /// <summary>
    /// After a fold, writes onto each live batch what of its own landed and what was dropped, by its content keys. The batches a
    /// replay re-placed get their facts rewritten, so a reader never sees a stale "applied" for an item the replay lost.
    /// </summary>
    private static void AttributeFacts(IEnumerable<RunTimelineBatchRow> rows, TimelineFoldResult folded)
    {
        foreach (RunTimelineBatchRow r in rows)
        {
            TimelineBatch batch = ToBatch(r);
            HashSet<string> keys = TimelineItemKeys.KeysFor(batch.Actions, TimelineItemKeys.SaltFor(batch)).ToHashSet();
            r.AppliedKeysJson = JsonSerializer.Serialize(folded.Applied.Where(keys.Contains).ToList(), ActionJson);
            r.DropsJson = JsonSerializer.Serialize(folded.Dropped.Where(d => keys.Contains(d.Id)).ToList(), ActionJson);
        }
    }

    private static async Task SupersedeRowsAsync(WorkflowEngineDbContext db, List<RunTimelineBatchRow> gone, DateTime now, CancellationToken ct)
    {
        if (gone.Count == 0)
        {
            return;
        }

        HashSet<Guid> ids = gone.Select(b => b.Id).ToHashSet();
        Guid execution = gone[0].ExecutionId;
        foreach (RunTimelineBatchRow b in gone)
        {
            b.OriginalSequence ??= b.Sequence;
            b.SupersededAt = now;
        }

        foreach (RunTimelineSnapshotRow s in await db.RunTimelineSnapshots.Where(s => s.ExecutionId == execution && s.BatchId != null).ToListAsync(ct))
        {
            if (ids.Contains(s.BatchId!.Value))
            {
                s.SupersededAt = now;
            }
        }
    }

    private static bool TooLong(TimelineAction a) =>
        a.Text.Length > TimelineAction.MaxTextLength
        || a.AuthorAgent.Length > TimelineCommitRequest.MaxTokenLength
        || a.Reason.Length > TimelineAction.MaxReasonLength
        || a.Ids.Count > TimelineCommitRequest.MaxIdsPerAction
        || a.Ids.Any(i => i.Length > TimelineCommitRequest.MaxTokenLength)
        || a.Words.Count > TimelineCommitRequest.MaxWordsPerAction
        || a.Words.Any(w => w.Key.Length > TimelineCommitRequest.MaxTokenLength || w.Value.Length > TimelineCommitRequest.MaxTokenLength);

    /// <summary>The run's head revision, or <paramref name="fallback"/> when it cannot be read; never throws.</summary>
    private async Task<long> SafeHeadRevisionAsync(Guid executionId, long fallback = 0)
    {
        try
        {
            using IServiceScope scope = _scopes.CreateScope();
            long? revision = await scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>().RunTimelines.AsNoTracking()
                .Where(r => r.ExecutionId == executionId).Select(r => (long?)r.Revision).FirstOrDefaultAsync();
            return revision ?? fallback;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fallback;
        }
    }

    /// <summary>
    /// The same ownership maps the editor's PATCH path and the render step build: every project file and step result the
    /// document names must belong to the run's project. Durations stay empty (a missing duration is unvalidated, not a violation).
    /// </summary>
    internal static async Task<EditTimelineValidationContext> BuildValidationContextAsync(
        WorkflowEngineDbContext db, Guid projectId, EditTimeline document, CancellationToken ct, IServiceScopeFactory? scopes = null)
    {
        HashSet<Guid> fileIds = [];
        HashSet<Guid> stepResultIds = [];
        foreach (AssetRef? reference in TimelineAssetReferences.MediaSources(document).Concat(TimelineAssetReferences.LutFiles(document)))
        {
            if (reference?.ProjectFileId is { } fileId)
            {
                fileIds.Add(fileId);
            }

            if (reference?.StepResultId is { } stepResultId)
            {
                stepResultIds.Add(stepResultId);
            }
        }

        stepResultIds.UnionWith(TimelineAssetReferences.ProvenanceStepResultIds(document));

        Dictionary<Guid, Guid> fileOwners = fileIds.Count == 0
            ? []
            : await db.ProjectFiles.AsNoTracking()
                .Where(f => fileIds.Contains(f.Id))
                .Select(f => new { f.Id, f.ProjectId })
                .ToDictionaryAsync(f => f.Id, f => f.ProjectId, ct);
        Dictionary<Guid, Guid> stepResultOwners = stepResultIds.Count == 0
            ? []
            : await db.WorkflowStepResults.AsNoTracking()
                .Where(r => stepResultIds.Contains(r.Id))
                .Select(r => new { r.Id, r.WorkflowExecution.ProjectId })
                .ToDictionaryAsync(r => r.Id, r => r.ProjectId, ct);
        return new EditTimelineValidationContext(projectId, new Dictionary<AssetRef, long>(), fileOwners, stepResultOwners,
            SegmentationTrackIds: await SegmentationTracksAsync(db, projectId, document, ct, scopes));
    }

    /// <summary>The analysis tracks every segmentation mask in <paramref name="document"/> names, so a clip's region effect validates as the render reads it.</summary>
    private static async Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>?> SegmentationTracksAsync(
        WorkflowEngineDbContext db, Guid projectId, EditTimeline document, CancellationToken ct, IServiceScopeFactory? scopes)
    {
        if (scopes is null || TimelineAssetReferences.SegmentationMaskStepResultIds(document).Count == 0) return null;
        IProjectFileWorkspace? workspace = scopes.CreateScope().ServiceProvider.GetService<IProjectFileWorkspace>();
        if (workspace is null) return null;
        try
        {
            IReadOnlyDictionary<Guid, IReadOnlySet<string>> tracks = await SegmentationTrackIdLookup.ResolveAsync(
                document, projectId,
                (ids, token) => TimelineRenderStepExecutor.ReadAnalysisArtifactsAsync(db, projectId, ids, token),
                async (key, token) =>
                {
                    string local = Path.Combine(Path.GetTempPath(), "run-timeline-analysis-" + Guid.NewGuid().ToString("N") + ".json");
                    try
                    {
                        await workspace.DownloadStorageKeyToFileAsync(projectId, key, local, SegmentationTrackIdLookup.MaxArtifactBytes, token);
                        await using FileStream stream = File.OpenRead(local);
                        return await SegmentationTrackIdLookup.ParseAsync(stream, token);
                    }
                    finally
                    {
                        try { File.Delete(local); } catch (IOException) { }
                    }
                }, ct);
            return tracks.Count == 0 ? null : tracks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    internal static EditTimeline ReadDoc(string json) =>
        JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options) ?? throw new JsonException("stored document is null");

    internal static string WriteDoc(EditTimeline doc) => JsonSerializer.Serialize(doc, EditTimelineJson.Options);

    /// <summary>The slot a Replace occupies: the workflow step (the step-result id when unknown) plus loop slot, station and turn.</summary>
    private static bool SameSlot(RunTimelineBatchRow a, RunTimelineBatchRow b) =>
        (a.WorkflowStepId != Guid.Empty && b.WorkflowStepId != Guid.Empty
            ? a.WorkflowStepId == b.WorkflowStepId
            : a.StepResultId == b.StepResultId)
        && a.TurnIndex == b.TurnIndex
        && a.LoopSlot == b.LoopSlot
        && a.StationStep == b.StationStep
        && a.StationUseIndex == b.StationUseIndex;

    private static TimelineBatch ToBatch(RunTimelineBatchRow r)
    {
        List<TimelineAction> actions = JsonSerializer.Deserialize<List<TimelineAction>>(r.ActionsJson, ActionJson) ?? throw new JsonException("stored actions are null");
        if (actions.Any(a => a is null || a.Text is null || a.Reason is null || a.AuthorAgent is null || a.Ids is null || a.Words is null))
        {
            throw new JsonException("stored action has a null field");
        }

        return new TimelineBatch(
            r.Id, r.ExecutionId, r.StepResultId, r.ContainerStepResultId, r.TurnIndex, r.LoopSlot, r.StationStep, r.StationUseIndex,
            Enum.Parse<TimelineBatchMode>(r.Mode), r.BaseRevision, r.ResultRevision, r.CompilerRevision, r.Sequence, actions, r.WorkflowStepId,
            r.AppliedKeysJson is null ? null : JsonSerializer.Deserialize<List<string>>(r.AppliedKeysJson, ActionJson) ?? throw new JsonException("stored keys are null"),
            r.DropsJson is null ? null : JsonSerializer.Deserialize<List<TimelineActionDrop>>(r.DropsJson, ActionJson) ?? throw new JsonException("stored drops are null"));
    }
}
