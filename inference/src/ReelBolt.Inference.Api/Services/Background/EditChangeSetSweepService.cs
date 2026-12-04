using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Tenancy;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.Background;

/// <summary>
/// Expiry sweep of the staged AI-assist change sets: undecided ones past <c>EditorProposals:ChangeSetPendingHours</c> and
/// running ones whose worker died become Expired; settled rows past <c>EditorProposals:ChangeSetRetentionDays</c> are deleted.
/// Idempotent and safe on several replicas (each transition is one conditional update).
/// </summary>
public sealed class EditChangeSetSweepService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly Microsoft.Extensions.Options.IOptions<EditProposalOptions> _options;
    private readonly ILogger<EditChangeSetSweepService> _logger;
    private readonly TimeProvider _clock;

    public EditChangeSetSweepService(
        IServiceScopeFactory scopeFactory,
        Microsoft.Extensions.Options.IOptions<EditProposalOptions> options,
        ILogger<EditChangeSetSweepService> logger,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>One sweep in its own scope, exposed for tests. Returns how many rows changed.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        InferenceApiDbContext db = scope.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
        using IDisposable systemScope = scope.ServiceProvider.GetService<ITenantContext>().System();
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        int changed = await EditChangeSets.SweepAsync(db, _options.Value, now, ct);

        // Finished answers nobody read: the hold is released (nothing charged), whichever replica ran the job.
        List<ReelBolt.Shared.Data.Models.EditTimelineChangeSet> abandoned =
            await EditChangeSets.ClaimAbandonedFinishedAsync(db, now, _options.Value.AbandonAfterSeconds, 100, ct);
        INonWorkflowChargeService? charges = scope.ServiceProvider.GetService<INonWorkflowChargeService>();
        foreach (ReelBolt.Shared.Data.Models.EditTimelineChangeSet row in abandoned)
            await ReelBolt.Inference.Api.Controllers.EditTimelinesController.CloseSettlementAsync(charges, row.SettlementJson, deliver: false, _logger);
        return changed + abandoned.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(Math.Max(1, _options.Value.ChangeSetSweepSeconds)));
            do
            {
                try
                {
                    int changed = await SweepOnceAsync(stoppingToken);
                    if (changed > 0) _logger.LogInformation("The change-set sweep changed {Count} row(s)", changed);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "The change-set sweep could not complete; the next one covers the same rows");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
