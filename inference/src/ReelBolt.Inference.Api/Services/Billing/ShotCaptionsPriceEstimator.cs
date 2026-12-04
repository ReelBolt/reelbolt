using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;

namespace ReelBolt.Inference.Api.Services.Billing;

/// <summary>The most the shot captions of one file can cost, in millicredits, the calls it is capped at, and the organization's balance.</summary>
public sealed record ShotCaptionsPrice(int Calls, long RequiredMillis, long BalanceMillis, ResolvedInferenceProvider Provider);

/// <summary>
/// The one place the shot captions are priced: the call count the run is capped at (<see cref="ShotCaptionLimits"/>) times
/// the Vision model's price for one call's tokens. A workspace that pays for the model itself (its own key or a runner)
/// costs no credits and takes no hold.
/// </summary>
public static class ShotCaptionsPriceEstimator
{
    /// <summary>
    /// Null when no vision provider resolves. An unknown or zero length is priced at the worst case (the cap). An unpriced
    /// platform model throws <see cref="ModelUnpricedException"/>.
    /// </summary>
    public static async Task<ShotCaptionsPrice?> PriceAsync(
        IInferenceProviderResolver providers, INonWorkflowChargeService charges, double? durationSec, Guid organizationId, CancellationToken ct)
    {
        ResolvedInferenceProvider? provider = await providers.ResolveVisionAsync(null, ct);
        if (provider is null) return null;

        int calls = ShotCaptionLimits.MaxCalls(durationSec);
        long available = await charges.GetAvailableMillisAsync(organizationId, ct) ?? 0;
        if (!provider.IsPlatformManaged) return new ShotCaptionsPrice(calls, 0, available, provider);

        decimal input = (decimal)calls * ShotCaptionLimits.InputTokensPerCall;
        decimal output = (decimal)calls * ShotCaptionLimits.OutputTokensPerCall;
        PriceRequest Request(UsageKind unit, decimal quantity) => new(
            provider.ProviderId, provider.AccountId, provider.Kind, provider.Capability, provider.ModelName,
            unit, null, UsageBillingMode.Platform, quantity, PromptTokens: (long)input);

        long millis = await charges.EstimateAsync(Request(UsageKind.LlmInputTokens, input), ct)
                      + await charges.EstimateAsync(Request(UsageKind.LlmOutputTokens, output), ct);
        return new ShotCaptionsPrice(calls, millis, available, provider);
    }
}
