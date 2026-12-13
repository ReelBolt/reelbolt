using System.Buffers;
using Microsoft.Net.Http.Headers;

namespace ReelBolt.Engine.Host.Local;

/// <summary>Serves an already opened regular file for GET and HEAD with the engine's one Range rule; it owns and disposes the stream.</summary>
internal sealed class MediaFileResult(FileStream stream, string contentType, string fileName, bool attachment) : IResult
{
    private const int BufferSize = 64 * 1024;

    public async Task ExecuteAsync(HttpContext context)
    {
        await using var owned = stream;
        var response = context.Response;
        var size = owned.Length;
        var range = context.Request.Headers.ContainsKey(HeaderNames.IfRange)
            ? new MediaRangeResult(MediaRangeKind.Whole, 0, size)
            : MediaRange.Resolve(context.Request.Headers.Range, size);

        response.Headers.AcceptRanges = "bytes";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = MediaRoutes.PassiveContentSecurityPolicy;
        if (range.Kind == MediaRangeKind.Unsatisfiable)
        {
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            response.Headers.ContentRange = $"bytes */{size}";
            response.ContentLength = 0;
            return;
        }

        response.ContentType = contentType;
        response.Headers.ContentDisposition = Disposition(fileName, attachment);
        response.ContentLength = range.Length;
        if (range.Kind == MediaRangeKind.Partial)
        {
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.Headers.ContentRange = $"bytes {range.Start}-{range.Start + range.Length - 1}/{size}";
        }

        if (HttpMethods.IsHead(context.Request.Method) || range.Length == 0)
        {
            return;
        }

        await Copy(owned, response.Body, range, context);
    }

    private static string Disposition(string fileName, bool attachment)
    {
        var header = new ContentDispositionHeaderValue(attachment ? "attachment" : "inline");
        header.SetHttpFileName(fileName);
        return header.ToString();
    }

    private static async Task Copy(FileStream source, Stream destination, MediaRangeResult range, HttpContext context)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            source.Seek(range.Start, SeekOrigin.Begin);
            var remaining = range.Length;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), context.RequestAborted).ConfigureAwait(false);
                if (read == 0)
                {
                    context.Abort();
                    return;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
                remaining -= read;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
