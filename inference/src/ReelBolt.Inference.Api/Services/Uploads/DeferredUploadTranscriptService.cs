using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.Uploads;

/// <summary>
/// Makes the durable pending transcript decisions an upload wrote when the derivative run had not stored the media's
/// length yet. The pending row is the record: a restart still finds it. It is decided exactly once when the length lands
/// (or at the deadline, as a visible failure) and removed only on a terminal outcome.
/// </summary>
public sealed class DeferredUploadTranscriptService(
    IServiceScopeFactory scopes,
    ILogger<DeferredUploadTranscriptService> logger) : BackgroundService
{
    /// <summary>How often the sweep looks for pending transcripts whose length has landed.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a pending transcript waits for its length before it is recorded as a visible failure.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after startup the first sweep runs.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a claim is good for: a crashed claimant's row is reclaimed after this.</summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The most pending rows one sweep handles, so one backlog cannot hold the loop.</summary>
    public const int MaxPerSweep = 200;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>For tests: one sweep; returns how many pending transcripts reached a terminal outcome.</summary>
    public async Task<int> ProcessOnceAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return 0;

        int settled = 0;
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            ITenantContext tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            using IDisposable system = tenant.BeginSystemScope();
            InferenceApiDbContext db = scope.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
            UploadTranscriptDecision decision = scope.ServiceProvider.GetRequiredService<UploadTranscriptDecision>();

            DateTime now = DateTime.UtcNow;
            DateTime staleBefore = now - ClaimLease;
            List<MediaAnalysisRequest> candidates = await db.MediaAnalysisRequests
                .AsNoTracking()
                .Where(r => r.Kind == MediaAnalysisKinds.Transcript
                    && (r.State == MediaAnalysisStates.Pending
                        || (r.State == MediaAnalysisStates.Claimed && r.UpdatedAt < staleBefore)))
                .OrderBy(r => r.CreatedAt)
                .Take(MaxPerSweep)
                .ToListAsync(ct);

            foreach (MediaAnalysisRequest candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!await TryClaimAsync(db, candidate, now, ct)) continue;

                    db.ChangeTracker.Clear();
                    MediaAnalysisRequest? claimed = await db.MediaAnalysisRequests
                        .FirstOrDefaultAsync(r => r.Id == candidate.Id && r.State == MediaAnalysisStates.Claimed, ct);
                    if (claimed is null) continue;

                    Guid? candidateOrganization = await db.Projects
                        .IgnoreQueryFilters()
                        .AsNoTracking()
                        .Where(p => p.Id == claimed.ProjectId)
                        .Select(p => (Guid?)p.OrganizationId)
                        .FirstOrDefaultAsync(ct);
                    using IDisposable organizationScope = candidateOrganization is { } owner && owner != Guid.Empty
                        ? tenant.BeginOrganizationScope(owner)
                        : tenant.BeginSystemScope();
                    UploadTranscriptOutcome outcome = await decision.ProcessClaimedAsync(claimed, Deadline, now, ct);
                    if (outcome != UploadTranscriptOutcome.Pending) settled++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "The pending transcript {RequestId} of project {ProjectId} could not be decided yet; it is retried",
                        candidate.RequestId,
                        candidate.ProjectId);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        return settled;
    }

    /// <summary>
    /// Atomically moves one candidate from pending (or a lapsed claim) to claimed. The relational path is one
    /// conditional <c>UPDATE … WHERE state = observed</c>, so only one replica wins; a lost claim is skipped. The
    /// in-memory provider has no conditional update, so it loads, checks and saves (single process, tests only).
    /// </summary>
    private static async Task<bool> TryClaimAsync(
        InferenceApiDbContext db, MediaAnalysisRequest candidate, DateTime now, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            string observedState = candidate.State;
            DateTime observedUpdated = candidate.UpdatedAt;
            int updated = await db.MediaAnalysisRequests
                .Where(r => r.Id == candidate.Id && r.Kind == MediaAnalysisKinds.Transcript
                    && r.State == observedState && r.UpdatedAt == observedUpdated)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.State, MediaAnalysisStates.Claimed)
                    .SetProperty(r => r.UpdatedAt, now), ct);
            return updated == 1;
        }

        MediaAnalysisRequest? row = await db.MediaAnalysisRequests.FirstOrDefaultAsync(r => r.Id == candidate.Id, ct);
        if (row is null || row.State != candidate.State || row.UpdatedAt != candidate.UpdatedAt) return false;
        row.State = MediaAnalysisStates.Claimed;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The pending upload-transcript sweep failed; it runs again");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
