using System.Collections.Concurrent;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// A bounded, per-process fixed-window limit for the anonymous OAuth endpoints, in addition to nginx's
/// per-IP flood zone: it stops brute-forcing the token endpoint, the device-code endpoint and the
/// verification page from one address (and one user code). Keys are bucket + caller, never a secret.
/// </summary>
public sealed class PublicOAuthAttemptLimiter(TimeProvider? time = null)
{
    private const int MaxEntries = 20_000;
    private readonly ConcurrentDictionary<string, (long Window, int Count)> _windows = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public bool TryAcquire(string bucket, string key, int limit, TimeSpan window)
    {
        long seconds = Math.Max(1, (long)window.TotalSeconds);
        long now = _time.GetUtcNow().ToUnixTimeSeconds();
        long start = now - now % seconds;
        if (_windows.Count > MaxEntries) Sweep(start);

        (long Window, int Count) entry = _windows.AddOrUpdate(
            bucket + ":" + key,
            _ => (start, 1),
            (_, current) => current.Window == start ? (start, current.Count + 1) : (start, 1));
        return entry.Count <= Math.Max(1, limit);
    }

    private void Sweep(long currentWindow)
    {
        foreach (KeyValuePair<string, (long Window, int Count)> entry in _windows)
            if (entry.Value.Window < currentWindow) _windows.TryRemove(entry.Key, out _);
    }
}
