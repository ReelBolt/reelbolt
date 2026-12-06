using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// The caller key the anonymous OAuth endpoints are rate limited on. The <c>X-Real-IP</c> header, which the
/// reverse proxy overwrites on every request, is believed only when the socket peer is one of the configured
/// trusted proxies (<c>PublicApi:TrustedProxies</c>); any other peer, private or not, cannot choose its own key, and an
/// empty list never believes the header. The header must parse as an address, otherwise the peer is used. IPv6
/// addresses are keyed on their /64, like the proxy's own per-address zones; IPv4-mapped addresses are keyed as IPv4.
/// </summary>
public static class PublicOAuthClientAddress
{
    public static string From(HttpContext http, PublicApiTrustedProxies trusted)
    {
        IPAddress? peer = Normalize(http.Connection.RemoteIpAddress);
        if (peer is not null
            && trusted.IsTrusted(peer)
            && IPAddress.TryParse(http.Request.Headers["X-Real-IP"].ToString().Trim(), out IPAddress? forwarded))
            return Key(Normalize(forwarded)!);
        return peer is null ? "unknown" : Key(peer);
    }

    private static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;

    private static string Key(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        byte[] prefix = new byte[16];
        Array.Copy(address.GetAddressBytes(), prefix, 8);
        return new IPAddress(prefix) + "/64";
    }
}
