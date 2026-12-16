using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public sealed class DeviceCloudModerationVerdicts(IOptions<DeviceCloudOptions>? options = null, TimeProvider? clock = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, DateTime> _allowed = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public static string KeyOf(Guid organizationId, string prompt, byte[]? source) =>
        organizationId.ToString("N") + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt)))
        + ":" + (source is null ? "none" : Convert.ToHexString(SHA256.HashData(source)));

    public bool IsAllowed(string key)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        return _allowed.TryGetValue(key, out DateTime until) && until > now;
    }

    public void MarkAllowed(string key)
    {
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        foreach ((string stale, DateTime until) in _allowed)
        {
            if (until <= now) _allowed.TryRemove(stale, out _);
        }

        int cap = Math.Clamp(options?.Value.MaxModerationVerdicts ?? 2000, 1, 100_000);
        while (_allowed.Count >= cap && !_allowed.ContainsKey(key))
        {
            string oldest = _allowed.MinBy(entry => entry.Value).Key;
            _allowed.TryRemove(oldest, out _);
        }

        _allowed[key] = now + Lifetime;
    }

    public int Count => _allowed.Count;
}
