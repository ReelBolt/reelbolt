using System.Net;
using System.Net.Sockets;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>The transport every own-key provider call uses: no redirects, no proxy, and a connect step that refuses a name that resolves to an internal address.</summary>
public static class OwnKeyHttp
{
    public static SocketsHttpHandler CreateHandler(string refusalCode, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var resolver = resolve ?? ((host, token) => Dns.GetHostAddressesAsync(host, token));
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, resolver, refusalCode, token),
        };
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, Func<string, CancellationToken, Task<IPAddress[]>> resolve, string refusalCode, CancellationToken token)
    {
        var addresses = await resolve(endpoint.Host, token).ConfigureAwait(false);
        if (!TranscriptionSettings.IsLocalName(endpoint.Host) && (addresses.Length == 0 || addresses.Any(TranscriptionSettings.IsInternal)))
        {
            throw new HttpRequestException($"{refusalCode}: the provider host resolves to an internal address.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
