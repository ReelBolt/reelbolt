using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed record DeviceCloudVoice(string? VendorId, Guid? ProjectVoiceId);

public sealed record DeviceCloudPriced(
    DeviceCloudWork Work, string Capability, long Millis, bool BillingEnabled, long? AvailableMillis,
    DeviceCloudImageSource? Source = null);

public sealed class DeviceCloudService(
    InferenceApiDbContext db,
    IInferenceProviderResolver providers,
    IVideoGenerationClientFactory videoClients,
    IOrganizationEntitlements entitlements,
    DeviceCloudRateLimiter limiter,
    DeviceCloudJobSignal signal,
    IOptions<DeviceCloudOptions> options,
    ILogger<DeviceCloudService> logger,
    INonWorkflowChargeService? charges = null,
    IContentModerationGate? moderation = null,
    TimeProvider? clock = null,
    IFileStorageService? storage = null,
    IModerationMediaSampler? sampler = null,
    DeviceCloudModerationVerdicts? verdicts = null)
{
    private const string WavFormat = "wav";
    private const double CreditTolerance = 0.0005;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private static double Credits(long millis) => Math.Round(millis / 1000.0, 3);

    public async Task<DeviceCloudAccountResponse> AccountAsync(DeviceContext device, CancellationToken ct)
    {
        OrganizationEntitlementSet plan = await entitlements.GetAsync(device.OrganizationId, ct);
        bool billing = charges is { Options.Enabled: true };
        long? available = billing ? await charges!.GetAvailableMillisAsync(device.OrganizationId, ct) : null;
        string name = plan.Tier.Length == 0 ? plan.Tier : char.ToUpperInvariant(plan.Tier[0]) + plan.Tier[1..];
        return new DeviceCloudAccountResponse(
            billing,
            new DeviceCloudPlan(plan.Tier, name),
            available is { } millis ? Credits(Math.Max(0, millis)) : null,
            new DeviceCloudFeatureFlags(true, plan.VideoGenAllowed, true));
    }

    public async Task<DeviceCloudOutcome<DeviceCloudEstimateResponse>> EstimateSpeechAsync(
        DeviceContext device, SpeechRequestBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudEstimateResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Estimate) is { } limited) return Refused<DeviceCloudEstimateResponse>(limited);
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceSpeechAsync(device, body, ct);
        return priced.Refusal is { } refusal ? Refused<DeviceCloudEstimateResponse>(refusal) : Of(await EstimateOfAsync(device, priced.Value!, ct));
    }

    public async Task<DeviceCloudOutcome<DeviceCloudEstimateResponse>> EstimateVideoAsync(
        DeviceContext device, VideoRequestBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudEstimateResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Estimate) is { } limited) return Refused<DeviceCloudEstimateResponse>(limited);
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceVideoAsync(device, body, ct);
        return priced.Refusal is { } refusal ? Refused<DeviceCloudEstimateResponse>(refusal) : Of(await EstimateOfAsync(device, priced.Value!, ct));
    }

    public async Task<DeviceCloudOutcome<DeviceCloudEstimateResponse>> EstimateImageAsync(
        DeviceContext device, ImageRequestBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudEstimateResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Estimate) is { } limited) return Refused<DeviceCloudEstimateResponse>(limited);
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceImageAsync(device, body, ct);
        return priced.Refusal is { } refusal ? Refused<DeviceCloudEstimateResponse>(refusal) : Of(await EstimateOfAsync(device, priced.Value!, ct));
    }

    public async Task<DeviceCloudOutcome<DeviceCloudStartedResponse>> StartImageAsync(
        DeviceContext device, ImageStartBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudStartedResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Start) is { } limited) return Refused<DeviceCloudStartedResponse>(limited);
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceImageAsync(
            device, new ImageRequestBody(body.Mode, body.Prompt, body.AspectRatio, body.SourceImage), ct);
        return priced.Refusal is { } refusal
            ? Refused<DeviceCloudStartedResponse>(refusal)
            : await StartAsync(device, priced.Value!, body.AcceptCredits, ct);
    }

    public async Task<DeviceCloudOutcome<DeviceCloudStartedResponse>> StartSpeechAsync(
        DeviceContext device, SpeechStartBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudStartedResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Start) is { } limited) return Refused<DeviceCloudStartedResponse>(limited);
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceSpeechAsync(
            device, new SpeechRequestBody(body.Text, body.VoiceId, body.Language, body.Format), ct);
        return priced.Refusal is { } refusal
            ? Refused<DeviceCloudStartedResponse>(refusal)
            : await StartAsync(device, priced.Value!, body.AcceptCredits, ct);
    }

    public async Task<DeviceCloudOutcome<DeviceCloudStartedResponse>> StartVideoAsync(
        DeviceContext device, VideoStartBody body, CancellationToken ct)
    {
        if (charges is null) return Refused<DeviceCloudStartedResponse>(CreditsUnavailable());
        if (RateRefusal(device, DeviceCloudRateKind.Start) is { } limited) return Refused<DeviceCloudStartedResponse>(limited);
        OrganizationEntitlementSet plan = await entitlements.GetAsync(device.OrganizationId, ct);
        if (!plan.VideoGenAllowed) return Refused<DeviceCloudStartedResponse>(PlanRefusal());
        DeviceCloudOutcome<DeviceCloudPriced> priced = await PriceVideoAsync(
            device, new VideoRequestBody(body.Prompt, body.DurationSec, body.Resolution, body.AspectRatio), ct);
        if (priced.Refusal is { } refusal) return Refused<DeviceCloudStartedResponse>(refusal);
        return ResolutionRefusal(plan, priced.Value!.Work.Resolution) is { } tooTall
            ? Refused<DeviceCloudStartedResponse>(tooTall)
            : await StartAsync(device, priced.Value!, body.AcceptCredits, ct);
    }

    public async Task<DeviceCloudJob?> FindAsync(DeviceContext device, Guid jobId, CancellationToken ct) =>
        await db.DeviceCloudJobs.FirstOrDefaultAsync(
            j => j.Id == jobId && j.DeviceId == device.DeviceId && j.OrganizationId == device.OrganizationId, ct);

    public static DeviceCloudJobResponse Describe(DeviceCloudJob job) => new(
        job.State, job.ErrorCode, job.Message, job.ContentType, job.SizeBytes, job.DurationSec,
        job.State == DeviceCloudJobStates.Succeeded || job.CreditsChargedMillis > 0 ? Credits(job.CreditsChargedMillis) : null);

    public async Task<DeviceCloudJob> CancelAsync(DeviceCloudJob job, CancellationToken ct)
    {
        while (DeviceCloudJobStates.IsOpen(job.State))
        {
            bool started = job.State == DeviceCloudJobStates.Running && !string.IsNullOrEmpty(job.RemoteJobId);
            DateTime now = _clock.GetUtcNow().UtcDateTime;
            string message = started
                ? "The job was cancelled after the provider had started, so the credits were charged."
                : "The job was cancelled. No credits were charged.";
            bool cancelled = await CancelByTokenAsync(job, started, message, now, ct);
            if (!cancelled) continue;
            await DeviceCloudHolds.CloseAsync(db, charges, job, logger);
            await DeviceCloudImages.DeleteSourceAsync(storage, DeviceCloudWork.Read(job.RequestJson), job.Id, logger);
        }

        return job;
    }

    private async Task<bool> CancelByTokenAsync(DeviceCloudJob job, bool started, string message, DateTime now, CancellationToken ct)
    {
        job.State = DeviceCloudJobStates.Cancelled;
        job.CreditsChargedMillis = started ? job.HoldMillis : 0;
        job.Message = message;
        job.UpdatedAt = now;
        job.CompletedAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(job).ReloadAsync(ct);
            return false;
        }
    }

    private async Task<DeviceCloudOutcome<DeviceCloudStartedResponse>> StartAsync(
        DeviceContext device, DeviceCloudPriced priced, double? acceptCredits, CancellationToken ct)
    {
        double credits = Credits(priced.Millis);
        if (acceptCredits is not { } accepted || accepted + CreditTolerance < credits)
        {
            return Refused<DeviceCloudStartedResponse>(new DeviceCloudRefusal(
                StatusCodes.Status409Conflict,
                DeviceCloudCodes.EstimateNotAccepted,
                $"This will cost about {credits:0.###} credits. Accept the estimate to go ahead.",
                new Dictionary<string, object?> { ["credits"] = credits }));
        }

        if (await OpenJobsRefusalAsync(device, ct) is { } tooMany) return Refused<DeviceCloudStartedResponse>(tooMany);
        if (priced.Capability != DeviceCloudCapabilities.Image && await ModerationRefusalAsync(device, priced.Work, ct) is { } blocked) return Refused<DeviceCloudStartedResponse>(blocked);

        Guid jobId = Guid.NewGuid();
        ChargeHold hold = await charges!.BeginHoldAsync(
            device.OrganizationId, UsageSource.Editor, priced.Millis, jobId,
            new CreditLedgerContext(Note: $"device cloud {priced.Capability}"), ct);
        if (!hold.Allowed) return Refused<DeviceCloudStartedResponse>(HoldRefusal(hold));

        DeviceCloudWork work = priced.Work with { AcceptedMillis = (long)Math.Round(accepted * 1000) };
        if (priced.Source is not null && storage is null)
        {
            await NonWorkflowChargeResults.CloseHoldAsync(charges, HoldOf(device, jobId, hold, priced.Millis), null, logger);
            return Refused<DeviceCloudStartedResponse>(CreditsUnavailable());
        }

        DateTime now = _clock.GetUtcNow().UtcDateTime;
        DeviceCloudJob job = new()
        {
            Id = jobId,
            OrganizationId = device.OrganizationId,
            DeviceId = device.DeviceId,
            UserId = device.PairingUserId,
            Capability = priced.Capability,
            State = DeviceCloudJobStates.Queued,
            RequestJson = work.ToJson(),
            HoldReservationId = hold.ReservationId,
            HoldMillis = priced.Millis,
            CreatedAt = now,
            UpdatedAt = now
        };
        try
        {
            db.DeviceCloudJobs.Add(job);
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await NonWorkflowChargeResults.CloseHoldAsync(charges, DeviceCloudHolds.Of(job), null, logger);
            await DeviceCloudImages.DeleteSourceAsync(storage, work, jobId, logger);
            throw;
        }

        if (priced.Source is { } source) await StageSourceAsync(job, work, source, ct);

        if (await OpenJobsRefusalAsync(device, ct, 1) is { } lostRace && await WithdrawAsync(job, TooManyMessage, ct))
            return Refused<DeviceCloudStartedResponse>(lostRace);

        signal.Notify();
        return Of(new DeviceCloudStartedResponse(job.Id));
    }

    private const string TooManyMessage = "The job was not started because too many cloud jobs were open. No credits were charged.";

    private const string StagingFailedMessage = "The job was not started because its source picture could not be stored. No credits were charged.";

    private async Task StageSourceAsync(DeviceCloudJob job, DeviceCloudWork work, DeviceCloudImageSource source, CancellationToken ct)
    {
        string? key = null;
        try
        {
            key = await DeviceCloudImages.StageAsync(storage!, job.Id, source, ct);
            job.RequestJson = (work with { SourceKey = key }).ToJson();
            job.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await DeviceCloudImages.DeleteSourceAsync(storage, work with { SourceKey = key }, job.Id, logger);
            await db.Entry(job).ReloadAsync(CancellationToken.None);
        }
        catch
        {
            await DeviceCloudImages.DeleteSourceAsync(storage, work with { SourceKey = key }, job.Id, logger);
            await WithdrawAsync(job, StagingFailedMessage, CancellationToken.None);
            throw;
        }
    }

    private async Task<bool> WithdrawAsync(DeviceCloudJob job, string message, CancellationToken ct)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        job.State = DeviceCloudJobStates.Cancelled;
        job.Message = message;
        job.UpdatedAt = now;
        job.CompletedAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(job).ReloadAsync(ct);
            return false;
        }

        await DeviceCloudHolds.CloseAsync(db, charges, job, logger);
        await DeviceCloudImages.DeleteSourceAsync(storage, DeviceCloudWork.Read(job.RequestJson), job.Id, logger);
        return true;
    }

    private async Task<DeviceCloudOutcome<DeviceCloudPriced>> PriceSpeechAsync(
        DeviceContext device, SpeechRequestBody body, CancellationToken ct)
    {
        string text = body.Text?.Trim() ?? string.Empty;
        if (text.Length == 0) return Invalid("Type the words to be spoken.");
        if (text.Length > options.Value.MaxSpeechCharacters)
            return Invalid($"Speech is limited to {options.Value.MaxSpeechCharacters} characters per request.");
        if (!string.IsNullOrWhiteSpace(body.Format) && !string.Equals(body.Format, WavFormat, StringComparison.OrdinalIgnoreCase))
            return Invalid("Speech is delivered as wav.");

        DeviceCloudOutcome<DeviceCloudVoice> voice = await ResolveVoiceAsync(device, Clean(body.VoiceId), ct);
        if (voice.Refusal is { } voiceRefusal) return Refused<DeviceCloudPriced>(voiceRefusal);

        ResolvedSpeechSynthesisProvider? provider = await providers.ResolveSpeechSynthesisAsync(null, ct);
        if (provider is null) return Refused<DeviceCloudPriced>(ProviderMissing("voice"));

        long millis = await charges!.EstimateAsync(new PriceRequest(
            provider.ProviderId, provider.AccountId, provider.Kind, InferenceProviderCapability.SpeechSynthesis,
            provider.ModelName, UsageKind.TtsInputBytes, null,
            MeteringChatClient.BillingModeOf(provider.OrganizationId), Encoding.UTF8.GetByteCount(text)), ct);
        DeviceCloudWork work = new(
            provider.ProviderId, provider.ModelName, text, voice.Value!.VendorId, Clean(body.Language), null, 0, null, null,
            voice.Value.ProjectVoiceId);
        return Of(await WithBalanceAsync(device, work, DeviceCloudCapabilities.Speech, millis, ct));
    }

    private async Task<DeviceCloudOutcome<DeviceCloudPriced>> PriceVideoAsync(
        DeviceContext device, VideoRequestBody body, CancellationToken ct)
    {
        string prompt = body.Prompt?.Trim() ?? string.Empty;
        if (prompt.Length == 0) return Invalid("Describe the clip to generate.");
        if (prompt.Length > options.Value.MaxPromptCharacters)
            return Invalid($"The prompt is limited to {options.Value.MaxPromptCharacters} characters.");
        if (body.DurationSec is not { } duration || string.IsNullOrWhiteSpace(body.Resolution) || string.IsNullOrWhiteSpace(body.AspectRatio))
            return Invalid("A clip needs durationSec, resolution and aspectRatio.");

        if (ResolutionRefusal(null, body.Resolution) is { Code: DeviceCloudCodes.ResolutionUnknown } unknown) return Refused<DeviceCloudPriced>(unknown);

        ResolvedVideoGenerationProvider? provider = await providers.ResolveVideoGenerationAsync(null, ct);
        if (provider is null || string.IsNullOrWhiteSpace(provider.ModelName)) return Refused<DeviceCloudPriced>(ProviderMissing("video"));

        VideoGenerationCapabilities capabilities = videoClients.Get(provider).Describe(provider.ModelName);
        if (duration < capabilities.MinDurationSeconds || duration > capabilities.MaxDurationSeconds)
            return Invalid($"Clips run from {capabilities.MinDurationSeconds} to {capabilities.MaxDurationSeconds} seconds.");
        string resolution = body.Resolution.Trim();
        if (capabilities.PricePerSecondByResolution.Count > 0 && !capabilities.PricePerSecondByResolution.ContainsKey(resolution))
            return Invalid($"Resolution must be one of: {string.Join(", ", capabilities.PricePerSecondByResolution.Keys)}.");
        string ratio = body.AspectRatio.Trim();
        if (capabilities.AllowedRatios.Count > 0 && !capabilities.AllowedRatios.Contains(ratio))
            return Invalid($"Aspect ratio must be one of: {string.Join(", ", capabilities.AllowedRatios)}.");

        long millis = await charges!.EstimateAsync(new PriceRequest(
            provider.ProviderId, provider.AccountId, provider.Kind, InferenceProviderCapability.VideoGeneration,
            provider.ModelName, UsageKind.VideoGenSeconds, resolution,
            MeteringChatClient.BillingModeOf(provider.OrganizationId), duration), ct);
        DeviceCloudWork work = new(provider.ProviderId, provider.ModelName, null, null, null, prompt, duration, resolution, ratio);
        return Of(await WithBalanceAsync(device, work, DeviceCloudCapabilities.Video, millis, ct));
    }

    private async Task<DeviceCloudOutcome<DeviceCloudPriced>> PriceImageAsync(
        DeviceContext device, ImageRequestBody body, CancellationToken ct)
    {
        string mode = body.Mode?.Trim().ToLowerInvariant() ?? string.Empty;
        if (mode != DeviceCloudImages.GenerateMode && mode != DeviceCloudImages.EditMode)
            return Invalid("The mode must be generate or edit.");
        string prompt = body.Prompt?.Trim() ?? string.Empty;
        if (prompt.Length == 0) return Invalid("Describe the picture to make.");
        if (prompt.Length > options.Value.MaxImagePromptCharacters)
            return Invalid($"The prompt is limited to {options.Value.MaxImagePromptCharacters} characters.");
        string? ratio = Clean(body.AspectRatio);
        if (ratio is not null && !DeviceCloudImages.AspectRatios.Contains(ratio))
            return Invalid($"Aspect ratio must be one of: {string.Join(", ", DeviceCloudImages.AspectRatios)}.");

        bool editing = mode == DeviceCloudImages.EditMode;
        DeviceCloudImageSource? source = null;
        if (editing)
        {
            if (string.IsNullOrWhiteSpace(body.SourceImage)) return Refused<DeviceCloudPriced>(DeviceCloudImages.Invalid());
            DeviceCloudOutcome<DeviceCloudImageSource> decoded = DeviceCloudImages.DecodeSource(body.SourceImage, options.Value);
            if (decoded.Refusal is { } sourceRefusal) return Refused<DeviceCloudPriced>(sourceRefusal);
            source = decoded.Value;
        }
        else if (!string.IsNullOrWhiteSpace(body.SourceImage))
        {
            return Invalid("A source picture is only for edit.");
        }

        InferenceProviderCapability capability = editing ? InferenceProviderCapability.ImageEdit : InferenceProviderCapability.ImageGeneration;
        ResolvedImageProvider? provider = editing
            ? await providers.ResolveImageEditAsync(null, ct)
            : await providers.ResolveImageGenerationAsync(null, ct);
        if (provider is null) return Refused<DeviceCloudPriced>(ProviderMissing("image"));

        string billedModel = DeviceCloudImages.ResolveModel(editing, provider);
        (string priceModel, string? tier) = MeteringImageClient.SplitBillingKey(
            ImageGenerateCreditPricing.BillingKey(provider.Kind, billedModel));
        bool sizePriced = charges!.Options.Enabled && OutputSizePricing.PricesByOutputMegapixels(provider.Kind, billedModel, editing, 0);
        long? expectedPixels = sizePriced ? DeviceCloudImages.ExpectedPixels(provider, billedModel, editing, source) : null;
        long millis = await charges!.EstimateOneUnitAsync(new PriceRequest(
            provider.ProviderId, provider.AccountId, provider.Kind, capability, priceModel,
            editing ? UsageKind.ImageEditImages : UsageKind.ImageGenImages,
            tier ?? (expectedPixels is { } pixels ? OutputSizePricing.MegapixelVariant(pixels) : null),
            MeteringChatClient.BillingModeOf(provider.OrganizationId), 1m), ct);
        DeviceCloudWork work = new(
            provider.ProviderId, billedModel, null, null, null, prompt, 0, null, ratio, null, mode, null, expectedPixels, sizePriced);
        if (await ModerationRefusalAsync(device, work, ct, source) is { } blocked) return Refused<DeviceCloudPriced>(blocked);
        DeviceCloudPriced priced = await WithBalanceAsync(device, work, DeviceCloudCapabilities.Image, millis, ct);
        return Of(priced with { Source = source });
    }

    private static ChargeHold HoldOf(DeviceContext device, Guid jobId, ChargeHold hold, long millis) =>
        new(true, hold.ReservationId, millis, 0, null)
        {
            OrganizationId = device.OrganizationId,
            Source = UsageSource.Editor,
            RequestId = jobId
        };

    private async Task<DeviceCloudPriced> WithBalanceAsync(
        DeviceContext device, DeviceCloudWork work, string capability, long millis, CancellationToken ct)
    {
        bool billing = charges!.Options.Enabled;
        long? available = billing ? await charges.GetAvailableMillisAsync(device.OrganizationId, ct) : null;
        return new DeviceCloudPriced(work, capability, billing ? millis : 0, billing, available);
    }

    private async Task<DeviceCloudEstimateResponse> EstimateOfAsync(DeviceContext device, DeviceCloudPriced priced, CancellationToken ct)
    {
        if (priced.Capability == DeviceCloudCapabilities.Video)
        {
            OrganizationEntitlementSet plan = await entitlements.GetAsync(device.OrganizationId, ct);
            DeviceCloudRefusal? planRefusal = plan.VideoGenAllowed ? ResolutionRefusal(plan, priced.Work.Resolution) : PlanRefusal();
            if (planRefusal is not null)
            {
                return new DeviceCloudEstimateResponse(
                    Credits(priced.Millis), null, null, BalanceOf(priced), false, planRefusal.Code, planRefusal.Message);
            }
        }

        if (!priced.BillingEnabled) return new DeviceCloudEstimateResponse(0, null, null, null, true, null, null);
        if (priced.AvailableMillis is not { } available)
        {
            return new DeviceCloudEstimateResponse(
                Credits(priced.Millis), null, null, null, false, DeviceCloudCodes.GateUnavailable,
                "Your credits could not be checked just now. Try again in a moment.");
        }

        bool affordable = priced.Millis <= available;
        return new DeviceCloudEstimateResponse(
            Credits(priced.Millis), null, null, BalanceOf(priced), affordable,
            affordable ? null : DeviceCloudCodes.InsufficientCredits,
            affordable ? null : ShortfallMessage(priced.Millis, available));
    }

    private static double? BalanceOf(DeviceCloudPriced priced) =>
        priced.AvailableMillis is { } millis ? Credits(Math.Max(0, millis)) : null;

    private static string ShortfallMessage(long requiredMillis, long balanceMillis) =>
        CreditShortfallMessage.Build(requiredMillis, null, balanceMillis) + " " + NonWorkflowChargeResults.PurchaseSentence;

    private static DeviceCloudRefusal HoldRefusal(ChargeHold hold)
    {
        if (hold.Code != NonWorkflowChargeCodes.InsufficientCredits)
        {
            return new DeviceCloudRefusal(
                StatusCodes.Status503ServiceUnavailable, DeviceCloudCodes.GateUnavailable,
                "Your credits could not be checked just now, so nothing was started. Try again in a moment.");
        }

        return new DeviceCloudRefusal(
            StatusCodes.Status402PaymentRequired,
            DeviceCloudCodes.InsufficientCredits,
            ShortfallMessage(hold.RequiredMillis, hold.BalanceMillis),
            new Dictionary<string, object?> { ["missing"] = CreditShortfallMessage.MissingCredits(hold.RequiredMillis, hold.BalanceMillis) });
    }

    private static DeviceCloudRefusal CreditsUnavailable() => new(
        StatusCodes.Status503ServiceUnavailable, DeviceCloudCodes.GateUnavailable,
        "Credits cannot be checked on this server, so nothing was started.");

    private static readonly IReadOnlyDictionary<string, int> ResolutionHeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["480p"] = 480,
        ["512p"] = 512,
        ["720p"] = 720,
        ["768p"] = 768,
        ["1080p"] = 1080,
        ["1440p"] = 1440,
        ["2k"] = 1440,
        ["2160p"] = 2160,
        ["4k"] = 2160,
        ["uhd"] = 2160
    };

    private static DeviceCloudRefusal? ResolutionRefusal(OrganizationEntitlementSet? plan, string? resolution)
    {
        if (!ResolutionHeights.TryGetValue((resolution ?? string.Empty).Trim(), out int height))
        {
            return new DeviceCloudRefusal(
                StatusCodes.Status400BadRequest,
                DeviceCloudCodes.ResolutionUnknown,
                $"The resolution \"{Truncated(resolution)}\" is not one ReelBolt cloud knows. Use 720p, 1080p or 4K.");
        }

        PlanGateViolation? violation = plan is null ? null : PlanGate.CheckResolution(height, plan);
        return violation is null
            ? null
            : new DeviceCloudRefusal(
                StatusCodes.Status403Forbidden,
                DeviceCloudCodes.PlanNotEntitled,
                violation.Message,
                new Dictionary<string, object?> { ["feature"] = DeviceCloudFeatures.VideoGeneration });
    }

    private static string Truncated(string? value)
    {
        string text = (value ?? string.Empty).Trim();
        return text.Length <= 32 ? text : text[..32] + "...";
    }

    private static DeviceCloudRefusal PlanRefusal() => new(
        StatusCodes.Status403Forbidden,
        DeviceCloudCodes.PlanNotEntitled,
        "Your plan does not include video generation.",
        new Dictionary<string, object?> { ["feature"] = DeviceCloudFeatures.VideoGeneration });

    private static DeviceCloudRefusal ProviderMissing(string what) => new(
        StatusCodes.Status404NotFound,
        DeviceCloudCodes.ProviderNotConfigured,
        $"ReelBolt cloud has no {what} provider set up right now.");

    private DeviceCloudRefusal? RateRefusal(DeviceContext device, DeviceCloudRateKind kind)
    {
        if (limiter.TryAcquire(device.DeviceId, kind) is not { } wait) return null;
        return new DeviceCloudRefusal(
            StatusCodes.Status429TooManyRequests,
            DeviceCloudCodes.RateLimited,
            "This computer is asking too often. Wait a moment and try again.",
            new Dictionary<string, object?> { ["retryAfterSec"] = (int)Math.Ceiling(wait.TotalSeconds) });
    }

    private async Task<DeviceCloudRefusal?> OpenJobsRefusalAsync(DeviceContext device, CancellationToken ct, int own = 0)
    {
        var open = await db.DeviceCloudJobs.AsNoTracking()
            .Where(j => j.OrganizationId == device.OrganizationId && (j.State == DeviceCloudJobStates.Queued || j.State == DeviceCloudJobStates.Running))
            .Select(j => j.DeviceId)
            .ToListAsync(ct);
        if (open.Count(d => d == device.DeviceId) < options.Value.MaxOpenJobsPerDevice + own
            && open.Count < options.Value.MaxOpenJobsPerOrganization + own)
        {
            return null;
        }

        return new DeviceCloudRefusal(
            StatusCodes.Status429TooManyRequests,
            DeviceCloudCodes.TooManyJobs,
            "Too many cloud jobs are running for this workspace. Wait for one to finish or cancel it.");
    }

    private async Task<DeviceCloudRefusal?> ModerationRefusalAsync(
        DeviceContext device, DeviceCloudWork work, CancellationToken ct, DeviceCloudImageSource? source = null)
    {
        if (moderation is null) return null;
        string? verdictKey = work.ImageMode is null || verdicts is null
            ? null
            : DeviceCloudModerationVerdicts.KeyOf(device.OrganizationId, work.Prompt ?? string.Empty, source?.Bytes);
        if (verdictKey is not null && verdicts!.IsAllowed(verdictKey)) return null;
        (List<ModerationImageInput> images, bool sampled) = await SampleAsync(source, ct);
        string text = work.Text ?? work.Prompt ?? string.Empty;
        ModerationDecision decision = await moderation.ModerateAsync(
            new ModerationInput(text, images, ModerationContentKind.Text),
            new ModerationAttribution(
                device.OrganizationId, null, device.PairingUserId, null, null,
                ModerationSurface.GenerationPrompt, ModerationContentKind.Text),
            ct);
        if (decision.Action == ModerationAction.Block)
        {
            return new DeviceCloudRefusal(
                StatusCodes.Status400BadRequest,
                DeviceCloudCodes.ContentBlocked,
                string.IsNullOrWhiteSpace(decision.UserMessage) ? "This prompt may violate the content policy." : decision.UserMessage);
        }

        if (!decision.Available) logger.LogWarning("Content moderation was unavailable for a device cloud request; generation fails open");
        else if (verdictKey is not null && sampled) verdicts!.MarkAllowed(verdictKey);
        return null;
    }

    private async Task<(List<ModerationImageInput> Images, bool Complete)> SampleAsync(DeviceCloudImageSource? source, CancellationToken ct)
    {
        List<ModerationImageInput> images = [];
        if (source is null) return (images, true);
        if (sampler is null) return (images, false);
        bool complete = false;
        try
        {
            using MemoryStream stream = new(source.Bytes);
            ModerationMediaSample sample = await sampler.SampleAsync(stream, source.ContentType, ct);
            images.AddRange(sample.Images.Select(bytes => new ModerationImageInput("image/jpeg", bytes)));
            complete = sample.Failure is null && sample.Images.Count > 0;
            if (!complete)
                logger.LogWarning("The source picture produced no moderation frames ({Failure}); screening the prompt only", sample.Failure ?? "empty sample");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not sample the source picture for moderation; screening the prompt only");
        }

        return (images, complete);
    }

    private async Task<DeviceCloudOutcome<DeviceCloudVoice>> ResolveVoiceAsync(DeviceContext device, string? requested, CancellationToken ct)
    {
        if (requested is null) return Of(new DeviceCloudVoice(null, null));
        DateTime now = _clock.GetUtcNow().UtcDateTime;

        if (Guid.TryParse(requested, out Guid voiceId))
        {
            ProjectVoice? own = await DeviceCloudVoices.UsableAsync(db, device.OrganizationId, voiceId, now, ct);
            return own is not null
                ? Of(new DeviceCloudVoice(own.RemoteVoiceId, own.Id))
                : Refused<DeviceCloudVoice>(VoiceRefusal());
        }

        string lowered = requested.ToLower();
        List<ProjectVoice> sharing = await db.ProjectVoices.IgnoreQueryFilters().AsNoTracking()
            .Where(v => v.RemoteVoiceId.ToLower() == lowered)
            .ToListAsync(ct);
        if (sharing.Any(v => v.Source == ProjectVoiceSource.Cloned)) return Refused<DeviceCloudVoice>(VoiceRefusal());

        if (options.Value.StockVoices.Any(v => string.Equals(v, requested, StringComparison.OrdinalIgnoreCase)))
            return Of(new DeviceCloudVoice(requested, null));

        ProjectVoice? library = await DeviceCloudVoices.InWorkspace(db, device.OrganizationId)
            .Where(v => v.Source == ProjectVoiceSource.Library && v.RemoteVoiceId.ToLower() == lowered)
            .FirstOrDefaultAsync(ct);
        return library is not null && library.IsSelectable(now)
            ? Of(new DeviceCloudVoice(library.RemoteVoiceId, library.Id))
            : Refused<DeviceCloudVoice>(VoiceRefusal());
    }

    private static DeviceCloudRefusal VoiceRefusal() => new(
        StatusCodes.Status400BadRequest,
        DeviceCloudCodes.VoiceNotAllowed,
        "That voice is not available here. Pick a stock voice or one of your own voices that has consent.");

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static DeviceCloudOutcome<DeviceCloudPriced> Invalid(string message) =>
        Refused<DeviceCloudPriced>(new DeviceCloudRefusal(StatusCodes.Status400BadRequest, DeviceCloudCodes.RequestInvalid, message));

    private static DeviceCloudOutcome<T> Of<T>(T value) => DeviceCloudOutcome<T>.Of(value);

    private static DeviceCloudOutcome<T> Refused<T>(DeviceCloudRefusal refusal) => DeviceCloudOutcome<T>.Refused(refusal);
}
