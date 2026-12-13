using System.Text;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class MessageTooLargeException(long length, int limit)
    : Exception($"message of {length} bytes exceeds the {limit} byte limit")
{
    public const string Code = "ENGINE_MESSAGE_TOO_LARGE";
}

internal sealed class FramingException(string message) : Exception(message)
{
    public const string Code = "ENGINE_BAD_FRAMING";
}

internal static class RpcFraming
{
    public const int DefaultMaxMessageBytes = 16 * 1024 * 1024;
    public const int MaxHeaderBytes = 1024;
    private const string ContentLength = "content-length";

    public static async Task<byte[]?> ReadMessageAsync(Stream input, int maxMessageBytes, CancellationToken cancellationToken)
    {
        var header = await ReadHeaderAsync(input, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return null;
        }

        var length = ParseContentLength(header);
        if (length > maxMessageBytes)
        {
            throw new MessageTooLargeException(length, maxMessageBytes);
        }

        var body = new byte[length];
        try
        {
            await input.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new FramingException("stream ended inside a message body");
        }

        return body;
    }

    public static async Task WriteMessageAsync(Stream output, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReadHeaderAsync(Stream input, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeaderBytes];
        var count = 0;
        var one = new byte[1];
        while (true)
        {
            if (await input.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
            {
                return count == 0 ? null : throw new FramingException("stream ended inside a header");
            }

            if (count == buffer.Length)
            {
                throw new FramingException($"header exceeds {MaxHeaderBytes} bytes");
            }

            buffer[count++] = one[0];
            if (count >= 4 && buffer[count - 4] == '\r' && buffer[count - 3] == '\n' && buffer[count - 2] == '\r' && buffer[count - 1] == '\n')
            {
                return Encoding.ASCII.GetString(buffer, 0, count);
            }
        }
    }

    private static long ParseContentLength(string header)
    {
        foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !line.AsSpan(0, colon).Trim().Equals(ContentLength, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (long.TryParse(line.AsSpan(colon + 1).Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length))
            {
                return length;
            }

            throw new FramingException("Content-Length is not a non-negative integer");
        }

        throw new FramingException("header has no Content-Length");
    }
}
