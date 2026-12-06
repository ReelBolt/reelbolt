using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Inference.Api.Data;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// A unit of work on one partner's money: a transaction (the caller's, or one started here) that holds a Postgres advisory
/// lock on the partner until it ends, so recording a payout, resolving a held entry and a ledger pass never interleave on the
/// same partner. Without Postgres the lock is skipped.
/// </summary>
internal sealed class AffiliatePartnerScope : IAsyncDisposable
{
    private readonly IDbContextTransaction? _owned;

    private AffiliatePartnerScope(IDbContextTransaction? owned) => _owned = owned;

    public static async Task<AffiliatePartnerScope> BeginAsync(InferenceApiDbContext db, Guid partnerId, CancellationToken ct)
    {
        IDbContextTransaction? owned = null;
        if (db.Database.CurrentTransaction is null && db.Database.IsRelational())
        {
            owned = await db.Database.BeginTransactionAsync(ct);
        }

        await LockAsync(db, partnerId, ct);
        return new AffiliatePartnerScope(owned);
    }

    public static async Task LockAsync(InferenceApiDbContext db, Guid partnerId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
        {
            return;
        }

        string key = "affiliate-partner:" + partnerId.ToString("D");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    public Task CommitAsync(CancellationToken ct) => _owned is null ? Task.CompletedTask : _owned.CommitAsync(ct);

    public ValueTask DisposeAsync() => _owned is null ? ValueTask.CompletedTask : _owned.DisposeAsync();
}
