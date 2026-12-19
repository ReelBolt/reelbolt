using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed record StagedSourcePage(int Deleted, DateTime? NextCursor);

public sealed class DeviceCloudJobProcessor(
    InferenceApiDbContext db,
    IInferenceProviderResolver providers,
    ISpeechSynthesisClientFactory speechClients,
    IVideoGenerationClientFactory videoClients,
    IFileStorageService storage,
    IOptions<DeviceCloudOptions> options,
    ILogger<DeviceCloudJobProcessor> logger,
    INonWorkflowChargeService? charges = null,
    TimeProvider? clock = null,
    IImageClientFactory? imageClients = null)
{
    public const string ResultCategory = "outputFiles";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly string _workerId = Guid.NewGuid().ToString("N");

    public async Task StepAsync(Guid jobId, CancellationToken ct)
    {
        DeviceCloudJob? job = await db.DeviceCloudJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return;
        await db.Entry(job).ReloadAsync(ct);
        if (!DeviceCloudJobStates.IsOpen(job.State)) return;

        DeviceCloudWork? work = DeviceCloudWork.Read(job.RequestJson);
        if (work is null)
        {
            await FailAsync(job, DeviceCloudCodes.RequestInvalid, "The request could not be read, so nothing was charged.", ct);
            return;
        }

        try
        {
            if (job.Capability == DeviceCloudCapabilities.Speech) await RunSpeechAsync(job, work, ct);
            else if (job.Capability == DeviceCloudCapabilities.Image) await RunImageAsync(job, work, ct);
            else await StepVideoAsync(job, work, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            await FailAsync(job, DeviceCloudCodes.ProviderTimedOut, "The provider took too long. No credits were charged.", ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Device cloud job {JobId} ({Capability}) failed", job.Id, job.Capability);
            await FailAsync(job, DeviceCloudCodes.ProviderFailed, "The provider could not finish this job. No credits were charged.", ct);
        }
    }

    public async Task<int> ReconcileHoldsAsync(CancellationToken ct)
    {
        DateTime cutoff = _clock.GetUtcNow().UtcDateTime - options.Value.HoldReconcileAfter;
        List<DeviceCloudJob> stuck = await db.DeviceCloudJobs
            .Where(j => !j.HoldClosed && j.CompletedAt != null && j.CompletedAt < cutoff
                && (j.State == DeviceCloudJobStates.Succeeded || j.State == DeviceCloudJobStates.Failed || j.State == DeviceCloudJobStates.Cancelled))
            .OrderBy(j => j.CompletedAt)
            .Take(50)
            .ToListAsync(ct);
        foreach (DeviceCloudJob job in stuck)
        {
            try
            {
                await DeviceCloudHolds.CloseAsync(db, charges, job, logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not close the hold of device cloud job {JobId}; retrying next sweep", job.Id);
            }
        }

        return stuck.Count;
    }

    public async Task<int> DeleteExpiredResultsAsync(CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        List<DeviceCloudJob> expired = await db.DeviceCloudJobs
            .Where(j => j.State == DeviceCloudJobStates.Succeeded && j.ResultStorageKey != null && j.ResultDeletedAt == null && j.ResultExpiresAt != null && j.ResultExpiresAt < now)
            .OrderBy(j => j.ResultExpiresAt)
            .Take(50)
            .ToListAsync(ct);
        foreach (DeviceCloudJob job in expired)
        {
            try
            {
                await storage.DeleteAsync(job.Id, job.ResultStorageKey!, ct);
                job.ResultDeletedAt = now;
                await CommitAsync(job, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not delete the result of device cloud job {JobId}; retrying next sweep", job.Id);
            }
        }

        return expired.Count;
    }

    public async Task<int> DeleteStagedSourcesAsync(CancellationToken ct) => (await SweepStagedSourcesAsync(null, ct)).Deleted;

    public async Task<StagedSourcePage> SweepStagedSourcesAsync(DateTime? after, CancellationToken ct)
    {
        DateTime cutoff = _clock.GetUtcNow().UtcDateTime - options.Value.HoldReconcileAfter;
        int batch = Math.Clamp(options.Value.StagedSourceSweepBatch, 1, 1000);
        List<DeviceCloudJob> page = await FinishedImageJobs(db, cutoff, after).Take(batch).ToListAsync(ct);
        int deleted = 0;
        foreach (DeviceCloudJob job in page)
        {
            if (DeviceCloudWork.Read(job.RequestJson) is not { SourceKey: { } key } work) continue;
            try
            {
                await storage.DeleteAsync(job.Id, key, ct);
                job.RequestJson = (work with { SourceKey = null }).ToJson();
                await CommitAsync(job, ct);
                deleted++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not delete the staged source of device cloud job {JobId}; retrying next cycle", job.Id);
            }
        }

        DateTime? next = page.Count < batch ? null : page[^1].CompletedAt;
        return new StagedSourcePage(deleted, next);
    }

    public static IQueryable<DeviceCloudJob> FinishedImageJobs(InferenceApiDbContext db, DateTime cutoff, DateTime? after) =>
        db.DeviceCloudJobs
            .Where(j => j.Capability == DeviceCloudCapabilities.Image && j.CompletedAt != null && j.CompletedAt < cutoff
                && (after == null || j.CompletedAt > after))
            .OrderBy(j => j.CompletedAt)
            .ThenBy(j => j.Id);

    private async Task RunSpeechAsync(DeviceCloudJob job, DeviceCloudWork work, CancellationToken ct)
    {
        if (!await ClaimAsync(job, ct)) return;
        if (work.ProjectVoiceId is { } voiceId
            && (await DeviceCloudVoices.UsableAsync(db, job.OrganizationId, voiceId, _clock.GetUtcNow().UtcDateTime, ct))?.RemoteVoiceId != work.VoiceId)
        {
            await FailAsync(job, DeviceCloudCodes.VoiceNotAllowed, "That voice is no longer available, so nothing was charged.", ct);
            return;
        }

        ResolvedSpeechSynthesisProvider? provider = await providers.ResolveSpeechSynthesisAsync(work.ProviderId, ct);
        if (provider is null)
        {
            await FailAsync(job, DeviceCloudCodes.ProviderNotConfigured, "ReelBolt cloud has no voice provider set up right now.", ct);
            return;
        }

        if (!await MarkProviderCallAsync(job, ct)) return;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.SpeechTimeout);
        SynthesizedSpeech speech = await speechClients.Get(provider).SynthesizeAsync(
            new SpeechRequest(work.Text!, work.VoiceId, null, null, work.Language), timeout.Token);
        await using Stream wav = speech.Wav;
        await using TempResult result = await TempResult.CopyAsync(wav, ct);
        await CompleteAsync(job, result, speech.ContentType, WavSeconds(result.Stream), "speech.wav", ct);
    }

    private async Task RunImageAsync(DeviceCloudJob job, DeviceCloudWork work, CancellationToken ct)
    {
        bool editing = work.ImageMode == DeviceCloudImages.EditMode;
        if (editing && work.SourceKey is null)
        {
            if (_clock.GetUtcNow().UtcDateTime - job.CreatedAt >= options.Value.UploadLease)
                await FailAsync(job, DeviceCloudCodes.ImageSourceInvalid, "The source picture was never stored, so nothing was charged.", ct);
            return;
        }

        if (!await ClaimAsync(job, ct)) return;
        ResolvedImageProvider? provider = editing
            ? await providers.ResolveImageEditAsync(work.ProviderId, ct)
            : await providers.ResolveImageGenerationAsync(work.ProviderId, ct);
        if (provider is null || imageClients is null)
        {
            await FailAsync(job, DeviceCloudCodes.ProviderNotConfigured, "ReelBolt cloud has no image provider set up right now.", ct);
            return;
        }

        string? sourceUri = null;
        if (editing)
        {
            sourceUri = work.SourceKey is null ? null : await DeviceCloudImages.ReadDataUriAsync(storage, job.Id, work.SourceKey, ct);
            if (sourceUri is null)
            {
                await FailAsync(job, DeviceCloudCodes.ImageSourceInvalid, "The source picture is no longer available, so nothing was charged.", ct);
                return;
            }
        }

        if (!await MarkProviderCallAsync(job, ct)) return;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Value.ImageTimeout);
        IImageClient client = imageClients.Get(provider);
        using IDisposable usage = UsageScope.Begin(job.OrganizationId, null, null, null, job.UserId, UsageSource.Editor);
        GeneratedImageSet set = editing
            ? await client.EditAsync(
                new ImageEditRequest(work.Model, work.Prompt!, sourceUri!, work.AspectRatio)
                {
                    NoVendorRetention = true,
                    ExpectedOutputPixels = work.ExpectedPixels
                },
                timeout.Token)
            : await client.GenerateAsync(
                new ImageGenerationRequest(work.Model, work.Prompt!, work.AspectRatio, Count: 1)
                {
                    ExpectedOutputPixels = work.ExpectedPixels
                },
                timeout.Token);
        long metered = UsageScope.Current?.SawUnpricedPlatformUsage == true
            ? Math.Max(UsageScope.RunningCreditsMillis, job.HoldMillis)
            : UsageScope.RunningCreditsMillis;
        GeneratedImage? image = set.Images.FirstOrDefault();
        if (image is null || image.Bytes.Length == 0)
        {
            await FailAsync(job, DeviceCloudCodes.ResultMissing, "The provider finished without a picture. No credits were charged.", ct);
            return;
        }

        string type = DeviceCloudImages.SniffResult(image.Bytes);
        await using TempResult result = await TempResult.CopyAsync(new MemoryStream(image.Bytes), ct);
        bool meteringFailed = metered <= 0 || (work.SizePriced && OutputSizePricing.MeasuredPixels(set.Images) is null);
        await CompleteAsync(job, result, type, null, DeviceCloudImages.FileNameFor(type), ct, Math.Min(meteringFailed ? Math.Max(metered, job.HoldMillis) : metered, Math.Max(work.AcceptedMillis ?? job.HoldMillis, job.HoldMillis)));
    }

    private async Task StepVideoAsync(DeviceCloudJob job, DeviceCloudWork work, CancellationToken ct)
    {
        bool unsubmitted = string.IsNullOrEmpty(job.RemoteJobId) || job.RemoteJobId == DeviceCloudJobStates.ProviderCallMarker;
        if (unsubmitted && !await ClaimAsync(job, ct)) return;

        ResolvedVideoGenerationProvider? provider = await providers.ResolveVideoGenerationAsync(work.ProviderId, ct);
        if (provider is null)
        {
            await FailAsync(job, DeviceCloudCodes.ProviderNotConfigured, "ReelBolt cloud has no video provider set up right now.", ct);
            return;
        }

        IVideoGenerationClient client = videoClients.Get(provider);
        if (unsubmitted)
        {
            if (!await MarkProviderCallAsync(job, ct)) return;
            ExternalJobHandle handle = await client.SubmitAsync(
                new VideoGenerationRequest(work.Model, work.Prompt!, work.DurationSec, work.Resolution!, work.AspectRatio!)
                {
                    NoVendorRetention = true
                },
                ct);
            job.RemoteJobId = handle.RemoteJobId;
            job.LeaseExpiresAt = _clock.GetUtcNow().UtcDateTime;
            job.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            await CommitAsync(job, ct);
            return;
        }

        ExternalJobStatus status;
        try
        {
            status = await client.PollAsync(new ExternalJobHandle(job.RemoteJobId), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await KeepOpenAfterTransientErrorAsync(job, ex, "poll", ct);
            return;
        }

        switch (status.State)
        {
            case ExternalJobState.Succeeded when !string.IsNullOrWhiteSpace(status.DownloadUrl):
                if (!await ClaimCompletionAsync(job, ct)) return;
                TempResult clip;
                try
                {
                    await using Stream video = await client.DownloadAsync(status.DownloadUrl, ct);
                    clip = await TempResult.CopyAsync(video, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    job.ClaimedBy = _workerId + DeviceCloudJobStates.ProviderCalledSuffix;
                    job.LeaseExpiresAt = _clock.GetUtcNow().UtcDateTime;
                    await KeepOpenAfterTransientErrorAsync(job, ex, "download", ct);
                    return;
                }

                await using (clip)
                {
                    await CompleteAsync(job, clip, "video/mp4", work.DurationSec, "clip.mp4", ct);
                }

                return;
            case ExternalJobState.Succeeded:
                await FailAsync(job, DeviceCloudCodes.ResultMissing, "The provider finished without a clip. No credits were charged.", ct);
                return;
            case ExternalJobState.Failed:
            case ExternalJobState.Cancelled:
                logger.LogInformation("Device cloud job {JobId} ended at the provider: {Reason}", job.Id, status.FailureReason);
                await FailAsync(job, DeviceCloudCodes.ProviderFailed, "The provider could not make this clip. No credits were charged.", ct);
                return;
        }

        if (_clock.GetUtcNow().UtcDateTime - job.CreatedAt > options.Value.VideoTimeout)
        {
            await FailAsync(job, DeviceCloudCodes.ProviderTimedOut, "The clip took too long. No credits were charged.", ct);
            return;
        }

        job.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await CommitAsync(job, ct);
    }

    private async Task KeepOpenAfterTransientErrorAsync(DeviceCloudJob job, Exception error, string stage, CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        if (now - job.CreatedAt > options.Value.VideoTimeout)
        {
            logger.LogWarning(error, "Device cloud job {JobId} could not {Stage} before the deadline", job.Id, stage);
            await FailAsync(job, DeviceCloudCodes.ProviderTimedOut, "The clip took too long. No credits were charged.", ct);
            return;
        }

        logger.LogWarning(error, "Device cloud job {JobId} hit a transient error during {Stage}; it stays open and retries", job.Id, stage);
        job.UpdatedAt = now;
        await CommitAsync(job, ct);
    }

    private async Task<bool> ClaimAsync(DeviceCloudJob job, CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        bool wasQueued = job.State == DeviceCloudJobStates.Queued;
        if (!wasQueued && job.LeaseExpiresAt is { } lease && lease > now) return false;
        job.State = DeviceCloudJobStates.Running;
        job.ClaimedBy = _workerId;
        job.LeaseExpiresAt = now + options.Value.ClaimLease;
        job.UpdatedAt = now;
        if (!await CommitAsync(job, ct) || job.State != DeviceCloudJobStates.Running || job.ClaimedBy != _workerId) return false;
        if (wasQueued) return true;
        bool called = !string.IsNullOrEmpty(job.RemoteJobId);
        await FailAsync(
            job, DeviceCloudCodes.JobInterrupted,
            called
                ? "The job was interrupted after the provider had started, so the credits were charged."
                : "The job was interrupted before the provider started. No credits were charged.",
            ct, called ? job.HoldMillis : null);
        return false;
    }

    private async Task<bool> RenewLeaseAsync(DeviceCloudJob job, CancellationToken ct)
    {
        job.LeaseExpiresAt = _clock.GetUtcNow().UtcDateTime + options.Value.UploadLease;
        return await CommitAsync(job, ct) && DeviceCloudJobStates.IsOpen(job.State);
    }

    private async Task<bool> ClaimCompletionAsync(DeviceCloudJob job, CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        string mine = _workerId + DeviceCloudJobStates.FinishingSuffix;
        if (job.ClaimedBy != mine && job.LeaseExpiresAt is { } lease && lease > now) return false;
        job.ClaimedBy = mine;
        job.LeaseExpiresAt = now + options.Value.UploadLease;
        job.UpdatedAt = now;
        return await CommitAsync(job, ct) && job.ClaimedBy == mine && DeviceCloudJobStates.IsOpen(job.State);
    }

    private async Task<bool> MarkProviderCallAsync(DeviceCloudJob job, CancellationToken ct)
    {
        job.RemoteJobId = DeviceCloudJobStates.ProviderCallMarker;
        job.LeaseExpiresAt = _clock.GetUtcNow().UtcDateTime + options.Value.UploadLease;
        job.ClaimedBy = _workerId + DeviceCloudJobStates.ProviderCalledSuffix;
        job.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        return await CommitAsync(job, ct) && DeviceCloudJobStates.IsOpen(job.State);
    }

    private async Task<bool> CommitAsync(DeviceCloudJob job, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(job).ReloadAsync(CancellationToken.None);
            return false;
        }
    }

    private async Task<bool> StillOpenAsync(DeviceCloudJob job, CancellationToken ct)
    {
        await db.Entry(job).ReloadAsync(ct);
        return DeviceCloudJobStates.IsOpen(job.State);
    }

    private async Task CompleteAsync(
        DeviceCloudJob job, TempResult result, string contentType, double? durationSec, string fileName, CancellationToken ct,
        long? chargedMillis = null)
    {
        if (!await StillOpenAsync(job, ct)) return;
        if (!await RenewLeaseAsync(job, ct)) return;
        result.Stream.Position = 0;
        StoredFileObject stored = await storage.UploadAsync(
            job.Id, Guid.NewGuid(), result.Stream, fileName, contentType, null, ct, ResultCategory);
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        job.State = DeviceCloudJobStates.Succeeded;
        job.CreditsChargedMillis = chargedMillis ?? job.HoldMillis;
        job.ResultStorageKey = stored.StorageKey;
        job.ContentType = contentType;
        job.SizeBytes = result.Stream.Length;
        job.DurationSec = durationSec;
        job.UpdatedAt = now;
        job.CompletedAt = now;
        job.ResultExpiresAt = now + options.Value.ResultRetention;
        if (!await CommitAsync(job, CancellationToken.None))
        {
            await DiscardUploadAsync(job.Id, stored.StorageKey);
            return;
        }

        await DeviceCloudHolds.CloseAsync(db, charges, job, logger);
        await DeviceCloudImages.DeleteSourceAsync(storage, DeviceCloudWork.Read(job.RequestJson), job.Id, logger);
    }

    private async Task FailAsync(DeviceCloudJob job, string code, string message, CancellationToken ct, long? chargedMillis = null)
    {
        if (!await StillOpenAsync(job, ct)) return;
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        job.State = DeviceCloudJobStates.Failed;
        job.CreditsChargedMillis = chargedMillis ?? 0;
        job.ErrorCode = code;
        job.Message = message;
        job.UpdatedAt = now;
        job.CompletedAt = now;
        if (!await CommitAsync(job, CancellationToken.None)) return;
        await DeviceCloudHolds.CloseAsync(db, charges, job, logger);
        await DeviceCloudImages.DeleteSourceAsync(storage, DeviceCloudWork.Read(job.RequestJson), job.Id, logger);
    }

    private async Task DiscardUploadAsync(Guid jobId, string storageKey)
    {
        try
        {
            await storage.DeleteAsync(jobId, storageKey, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not remove the discarded result of device cloud job {JobId}", jobId);
        }
    }

    private static double? WavSeconds(Stream stream)
    {
        if (stream.Length < 44) return null;
        Span<byte> header = stackalloc byte[44];
        stream.Position = 0;
        stream.ReadExactly(header);
        stream.Position = 0;
        if (!header[..4].SequenceEqual("RIFF"u8)) return null;
        uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(header[28..32]);
        return byteRate == 0 ? null : Math.Round((stream.Length - 44d) / byteRate, 2);
    }

    private sealed class TempResult : IAsyncDisposable
    {
        private TempResult(FileStream stream) => Stream = stream;

        public Stream Stream { get; }

        public static async Task<TempResult> CopyAsync(Stream source, CancellationToken ct)
        {
            FileStream file = new(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            await source.CopyToAsync(file, ct);
            file.Position = 0;
            return new TempResult(file);
        }

        public ValueTask DisposeAsync() => Stream.DisposeAsync();
    }
}
