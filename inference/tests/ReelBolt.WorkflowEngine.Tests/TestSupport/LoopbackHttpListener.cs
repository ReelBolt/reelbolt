using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace ReelBolt.WorkflowEngine.Tests.TestSupport;

/// <summary>
/// Owns an <see cref="HttpListener"/> bound to a loopback port. HttpListener cannot bind port 0, so a candidate
/// port is taken from the OS and the real bind is attempted; when another test took it first, a fresh candidate
/// is tried, up to a bounded number of attempts. The owner also stops and closes the listener: a port that was
/// taken between bind and close, or a second close, is swallowed rather than surfaced from <see cref="Dispose"/>.
/// </summary>
public sealed class LoopbackHttpListener : IDisposable
{
    public const int DefaultMaxAttempts = 25;

    private readonly HttpListener _listener;
    private int _disposed;

    private LoopbackHttpListener(HttpListener listener, int port)
    {
        _listener = listener;
        Port = port;
    }

    public HttpListener Listener => _listener;

    public int Port { get; }

    public string Prefix => $"http://127.0.0.1:{Port}/";

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public static LoopbackHttpListener Start() => Start(OsChosenPort, DefaultMaxAttempts);

    public static LoopbackHttpListener Start(Func<int> nextPort, int maxAttempts)
    {
        for (int attempt = 1; ; attempt++)
        {
            int port = nextPort();
            HttpListener listener = new();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return new LoopbackHttpListener(listener, port);
            }
            catch (HttpListenerException) when (attempt < maxAttempts)
            {
                CloseQuietly(listener);
            }
            catch
            {
                CloseQuietly(listener);
                throw;
            }
        }
    }

    /// <summary>Stops accepting requests without closing the listener, so a pending <c>GetContextAsync</c> returns.</summary>
    public void Stop() => StopQuietly(_listener);

    /// <summary>Stops and closes the listener once; never throws for an address taken elsewhere or a repeat close.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopQuietly(_listener);
        CloseQuietly(_listener);
    }

    private static void StopQuietly(HttpListener listener)
    {
        try
        {
            listener.Stop();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or SocketException)
        {
        }
    }

    private static void CloseQuietly(HttpListener listener)
    {
        try
        {
            listener.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or SocketException)
        {
        }
    }

    private static int OsChosenPort()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
