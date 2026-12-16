using System.Text.Json;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed record DeviceCloudWork(
    Guid? ProviderId,
    string Model,
    string? Text,
    string? VoiceId,
    string? Language,
    string? Prompt,
    int DurationSec,
    string? Resolution,
    string? AspectRatio,
    Guid? ProjectVoiceId = null,
    string? ImageMode = null,
    string? SourceKey = null,
    long? ExpectedPixels = null,
    bool SizePriced = false,
    long? AcceptedMillis = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static DeviceCloudWork? Read(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DeviceCloudWork>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed class DeviceCloudJobSignal
{
    private readonly SemaphoreSlim _gate = new(0);

    public void Notify() => _gate.Release();

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _gate.WaitAsync(timeout, ct);
}
