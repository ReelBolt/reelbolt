using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public enum DeviceCloudRateKind
{
    Estimate,
    Start
}

public sealed class DeviceCloudRateLimiter(IOptions<DeviceCloudOptions> options, TimeProvider? clock = null)
{
    private readonly ConcurrentDictionary<(Guid Device, DeviceCloudRateKind Kind), Queue<DateTimeOffset>> _log = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public TimeSpan? TryAcquire(Guid deviceId, DeviceCloudRateKind kind)
    {
        int limit = Math.Max(1, kind == DeviceCloudRateKind.Start ? options.Value.MaxStartsPerMinute : options.Value.MaxEstimatesPerMinute);
        DateTimeOffset now = _clock.GetUtcNow();
        Queue<DateTimeOffset> window = _log.GetOrAdd((deviceId, kind), _ => new Queue<DateTimeOffset>());
        lock (window)
        {
            while (window.Count > 0 && now - window.Peek() >= TimeSpan.FromMinutes(1)) window.Dequeue();
            if (window.Count >= limit) return TimeSpan.FromMinutes(1) - (now - window.Peek());
            window.Enqueue(now);
            return null;
        }
    }
}
