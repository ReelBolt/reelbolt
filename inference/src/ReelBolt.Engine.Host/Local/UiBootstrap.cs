using System.Security.Cryptography;
using System.Text;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal sealed class UiBootstrap(IClock clock, TimeSpan ttl)
{
    public const int MaxOutstanding = 4;
    public const int MaxCodeLength = 128;
    public const int MaxFailures = 10;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly List<(byte[] Hash, DateTimeOffset Expires)> _outstanding = [];
    private readonly Queue<DateTimeOffset> _failures = new();

    public static TimeSpan ClampTtl(TimeSpan? requested) =>
        requested is { } value && value > TimeSpan.Zero && value < DefaultTtl ? value : DefaultTtl;

    public int ExpiresInSeconds => (int)Math.Ceiling(ttl.TotalSeconds);

    public string Mint()
    {
        var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        lock (_gate)
        {
            var now = clock.Now;
            _outstanding.RemoveAll(entry => entry.Expires <= now);
            while (_outstanding.Count >= MaxOutstanding)
            {
                _outstanding.RemoveAt(0);
            }

            _outstanding.Add((hash, now + ttl));
        }

        return code;
    }

    public bool TryConsume(string code)
    {
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(code));
        lock (_gate)
        {
            var now = clock.Now;
            _outstanding.RemoveAll(entry => entry.Expires <= now);
            var matched = -1;
            for (var i = 0; i < _outstanding.Count; i++)
            {
                if (HashMatches(presented, _outstanding[i].Hash))
                {
                    matched = i;
                }
            }

            if (matched < 0)
            {
                return false;
            }

            _outstanding.RemoveAt(matched);
            return true;
        }
    }

    public TimeSpan? RetryAfter()
    {
        lock (_gate)
        {
            var now = clock.Now;
            while (_failures.Count > 0 && _failures.Peek() + FailureWindow <= now)
            {
                _failures.Dequeue();
            }

            return _failures.Count >= MaxFailures ? _failures.Peek() + FailureWindow - now : null;
        }
    }

    public void RecordFailure()
    {
        lock (_gate)
        {
            var now = clock.Now;
            while (_failures.Count > 0 && _failures.Peek() + FailureWindow <= now)
            {
                _failures.Dequeue();
            }

            if (_failures.Count < MaxFailures)
            {
                _failures.Enqueue(now);
            }
        }
    }

    internal static bool HashMatches(byte[] presented, byte[] stored) =>
        CryptographicOperations.FixedTimeEquals(presented, stored);
}
