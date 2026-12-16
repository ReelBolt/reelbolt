using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Tenancy;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed class DeviceCloudWorker(
    IServiceScopeFactory scopes,
    DeviceCloudJobSignal signal,
    IOptions<DeviceCloudOptions> options,
    ILogger<DeviceCloudWorker> logger) : BackgroundService
{
    private static readonly TimeSpan StagedSweepEvery = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();
    private DateTime _nextStagedSweep = DateTime.MinValue;
    private DateTime? _stagedCursor;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using SemaphoreSlim slots = new(Math.Clamp(options.Value.Concurrency, 1, 16));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await signal.WaitAsync(options.Value.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await SweepAsync(slots, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The device cloud sweep failed; retrying after the interval");
            }
        }
    }

    public async Task SweepAsync(SemaphoreSlim slots, CancellationToken ct)
    {
        List<(Guid Id, Guid OrganizationId)> open;
        using (IServiceScope scope = scopes.CreateScope())
        using (scope.ServiceProvider.GetService<ITenantContext>().System())
        {
            InferenceApiDbContext db = scope.ServiceProvider.GetRequiredService<InferenceApiDbContext>();
            open = (await db.DeviceCloudJobs.AsNoTracking()
                    .Where(j => j.State == DeviceCloudJobStates.Queued || j.State == DeviceCloudJobStates.Running)
                    .OrderBy(j => j.UpdatedAt)
                    .Select(j => new { j.Id, j.OrganizationId })
                    .Take(100)
                    .ToListAsync(ct))
                .Select(j => (j.Id, j.OrganizationId))
                .ToList();
            DeviceCloudJobProcessor processor = scope.ServiceProvider.GetRequiredService<DeviceCloudJobProcessor>();
            await processor.DeleteExpiredResultsAsync(ct);
            await processor.ReconcileHoldsAsync(ct);
        }

        List<Task> running = [];
        foreach ((Guid id, Guid organizationId) in open)
        {
            if (!_inFlight.TryAdd(id, 0)) continue;
            await slots.WaitAsync(ct);
            running.Add(Task.Run(async () =>
            {
                try
                {
                    await RunOneAsync(id, organizationId, ct);
                }
                finally
                {
                    _inFlight.TryRemove(id, out _);
                    slots.Release();
                }
            }, ct));
        }

        await Task.WhenAll(running);
        await SweepStagedSourcesAsync(ct);
    }

    private async Task SweepStagedSourcesAsync(CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        if (now < _nextStagedSweep) return;
        _nextStagedSweep = now + StagedSweepEvery;
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            using (scope.ServiceProvider.GetService<ITenantContext>().System())
            {
                StagedSourcePage page = await scope.ServiceProvider.GetRequiredService<DeviceCloudJobProcessor>()
                    .SweepStagedSourcesAsync(_stagedCursor, ct);
                _stagedCursor = page.NextCursor;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The staged source sweep of device cloud failed; jobs are unaffected and it retries later");
        }
    }

    private async Task RunOneAsync(Guid jobId, Guid organizationId, CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            using IDisposable tenant = scope.ServiceProvider.GetService<ITenantContext>().Organization(organizationId);
            await scope.ServiceProvider.GetRequiredService<DeviceCloudJobProcessor>().StepAsync(jobId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Device cloud job {JobId} failed unexpectedly", jobId);
        }
    }
}
