using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

/// <summary>The editor's workflow event stream: quiet until a producer exists, bounded in number, ended by shutdown.</summary>
internal sealed class WorkflowStreams(IClock clock, Action<int>? opened)
{
    public const int MaxStreams = 8;
    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private int _open;

    public async Task RunAsync(HttpContext context, CancellationToken shutdown)
    {
        if (!TryEnter())
        {
            context.Response.Headers.RetryAfter = KeepAlive.TotalSeconds.ToString("0");
            await ApiResults.WriteFlatAsync(context, StatusCodes.Status429TooManyRequests, "too_many_streams", "Too many event streams are open.").ConfigureAwait(false);
            return;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, shutdown);
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            await WriteCommentAsync(context, "connected", linked.Token).ConfigureAwait(false);
            while (!linked.IsCancellationRequested)
            {
                await clock.DelayAsync(KeepAlive, linked.Token).ConfigureAwait(false);
                await WriteCommentAsync(context, "keep-alive", linked.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            Leave();
        }
    }

    private static async Task WriteCommentAsync(HttpContext context, string text, CancellationToken cancellationToken)
    {
        await context.Response.WriteAsync($": {text}\n\n", cancellationToken).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool TryEnter()
    {
        lock (_gate)
        {
            if (_open >= MaxStreams)
            {
                return false;
            }

            _open++;
            opened?.Invoke(_open);
            return true;
        }
    }

    private void Leave()
    {
        lock (_gate)
        {
            _open--;
            opened?.Invoke(_open);
        }
    }
}
