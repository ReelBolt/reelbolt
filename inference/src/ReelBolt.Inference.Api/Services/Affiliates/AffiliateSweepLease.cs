using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Inference.Api.Data;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// The lease of an affiliate sweeper: a transaction-scoped Postgres advisory lock, so that of several replicas only one works a pass.
/// The lock ends with the transaction. Without Postgres (in-memory tests) the pass simply runs.
/// </summary>
internal static class AffiliateSweepLease
{
    public static async Task<IDbContextTransaction?> TryAcquireAsync(InferenceApiDbContext db, string key, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
        {
            return null;
        }

        IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct);
        bool won = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS \"Value\"")
            .SingleAsync(ct);
        if (won)
        {
            return transaction;
        }

        await transaction.DisposeAsync();
        throw new AffiliateLeaseHeldException();
    }
}

internal sealed class AffiliateLeaseHeldException : Exception;

/// <summary>Runs one affiliate sweep on an interval while <c>Affiliates:Enabled</c> is true, and idles otherwise.</summary>
public abstract class AffiliateSweeperBase<TService>(
    IServiceScopeFactory scopeFactory,
    Microsoft.Extensions.Options.IOptionsMonitor<AffiliatesOptions> options,
    ILogger logger) : BackgroundService
    where TService : notnull
{
    protected abstract Task<int> RunAsync(TService service, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.CurrentValue.StartupDelaySeconds)), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (options.CurrentValue.Enabled)
                {
                    try
                    {
                        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                        int written = await RunAsync(scope.ServiceProvider.GetRequiredService<TService>(), stoppingToken);
                        if (written > 0)
                        {
                            logger.LogInformation("Affiliate sweep wrote {Rows} rows", written);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "An affiliate sweep failed; retrying at the next interval");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.CurrentValue.SweepIntervalSeconds)), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
