using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Services.ApiKeys;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// The reverse proxies whose <c>X-Real-IP</c> header is believed (<c>PublicApi:TrustedProxies</c>). Each entry is an
/// address, a CIDR range or a host name (resolved, and re-resolved every minute, so the compose service name
/// <c>nginx</c> follows the container). An empty list trusts nothing.
/// </summary>
public sealed class PublicApiTrustedProxies
{
    private static readonly TimeSpan ResolveEvery = TimeSpan.FromMinutes(1);

    private readonly List<(IPAddress Network, int PrefixLength)> _ranges = [];
    private readonly List<string> _hostNames = [];
    private readonly Func<string, IPAddress[]> _resolve;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private IPAddress[] _resolved = [];
    private DateTimeOffset _resolvedAt = DateTimeOffset.MinValue;

    public PublicApiTrustedProxies(
        IOptions<PublicApiOptions> options, TimeProvider? time = null, Func<string, IPAddress[]>? resolve = null)
        : this(options.Value.TrustedProxies, time, resolve)
    {
    }

    public PublicApiTrustedProxies(string? configured, TimeProvider? time = null, Func<string, IPAddress[]>? resolve = null)
    {
        _time = time ?? TimeProvider.System;
        _resolve = resolve ?? ResolveHost;
        foreach (string entry in (configured ?? string.Empty).Split(
                     [',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseRange(entry, out IPAddress? network, out int prefix)) _ranges.Add((network!, prefix));
            else _hostNames.Add(entry);
        }
    }

    public bool IsEmpty => _ranges.Count == 0 && _hostNames.Count == 0;

    public bool IsTrusted(IPAddress? peer)
    {
        if (peer is null || IsEmpty) return false;
        peer = peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer;
        if (_ranges.Any(r => InRange(peer, r.Network, r.PrefixLength))) return true;
        return _hostNames.Count > 0 && Resolved().Any(a => a.Equals(peer));
    }

    private IPAddress[] Resolved()
    {
        lock (_gate)
        {
            DateTimeOffset now = _time.GetUtcNow();
            if (now - _resolvedAt < ResolveEvery) return _resolved;
            List<IPAddress> found = [];
            foreach (string host in _hostNames)
            {
                try
                {
                    found.AddRange(_resolve(host).Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a));
                }
                catch (SocketException)
                {
                }
            }
            _resolved = [.. found];
            _resolvedAt = now;
            return _resolved;
        }
    }

    private static IPAddress[] ResolveHost(string host) => Dns.GetHostAddresses(host);

    private static bool TryParseRange(string entry, out IPAddress? network, out int prefix)
    {
        string[] parts = entry.Split('/', 2);
        network = null;
        prefix = 0;
        if (!IPAddress.TryParse(parts[0], out IPAddress? address)) return false;
        address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        int max = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        prefix = max;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > max)) return false;
        network = address;
        return true;
    }

    private static bool InRange(IPAddress address, IPAddress network, int prefixLength)
    {
        if (address.AddressFamily != network.AddressFamily) return false;
        byte[] a = address.GetAddressBytes();
        byte[] n = network.GetAddressBytes();
        int fullBytes = prefixLength / 8;
        for (int i = 0; i < fullBytes; i++)
            if (a[i] != n[i]) return false;
        int rest = prefixLength % 8;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest) & 0xFF;
        return (a[fullBytes] & mask) == (n[fullBytes] & mask);
    }
}
