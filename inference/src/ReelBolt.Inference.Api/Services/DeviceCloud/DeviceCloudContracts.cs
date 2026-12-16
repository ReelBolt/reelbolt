using System.Text.Json.Serialization;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public static class DeviceCloudCodes
{
    public const string InsufficientCredits = "INSUFFICIENT_CREDITS";
    public const string PlanNotEntitled = "PLAN_NOT_ENTITLED";
    public const string EstimateNotAccepted = "ESTIMATE_NOT_ACCEPTED";
    public const string ProviderNotConfigured = "CLOUD_PROVIDER_NOT_CONFIGURED";
    public const string ResolutionUnknown = "CLOUD_RESOLUTION_UNKNOWN";
    public const string RequestInvalid = "CLOUD_REQUEST_INVALID";
    public const string ContentBlocked = "CONTENT_BLOCKED";
    public const string RateLimited = "CLOUD_RATE_LIMITED";
    public const string TooManyJobs = "CLOUD_TOO_MANY_JOBS";
    public const string JobNotFound = "CLOUD_JOB_NOT_FOUND";
    public const string ResultNotReady = "CLOUD_RESULT_NOT_READY";
    public const string ResultExpired = "CLOUD_RESULT_EXPIRED";
    public const string GateUnavailable = "CLOUD_CREDITS_UNAVAILABLE";
    public const string ProviderFailed = "CLOUD_PROVIDER_FAILED";
    public const string ProviderTimedOut = "CLOUD_PROVIDER_TIMED_OUT";
    public const string VoiceNotAllowed = "CLOUD_VOICE_NOT_ALLOWED";
    public const string JobInterrupted = "CLOUD_JOB_INTERRUPTED";
    public const string ResultMissing = "CLOUD_RESULT_MISSING";
    public const string ImageSourceInvalid = "CLOUD_IMAGE_SOURCE_INVALID";
    public const string ImageSourceTooLarge = "CLOUD_IMAGE_SOURCE_TOO_LARGE";
}

public static class DeviceCloudFeatures
{
    public const string Voice = "voice";
    public const string VideoGeneration = "videoGeneration";
    public const string ImageGeneration = "imageGeneration";
}

public sealed record DeviceCloudPlan(string Id, string Name);

public sealed record DeviceCloudFeatureFlags(bool Voice, bool VideoGeneration, bool ImageGeneration);

public sealed record DeviceCloudAccountResponse(
    bool BillingEnabled, DeviceCloudPlan Plan, double? BalanceCredits, DeviceCloudFeatureFlags Features);

public sealed record SpeechRequestBody(string? Text, string? VoiceId, string? Language, string? Format);

public sealed record VideoRequestBody(string? Prompt, int? DurationSec, string? Resolution, string? AspectRatio);

public sealed record ImageRequestBody(string? Mode, string? Prompt, string? AspectRatio, string? SourceImage);

public sealed record ImageStartBody(string? Mode, string? Prompt, string? AspectRatio, string? SourceImage, double? AcceptCredits);

public sealed record SpeechStartBody(string? Text, string? VoiceId, string? Language, string? Format, double? AcceptCredits);

public sealed record VideoStartBody(string? Prompt, int? DurationSec, string? Resolution, string? AspectRatio, double? AcceptCredits);

public sealed record DeviceCloudEstimateResponse(
    double Credits,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CreditsLow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CreditsHigh,
    double? BalanceCredits,
    bool Affordable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message);

public sealed record DeviceCloudStartedResponse(Guid JobId);

public sealed record DeviceCloudJobResponse(
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ErrorCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? SizeBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? DurationSec,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? CreditsCharged);

public sealed record DeviceCloudRefusal(int Status, string Code, string Message, IReadOnlyDictionary<string, object?>? Extra = null)
{
    public object Body()
    {
        Dictionary<string, object?> body = new() { ["code"] = Code, ["message"] = Message };
        if (Extra is not null)
        {
            foreach ((string key, object? value) in Extra) body[key] = value;
        }

        return body;
    }
}

public sealed record DeviceCloudOutcome<T>(T? Value, DeviceCloudRefusal? Refusal)
{
    public static DeviceCloudOutcome<T> Of(T value) => new(value, null);

    public static DeviceCloudOutcome<T> Refused(DeviceCloudRefusal refusal) => new(default, refusal);
}
