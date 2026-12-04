using MassTransit;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Uploads;

/// <summary>
/// Asks for the analysis of a freshly uploaded media file when the project chose it (<c>projects.analyze_on_upload</c>)
/// and the operator's switch is on (<c>MediaAnalysis:OnUpload:Enabled</c>). The free kinds are queued without asking.
/// The metered transcript is decided by <see cref="UploadTranscriptDecision"/>: immediately when the media's length is
/// known, otherwise by the deferred follow-up once the derivative probe stores it. An uploader whose email is not
/// verified never gets the transcript, the same gate the manual route applies.
/// </summary>
public interface IUploadAutoAnalysis
{
    /// <summary>
    /// Best effort, after the file row is committed: never fails an upload. Cancellation propagates.
    /// </summary>
    Task RunAsync(ProjectFile file, Guid? userId, CancellationToken ct);
}

/// <inheritdoc />
public sealed class UploadAutoAnalysis(
    InferenceApiDbContext db,
    IUploadAnalysisSetting setting,
    IPublishEndpoint publish,
    UploadTranscriptDecision? transcript = null,
    ICurrentUser? currentUser = null,
    ILogger<UploadAutoAnalysis>? logger = null) : IUploadAutoAnalysis
{
    /// <summary>The free kinds an uploaded video asks for without asking anyone.</summary>
    public static readonly IReadOnlyList<string> VideoFreeKinds =
        [MediaAnalysisKinds.Silence, MediaAnalysisKinds.Shots, MediaAnalysisKinds.Motion, MediaAnalysisKinds.Events, MediaAnalysisKinds.Beats];

    /// <summary>The free kinds an uploaded audio file asks for: the two that do not need a picture.</summary>
    public static readonly IReadOnlyList<string> AudioFreeKinds =
        [MediaAnalysisKinds.Silence, MediaAnalysisKinds.Beats];

    private bool UploaderVerified =>
        currentUser is { IsAuthenticated: true } && EmailVerificationGate.Check(currentUser) is null;

    public async Task RunAsync(ProjectFile file, Guid? userId, CancellationToken ct)
    {
        try
        {
            await RunCoreAsync(file, userId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Could not queue the automatic analysis of project file {ProjectFileId} in project {ProjectId}",
                file.Id,
                file.ProjectId);
        }
    }

    private async Task RunCoreAsync(ProjectFile file, Guid? userId, CancellationToken ct)
    {
        if (!UploadDerivativeRequest.IsMediaMimeType(file.MimeType)) return;
        if (file.ModerationStatus == FileModerationStatus.Quarantined || file.CsamStatus == CsamScanStatus.Quarantined) return;

        Guid? organizationId = await db.Projects
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => p.Id == file.ProjectId)
            .Select(p => (Guid?)p.OrganizationId)
            .FirstOrDefaultAsync(ct);
        if (organizationId is not { } organizationIdValue || organizationIdValue == Guid.Empty) return;
        if (!await setting.IsOnAsync(file.ProjectId, ct)) return;

        string mediaRef = $"file:{file.Id}";
        MediaAnalysisAccess.SourceLookup lookup = await MediaAnalysisAccess.FindSourceAsync(db, file.ProjectId, mediaRef, ct);
        if (lookup.Source is not { Analysable: true } source) return;

        DateTime now = DateTime.UtcNow;
        Guid requestId = Guid.NewGuid();
        List<MediaAnalysisRequest> existing = await MediaAnalysisAccess.LoadRowsAsync(db, file.ProjectId, mediaRef, ct);
        List<MediaAnalysisRequest> fresh = [];

        foreach (string kind in FreeKindsFor(file.MimeType))
        {
            if (await IsReusableAsync(existing, kind, organizationIdValue, now, ct)) continue;
            fresh.Add(MediaAnalysisAccess.NewRequest(requestId, file.ProjectId, organizationIdValue, mediaRef, kind, string.Empty, userId, now, autoUploaded: true));
        }

        if (fresh.Count > 0)
        {
            Dictionary<string, MediaAnalysisKindState> states = new();
            await MediaAnalysisAccess.QueueAsync(
                db, publish, file.ProjectId, organizationIdValue, file.Id, source.StorageKey,
                language: null, fresh, userId, heldSeconds: null, states, logger, ct);
        }

        await DecideTranscriptAsync(file, organizationIdValue, mediaRef, source, userId, ct);
    }

    private async Task DecideTranscriptAsync(
        ProjectFile file, Guid organizationId, string mediaRef, MediaAnalysisAccess.Source source, Guid? userId, CancellationToken ct)
    {
        if (transcript is null || !transcript.BillingOn) return;

        if (!UploaderVerified)
        {
            await transcript.RecordRefusalAsync(
                file, organizationId, mediaRef, userId, UploadTranscriptDecision.UnverifiedReason, ct);
        }
        else if (source.DurationSec is double duration && duration > 0)
        {
            await transcript.TryStartAsync(file, organizationId, source.StorageKey, duration, userId, ct);
        }
        else
        {
            await transcript.DeferAsync(file, organizationId, mediaRef, userId, ct);
        }
    }

    private IReadOnlyList<string> FreeKindsFor(string? mimeType) =>
        UploadDerivativeRequest.IsVideoMimeType(mimeType) ? VideoFreeKinds : AudioFreeKinds;

    private async Task<bool> IsReusableAsync(
        IReadOnlyList<MediaAnalysisRequest> existing, string kind, Guid organizationId, DateTime now, CancellationToken ct)
    {
        MediaAnalysisRequest? current = existing.Where(r => r.Kind == kind && r.Language.Length == 0)
            .OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        return current is not null && await MediaAnalysisAccess.IsReusableAsync(db, current, organizationId, now, ct);
    }
}
