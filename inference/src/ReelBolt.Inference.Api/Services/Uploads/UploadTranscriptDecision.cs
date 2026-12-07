using MassTransit;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Inference.Api.Services.Uploads;

/// <summary>How one automatic transcript decision ended.</summary>
public enum UploadTranscriptOutcome
{
    /// <summary>The metered transcript was priced, its credits held and the run queued.</summary>
    Started,

    /// <summary>A transcript of this media is already queued, running or ready: nothing was spent.</summary>
    AlreadyDecided,

    /// <summary>The transcript was not started for a reason recorded as a visible failed kind.</summary>
    Refused,

    /// <summary>The media's length is not known yet; the deferred follow-up tries again later.</summary>
    Pending,

    /// <summary>The decision lost its claim (another replica took it over): it wrote nothing.</summary>
    Abandoned,

    /// <summary>The project or the operator switch is off, or billing is off: the transcript is not considered.</summary>
    Skipped
}

/// <summary>The claimed row and its lease token: every write of the decision must match both.</summary>
public readonly record struct UploadTranscriptFence(Guid RequestId, DateTime ClaimedAt);

/// <summary>
/// The one automatic transcript decision: prices the media's length, checks the workspace's credits, takes the hold and
/// queues the run, and records every refusal as a visible failed kind. It runs under <see cref="UploadTranscriptLock"/>,
/// and a deferred decision also re-asserts its atomic claim before it spends. Shared by the upload path (when the length is
/// already known) and the deferred sweep that runs once the derivative probe has stored it.
/// </summary>
public sealed class UploadTranscriptDecision(
    InferenceApiDbContext db,
    IUploadAnalysisSetting setting,
    IPublishEndpoint publish,
    IInferenceProviderResolver? providers = null,
    IWorkflowCostEstimator? costEstimator = null,
    INonWorkflowChargeService? charges = null,
    ILogger<UploadTranscriptDecision>? logger = null)
{
    private const string NpgsqlProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    /// <summary>The visible refusal when the priced transcript costs more than the workspace can pay.</summary>
    public const string UnaffordableReason =
        "This file's transcript costs more than the workspace has in credits, so it was not started. You were not charged.";

    /// <summary>The visible refusal when the transcript has no price (no provider or an unpriced model).</summary>
    public const string UnpricedReason =
        "We couldn't price this file's transcript, so it was not started. You were not charged.";

    /// <summary>The visible refusal when the organization has no transcription provider of its own and the platform does not serve customers.</summary>
    public static readonly string NoTranscriptionProviderReason =
        $"{NoProviderException.MessageFor(InferenceProviderCapability.Transcription)} You were not charged.";

    /// <summary>The visible refusal when the deferred follow-up never learned the file's length.</summary>
    public const string NotMeasuredReason =
        "We couldn't measure this file's length, so its transcript was not started. You were not charged.";

    /// <summary>The visible reason an uploader whose email is not verified gets no transcript, the same gate the manual route applies.</summary>
    public const string UnverifiedReason =
        "Verify your email address before transcribing this file. You were not charged.";

    /// <summary>The reason a durable pending transcript carries while its media's length is not stored yet.</summary>
    public const string PendingReason =
        "Waiting for this file's length before pricing the transcript.";

    /// <summary>The visible reason a pending transcript is dropped because the project's upload analysis was switched off.</summary>
    public const string SwitchedOffReason =
        "Analysis at upload was switched off, so this transcript was not started. You were not charged.";

    /// <summary>The visible reason a pending transcript is dropped because billing was turned off before its sweep.</summary>
    public const string BillingOffReason =
        "Metered analysis is off for this deployment, so this transcript was not started. You were not charged.";

    private sealed record DecisionResult(UploadTranscriptOutcome Outcome, bool ClaimSettled);

    /// <summary>True when a transcript is metered for this deployment: billing is on and both charge services are present.</summary>
    public bool BillingOn => costEstimator is { BillingEnabled: true } && charges is not null && providers is not null;

    /// <summary>
    /// Decides the transcript of a media file whose length is known, under the file's decision lock. Cancellation
    /// propagates; every other failure is the caller's to swallow. Exactly-once against the existing request rows.
    /// </summary>
    public async Task<UploadTranscriptOutcome> TryStartAsync(
        ProjectFile file, Guid organizationId, string storageKey, double durationSec, Guid? userId, CancellationToken ct)
    {
        if (!BillingOn) return UploadTranscriptOutcome.Skipped;

        await using UploadTranscriptGuard guard = await UploadTranscriptLock.AcquireAsync(db, file.Id, ct);
        DecisionResult result = await DecideAsync(file, organizationId, storageKey, durationSec, userId, fence: null, ct);
        if (result.Outcome != UploadTranscriptOutcome.Abandoned)
            await guard.CommitAsync(ct);
        return result.Outcome;
    }

    /// <summary>
    /// Writes the durable pending transcript row for a media whose length is not stored yet: a restart can still find it,
    /// and the deferred sweep decides it once or records a visible failure at the deadline.
    /// </summary>
    public async Task DeferAsync(
        ProjectFile file, Guid organizationId, string mediaRef, Guid? userId, CancellationToken ct)
    {
        MediaAnalysisRequest pending = MediaAnalysisAccess.NewRequest(
            Guid.NewGuid(), file.ProjectId, organizationId, mediaRef, MediaAnalysisKinds.Transcript, string.Empty,
            userId, DateTime.UtcNow);
        pending.State = MediaAnalysisStates.Pending;
        pending.Reason = PendingReason;
        db.MediaAnalysisRequests.Add(pending);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Decides one CLAIMED transcript under the file's lock. The claimed row is re-read under a row lock, its lease token
    /// must still match, and every later write is fenced on that token; a lost lease abandons without spending or writing.
    /// The claimed row is removed when the transcript starts, marked failed on a refusal, or released to pending when the
    /// length is still unknown. Cancellation propagates.
    /// </summary>
    public async Task<UploadTranscriptOutcome> ProcessClaimedAsync(
        MediaAnalysisRequest claimed, TimeSpan deadline, DateTime now, CancellationToken ct)
    {
        if (claimed.Kind != MediaAnalysisKinds.Transcript || claimed.State != MediaAnalysisStates.Claimed)
            return UploadTranscriptOutcome.AlreadyDecided;

        Guid? fileId = TryParseFileId(claimed.MediaRef);
        if (fileId is not { } id) return UploadTranscriptOutcome.Abandoned;

        await using UploadTranscriptGuard guard = await UploadTranscriptLock.AcquireAsync(db, id, ct);

        if (db.Database.ProviderName == NpgsqlProvider)
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM media_analysis_requests WHERE id = {claimed.Id} FOR UPDATE", ct);

        MediaAnalysisRequest? live = await db.MediaAnalysisRequests.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == claimed.Id, ct);
        if (live is null || live.State != MediaAnalysisStates.Claimed || live.UpdatedAt != claimed.UpdatedAt)
            return UploadTranscriptOutcome.Abandoned;

        UploadTranscriptFence fence = new(live.Id, live.UpdatedAt);
        bool commit = false;
        try
        {
            if (!BillingOn)
            {
                await FailClaimedAsync(fence, BillingOffReason, now, ct);
                commit = true;
                return UploadTranscriptOutcome.Refused;
            }

            ProjectFile? file = await db.ProjectFiles.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(
                f => f.Id == id && f.ProjectId == claimed.ProjectId, ct);
            if (file is null || !UploadDerivativeRequest.IsMediaMimeType(file.MimeType)
                || file.ModerationStatus == FileModerationStatus.Quarantined || file.CsamStatus == CsamScanStatus.Quarantined)
            {
                await FailClaimedAsync(fence, NotMeasuredReason, now, ct);
                commit = true;
                return UploadTranscriptOutcome.Refused;
            }

            if (!await setting.IsOnAsync(claimed.ProjectId, ct))
            {
                await FailClaimedAsync(fence, SwitchedOffReason, now, ct);
                commit = true;
                return UploadTranscriptOutcome.Refused;
            }

            Guid? currentOrganization = await db.Projects
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(p => p.Id == claimed.ProjectId)
                .Select(p => (Guid?)p.OrganizationId)
                .FirstOrDefaultAsync(ct);
            if (currentOrganization is not { } organizationId || organizationId == Guid.Empty)
            {
                await FailClaimedAsync(fence, SwitchedOffReason, now, ct);
                commit = true;
                return UploadTranscriptOutcome.Refused;
            }

            MediaAnalysisAccess.SourceLookup lookup = await MediaAnalysisAccess.FindSourceAsync(
                db, claimed.ProjectId, claimed.MediaRef, ct);
            if (lookup.Source is not { Analysable: true } source)
            {
                await FailClaimedAsync(fence, NotMeasuredReason, now, ct);
                commit = true;
                return UploadTranscriptOutcome.Refused;
            }

            if (source.DurationSec is not double duration || duration <= 0)
            {
                if (now < claimed.CreatedAt + deadline)
                {
                    await ReleaseClaimAsync(fence, now, ct);
                }
                else
                {
                    await FailClaimedAsync(fence, NotMeasuredReason, now, ct);
                }

                commit = true;
                return now < claimed.CreatedAt + deadline
                    ? UploadTranscriptOutcome.Pending
                    : UploadTranscriptOutcome.Refused;
            }

            DecisionResult result = await DecideAsync(
                file, organizationId, source.StorageKey, duration, claimed.RequestedByUserId, fence, ct);
            if (result.Outcome == UploadTranscriptOutcome.Abandoned)
                return result.Outcome;

            if (!result.ClaimSettled)
                await DeleteClaimAsync(fence, ct);
            commit = true;
            return result.Outcome;
        }
        finally
        {
            if (commit) await guard.CommitAsync(CancellationToken.None);
        }
    }

    /// <summary>Records a visible failed transcript kind for the upload path; never publishes a request.</summary>
    public async Task RecordRefusalAsync(
        ProjectFile file, Guid organizationId, string mediaRef, Guid? userId, string reason, CancellationToken ct)
    {
        MediaAnalysisRequest refusal = MediaAnalysisAccess.NewRequest(
            Guid.NewGuid(), file.ProjectId, organizationId, mediaRef, MediaAnalysisKinds.Transcript, string.Empty,
            userId, DateTime.UtcNow);
        refusal.State = MediaAnalysisStates.Failed;
        refusal.Reason = reason;
        db.MediaAnalysisRequests.Add(refusal);
        await db.SaveChangesAsync(ct);
    }

    private async Task<DecisionResult> DecideAsync(
        ProjectFile file, Guid organizationId, string storageKey, double durationSec, Guid? userId,
        UploadTranscriptFence? fence, CancellationToken ct)
    {
        string mediaRef = $"file:{file.Id}";
        DateTime now = DateTime.UtcNow;
        List<MediaAnalysisRequest> existing = await MediaAnalysisAccess.LoadRowsAsync(db, file.ProjectId, mediaRef, ct);
        foreach (MediaAnalysisRequest row in existing.Where(r => r.Kind == MediaAnalysisKinds.Transcript))
            if (await MediaAnalysisAccess.IsReusableAsync(db, row, organizationId, now, ct))
                return new DecisionResult(UploadTranscriptOutcome.AlreadyDecided, ClaimSettled: false);

        TranscriptPrice? price = null;
        try
        {
            price = await TranscriptPriceEstimator.PriceAsync(providers!, charges!, durationSec, organizationId, ct);
        }
        catch (ModelUnpricedException ex)
        {
            logger?.LogInformation(
                "The transcript of project file {ProjectFileId} is not priced ({ExceptionType})", file.Id, ex.GetType().Name);
        }

        if (price is null)
        {
            bool noProvider = providers is { RequiresOwnProviders: true } && await providers.ResolveTranscriptionAsync(null, ct) is null;
            return await RefuseAsync(
                file, organizationId, mediaRef, userId, noProvider ? NoTranscriptionProviderReason : UnpricedReason, fence, now, ct);
        }

        if (price.RequiredMillis > 0 && price.BalanceMillis < price.RequiredMillis)
            return await RefuseAsync(file, organizationId, mediaRef, userId, UnaffordableReason, fence, now, ct);

        if (fence is { } f && !await FenceHoldsAsync(f, ct))
            return new DecisionResult(UploadTranscriptOutcome.Abandoned, ClaimSettled: false);

        MediaAnalysisRequest transcript = MediaAnalysisAccess.NewRequest(
            Guid.NewGuid(), file.ProjectId, organizationId, mediaRef, MediaAnalysisKinds.Transcript, string.Empty, userId, now);
        ChargeHold? hold = null;
        double? heldSeconds = null;
        if (price.RequiredMillis > 0)
        {
            ChargeHold candidate = await charges!.BeginHoldAsync(
                organizationId,
                UsageSource.Editor,
                price.RequiredMillis,
                transcript.Id,
                new CreditLedgerContext(file.ProjectId, Note: "transcript on upload"),
                ct);
            if (!candidate.Allowed)
                return await RefuseAsync(file, organizationId, mediaRef, userId, UnaffordableReason, fence, now, ct);

            transcript.HoldReservationId = candidate.ReservationId;
            transcript.HoldMillis = price.RequiredMillis;
            hold = candidate;
            heldSeconds = price.Seconds;
        }

        Dictionary<string, MediaAnalysisKindState> states = new();
        bool queued = await MediaAnalysisAccess.QueueAsync(
            db, publish, file.ProjectId, organizationId, file.Id, storageKey, language: null,
            [transcript], userId, heldSeconds, states, logger, ct);
        if (!queued)
        {
            await NonWorkflowChargeResults.CloseHoldAsync(charges, hold, null, logger);
            return new DecisionResult(UploadTranscriptOutcome.Refused, ClaimSettled: false);
        }

        return new DecisionResult(UploadTranscriptOutcome.Started, ClaimSettled: false);
    }

    private async Task<DecisionResult> RefuseAsync(
        ProjectFile file, Guid organizationId, string mediaRef, Guid? userId, string reason,
        UploadTranscriptFence? fence, DateTime now, CancellationToken ct)
    {
        if (fence is { } f)
        {
            bool written = await FailClaimedAsync(f, reason, now, ct);
            return new DecisionResult(
                written ? UploadTranscriptOutcome.Refused : UploadTranscriptOutcome.Abandoned, ClaimSettled: written);
        }

        await RecordRefusalAsync(file, organizationId, mediaRef, userId, reason, ct);
        return new DecisionResult(UploadTranscriptOutcome.Refused, ClaimSettled: false);
    }

    private async Task<bool> FenceHoldsAsync(UploadTranscriptFence fence, CancellationToken ct) =>
        await db.MediaAnalysisRequests.AsNoTracking().AnyAsync(
            r => r.Id == fence.RequestId && r.State == MediaAnalysisStates.Claimed && r.UpdatedAt == fence.ClaimedAt, ct);

    private async Task<bool> FailClaimedAsync(UploadTranscriptFence fence, string reason, DateTime now, CancellationToken ct)
    {
        DateTime written = now > fence.ClaimedAt ? now : DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            int updated = await db.MediaAnalysisRequests
                .Where(r => r.Id == fence.RequestId && r.State == MediaAnalysisStates.Claimed
                    && r.UpdatedAt == fence.ClaimedAt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.State, MediaAnalysisStates.Failed)
                    .SetProperty(r => r.Reason, reason)
                    .SetProperty(r => r.UpdatedAt, written), ct);
            return updated == 1;
        }

        MediaAnalysisRequest? row = await db.MediaAnalysisRequests.FirstOrDefaultAsync(r => r.Id == fence.RequestId, ct);
        if (row is null || row.State != MediaAnalysisStates.Claimed || row.UpdatedAt != fence.ClaimedAt) return false;
        row.State = MediaAnalysisStates.Failed;
        row.Reason = reason;
        row.UpdatedAt = written;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> ReleaseClaimAsync(UploadTranscriptFence fence, DateTime now, CancellationToken ct)
    {
        DateTime written = now > fence.ClaimedAt ? now : DateTime.UtcNow;
        if (db.Database.IsRelational())
        {
            int updated = await db.MediaAnalysisRequests
                .Where(r => r.Id == fence.RequestId && r.State == MediaAnalysisStates.Claimed
                    && r.UpdatedAt == fence.ClaimedAt)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.State, MediaAnalysisStates.Pending)
                    .SetProperty(r => r.UpdatedAt, written), ct);
            return updated == 1;
        }

        MediaAnalysisRequest? row = await db.MediaAnalysisRequests.FirstOrDefaultAsync(r => r.Id == fence.RequestId, ct);
        if (row is null || row.State != MediaAnalysisStates.Claimed || row.UpdatedAt != fence.ClaimedAt) return false;
        row.State = MediaAnalysisStates.Pending;
        row.UpdatedAt = written;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task<bool> DeleteClaimAsync(UploadTranscriptFence fence, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            int deleted = await db.MediaAnalysisRequests
                .Where(r => r.Id == fence.RequestId && r.State == MediaAnalysisStates.Claimed
                    && r.UpdatedAt == fence.ClaimedAt)
                .ExecuteDeleteAsync(ct);
            return deleted == 1;
        }

        MediaAnalysisRequest? row = await db.MediaAnalysisRequests.FirstOrDefaultAsync(r => r.Id == fence.RequestId, ct);
        if (row is null || row.State != MediaAnalysisStates.Claimed || row.UpdatedAt != fence.ClaimedAt) return false;
        db.MediaAnalysisRequests.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    public static Guid? TryParseFileId(string? mediaRef) =>
        mediaRef is { Length: > 5 } && mediaRef.StartsWith("file:", StringComparison.Ordinal)
        && Guid.TryParse(mediaRef[5..], out Guid id)
            ? id
            : null;
}
