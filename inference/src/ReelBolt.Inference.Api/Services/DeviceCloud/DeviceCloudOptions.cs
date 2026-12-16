namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed class DeviceCloudOptions
{
    public const string SectionName = "DeviceCloud";

    public int MaxSpeechCharacters { get; set; } = 5000;

    public int MaxPromptCharacters { get; set; } = 2000;

    public int MaxImagePromptCharacters { get; set; } = 4000;

    public int MaxImageSourceBytes { get; set; } = 3_096_576;

    public int MaxImageSourceSide { get; set; } = 8192;

    public long MaxImageSourcePixels { get; set; } = 40_000_000;

    public int ImageTimeoutSeconds { get; set; } = 180;

    public int MaxModerationVerdicts { get; set; } = 2000;

    public int StagedSourceSweepBatch { get; set; } = 200;

    public int MaxStartsPerMinute { get; set; } = 10;

    public int MaxEstimatesPerMinute { get; set; } = 60;

    public int MaxOpenJobsPerDevice { get; set; } = 3;

    public int MaxOpenJobsPerOrganization { get; set; } = 8;

    public int ResultRetentionHours { get; set; } = 24;

    public int PollIntervalSeconds { get; set; } = 5;

    public int VideoTimeoutMinutes { get; set; } = 30;

    public int SpeechTimeoutSeconds { get; set; } = 180;

    public int Concurrency { get; set; } = 4;

    public List<string> StockVoices { get; set; } =
        ["alloy", "ash", "ballad", "coral", "echo", "fable", "nova", "onyx", "sage", "shimmer", "verse"];

    public TimeSpan ResultRetention => TimeSpan.FromHours(Math.Clamp(ResultRetentionHours, 1, 168));

    public TimeSpan PollInterval => TimeSpan.FromSeconds(Math.Clamp(PollIntervalSeconds, 1, 120));

    public TimeSpan VideoTimeout => TimeSpan.FromMinutes(Math.Clamp(VideoTimeoutMinutes, 1, 240));

    public TimeSpan HoldReconcileAfter => TimeSpan.FromMinutes(5);

    public TimeSpan UploadLease => TimeSpan.FromMinutes(15);

    public TimeSpan ClaimLease => (SpeechTimeout > ImageTimeout ? SpeechTimeout : ImageTimeout) + TimeSpan.FromMinutes(1);

    public TimeSpan ImageTimeout => TimeSpan.FromSeconds(Math.Clamp(ImageTimeoutSeconds, 10, 900));

    public TimeSpan SpeechTimeout => TimeSpan.FromSeconds(Math.Clamp(SpeechTimeoutSeconds, 10, 900));
}
