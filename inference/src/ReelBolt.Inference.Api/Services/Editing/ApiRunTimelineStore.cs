using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Data.RunTimelines;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The API's read-only <see cref="IRunTimelineStore"/> over the engine-owned run-timeline tables. Every read judges the
/// run first, like the engine's own reads: a run that first started at or before its project's quarantine marker
/// (<see cref="ContentQuarantineRule"/>), or that the CSAM output hold does not serve, reads as no timeline.
/// </summary>
public sealed class ApiRunTimelineStore(InferenceApiDbContext db) : IRunTimelineStore
{
    private static readonly JsonSerializerOptions ActionJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Held by the shared rules, as the engine's reads: the content quarantine marker (<see cref="ContentQuarantineRule"/>) and the
    /// output hold (<see cref="ProjectOutputHold"/>). An unreadable run or state holds everything.
    /// </summary>
    private async Task<bool> HeldAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            var run = await db.WorkflowExecutions.AsNoTracking()
                .Where(e => e.Id == executionId)
                .Select(e => new { e.ProjectId, e.FirstStartedAt, e.StartedAt })
                .FirstOrDefaultAsync(ct);
            if (run is null) return true;
            DateTime? contentMarker = await db.Projects.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.Id == run.ProjectId).Select(p => p.ContentQuarantinedAt).FirstOrDefaultAsync(ct);
            DateTime? start = ProjectOutputHold.RunStart(run.FirstStartedAt, run.StartedAt);
            if (ContentQuarantineRule.Predates(contentMarker, start)) return true;
            ProjectOutputHoldState state = await ProjectOutputHold.ReadAsync(db, run.ProjectId, ct);
            return state.HoldsOutput(start, start);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    public Task<bool> IsQuarantinedAsync(Guid executionId, CancellationToken ct) => HeldAsync(executionId, ct);

    public async Task<RunTimelineHead?> GetHeadAsync(Guid executionId, CancellationToken ct)
    {
        if (await HeldAsync(executionId, ct)) return null;
        ApiRunTimelineRow? row = await db.RunTimelines.AsNoTracking().FirstOrDefaultAsync(r => r.ExecutionId == executionId, ct);
        return row is null ? null : new RunTimelineHead(row.ExecutionId, row.ProjectId, row.Revision, row.CompilerRevision, row.DocumentJson);
    }

    public async Task<RunTimelineHead?> GetSnapshotAsync(Guid executionId, long revision, CancellationToken ct)
    {
        if (await HeldAsync(executionId, ct)) return null;
        ApiRunTimelineSnapshotRow? snap = await db.RunTimelineSnapshots.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ExecutionId == executionId && s.Revision == revision, ct);
        if (snap is null) return null;
        Guid projectId = await db.RunTimelines.AsNoTracking().Where(r => r.ExecutionId == executionId)
            .Select(r => r.ProjectId).FirstOrDefaultAsync(ct);
        return new RunTimelineHead(executionId, projectId, snap.Revision, snap.CompilerRevision, snap.DocumentJson);
    }

    public async Task<IReadOnlyList<TimelineBatch>> ListBatchesAsync(Guid executionId, bool includeSuperseded, CancellationToken ct)
    {
        if (await HeldAsync(executionId, ct)) return [];
        IQueryable<ApiRunTimelineBatchRow> q = db.RunTimelineBatches.AsNoTracking().Where(b => b.ExecutionId == executionId);
        if (!includeSuperseded) q = q.Where(b => b.SupersededAt == null);
        List<ApiRunTimelineBatchRow> rows = await q.ToListAsync(ct);
        List<TimelineBatch> batches = [];
        foreach (ApiRunTimelineBatchRow r in rows.OrderBy(b => b.Sequence))
        {
            try
            {
                List<TimelineAction> actions = JsonSerializer.Deserialize<List<TimelineAction>>(r.ActionsJson, ActionJson)
                    ?? throw new JsonException("stored actions are null");
                if (actions.Any(a => a is null || a.Text is null || a.Reason is null || a.AuthorAgent is null || a.Ids is null || a.Words is null))
                {
                    throw new JsonException("stored action has a null field");
                }

                batches.Add(new TimelineBatch(
                    r.Id, r.ExecutionId, r.StepResultId, r.ContainerStepResultId, r.TurnIndex, r.LoopSlot, r.StationStep, r.StationUseIndex,
                    Enum.Parse<TimelineBatchMode>(r.Mode), r.BaseRevision, r.ResultRevision, r.CompilerRevision, r.Sequence, actions, r.WorkflowStepId));
            }
            catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException)
            {
                // Bad stored data is skipped, never thrown at a reader.
            }
        }

        return batches;
    }
}
