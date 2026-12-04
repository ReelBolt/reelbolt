using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Inference.Api.Data;

namespace ReelBolt.Inference.Api.Services.Uploads;

/// <summary>
/// Serialises the transcript decision of one media file: the reuse check, the credit hold and the queued request are
/// one critical section, so two decisions for the same file cannot both buy a transcript. The cross-replica guarantee is
/// <c>pg_advisory_xact_lock(hashtext(file id))</c> inside one transaction; the per-process semaphore is the fast path and
/// the only serialisation on a provider without advisory locks. Same shape as <see cref="OrganizationStorageLock"/>.
/// </summary>
public static class UploadTranscriptLock
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    public static async Task<UploadTranscriptGuard> AcquireAsync(
        InferenceApiDbContext db, Guid fileId, CancellationToken ct)
    {
        SemaphoreSlim gate = Locks.GetOrAdd(fileId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            IDbContextTransaction? owned = db.Database.CurrentTransaction is null && db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;

            try
            {
                if (db.Database.ProviderName == NpgsqlProvider)
                {
                    string lockKey = "uploadtranscript:" + fileId.ToString("D");
                    await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({lockKey}))", ct).ConfigureAwait(false);
                }
            }
            catch
            {
                if (owned is not null) await owned.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new UploadTranscriptGuard(gate, owned);
        }
        catch
        {
            gate.Release();
            throw;
        }
    }
}

/// <summary>One file's transcript critical section; <see cref="CommitAsync"/> ends it, disposal rolls back and releases the gate.</summary>
public sealed class UploadTranscriptGuard : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate;
    private readonly IDbContextTransaction? _owned;
    private int _committed;
    private int _disposed;

    internal UploadTranscriptGuard(SemaphoreSlim gate, IDbContextTransaction? owned)
    {
        _gate = gate;
        _owned = owned;
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        if (_owned is not null) await _owned.CommitAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _committed, 1);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            if (_owned is not null)
            {
                if (Volatile.Read(ref _committed) == 0)
                {
                    try
                    {
                        await _owned.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }

                await _owned.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
