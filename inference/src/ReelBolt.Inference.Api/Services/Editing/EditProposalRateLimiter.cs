using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Inference.Api.Services.Workflows;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>Knobs for AI-assist proposals (<c>EditorProposals:*</c>).</summary>
public sealed class EditProposalOptions
{
    public const string SectionName = "EditorProposals";

    /// <summary>Proposals one user may ask for per project in a rolling hour (like <c>GraphicDesign:MaxPerHourPerUserProject</c>).</summary>
    public int MaxPerHourPerUserProject { get; set; } = 20;

    /// <summary>Wall clock (seconds) of one background proposal job; past it the model call is cancelled, the hold released and nothing charged.</summary>
    public double TimeoutSeconds { get; set; } = 300;

    /// <summary>Wall clock (seconds) of the synchronous route; must answer before the 120 s nginx location and the 100 s Cloudflare cut (pre-work runs before the bound).</summary>
    public double SyncTimeoutSeconds { get; set; } = 75;

    /// <summary>A background job nobody polled for this long (seconds) is cancelled (the tab was closed) and its hold released.</summary>
    public double AbandonAfterSeconds { get; set; } = 45;

    /// <summary>How long (seconds) a finished job's answer can still be read.</summary>
    public double ResultRetentionSeconds { get; set; } = 600;

    /// <summary>Background jobs one user may have running at once.</summary>
    public int MaxRunningPerUser { get; set; } = 3;

    /// <summary>Background jobs running at once store-wide (plus reserved slots); finished results do not count. Over it new ones are refused.</summary>
    public int MaxJobs { get; set; } = 500;

    /// <summary>Jobs one user may have stored at once (running and finished); the oldest delivered results are evicted first.</summary>
    public int MaxStoredPerUser { get; set; } = 10;

    /// <summary>How long (seconds) a delivered (or released) result is kept, so a re-read after a network blip still works.</summary>
    public double DeliveredRetentionSeconds { get; set; } = 60;

    /// <summary>How long (hours) a delivered proposal waits as a pending change set before it expires undecided.</summary>
    public double ChangeSetPendingHours { get; set; } = 168;

    /// <summary>How long (days) a decided, failed or expired change set row is kept before the sweep deletes it.</summary>
    public double ChangeSetRetentionDays { get; set; } = 30;

    /// <summary>How often (seconds) the change-set sweep runs.</summary>
    public double ChangeSetSweepSeconds { get; set; } = 300;

    /// <summary>A running change set not touched for this many seconds beyond the job timeout and abandon window has lost its worker.</summary>
    public double ChangeSetOrphanGraceSeconds { get; set; } = 60;
}

/// <summary>The state of one user+project window: how many proposals were asked in the last hour and, when full, the wait.</summary>
public sealed record EditProposalRateState(int Used, int Limit, int RetryAfterSeconds)
{
    public bool Full => Used >= Limit;

    /// <summary>The plain refusal sentence (no codes, no jargon).</summary>
    public string Message =>
        $"Suggestion limit reached: {Used} of {Limit} suggestions in this project in the last hour. Try again in {RunRateRefusal.Wait(RetryAfterSeconds)}.";
}

/// <summary>
/// Rolling-hour cap on proposals per user+project, counted from <c>edit_timeline_change_sets</c> so every API replica sees the
/// same count and a restart forgets nothing. Each attempt that reaches the model call writes one row (a background job its
/// Running row, a synchronous call an Expired "counted attempt" record), so a refused (402/429) or invalid request never uses
/// a slot. The count-and-insert runs under a per-user advisory lock on PostgreSQL, so two replicas cannot both take the last slot.
/// </summary>
public class EditProposalRateLimiter
{
    private readonly IOptions<EditProposalOptions> _options;
    private readonly TimeProvider _clock;

    public EditProposalRateLimiter(IOptions<EditProposalOptions> options, TimeProvider? clock = null)
    {
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    private int Limit => Math.Max(1, _options.Value.MaxPerHourPerUserProject);

    /// <summary>The current state without counting anything (used by the estimate and the early check).</summary>
    public virtual async Task<EditProposalRateState> PeekAsync(InferenceApiDbContext db, Guid user, Guid project, CancellationToken ct) =>
        await SnapshotAsync(db, user, project, ct);

    /// <summary>
    /// Counts one proposal when the window has room (writing <paramref name="row"/>); otherwise answers the full state and writes nothing.
    /// For a background job (<paramref name="maxRunning"/> above 0) the running-jobs limit is checked in the same locked step: jobs of this
    /// user running on OTHER replicas plus <paramref name="mineRunning"/> (this process's, counting this one) may not exceed it, so two
    /// replicas cannot both admit the last slot. The lock is per user (the running limit spans projects).
    /// </summary>
    public virtual async Task<(bool Acquired, EditProposalRateState State, bool Busy)> TryAcquireAsync(
        InferenceApiDbContext db, EditTimelineChangeSet row, CancellationToken ct, int mineRunning = 0, int maxRunning = 0, double staleSeconds = 0)
    {
        row.CreatedAt = row.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx =
            db.Database.IsRelational() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        if (tx is not null)
        {
            long key = BitConverter.ToInt64(row.UserId.ToByteArray(), 0) ^ BitConverter.ToInt64(row.UserId.ToByteArray(), 8);
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);
        }

        EditProposalRateState state = await SnapshotAsync(db, row.UserId, row.ProjectId, ct);
        if (state.Full) return (false, state, false);
        if (maxRunning > 0
            && await EditChangeSets.CountRunningElsewhereAsync(db, row.UserId, row.CreatedAt, staleSeconds, ct) + mineRunning > maxRunning)
        {
            return (false, state, true);
        }

        db.EditTimelineChangeSets.Add(row);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return (true, state with { Used = state.Used + 1 }, false);
    }

    private async Task<EditProposalRateState> SnapshotAsync(InferenceApiDbContext db, Guid user, Guid project, CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        DateTime since = now.AddHours(-1);
        IQueryable<DateTime> window = db.EditTimelineChangeSets.AsNoTracking()
            .Where(c => c.UserId == user && c.ProjectId == project && c.CreatedAt > since)
            .Select(c => c.CreatedAt);
        int used = await window.CountAsync(ct);
        int retry = 0;
        if (used > 0)
        {
            DateTime oldest = await window.OrderBy(d => d).FirstAsync(ct);
            retry = Math.Max(1, (int)Math.Ceiling((oldest.AddHours(1) - now).TotalSeconds));
        }

        return new EditProposalRateState(used, Limit, retry);
    }
}
