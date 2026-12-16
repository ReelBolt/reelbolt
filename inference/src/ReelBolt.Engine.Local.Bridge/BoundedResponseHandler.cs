using System.Net;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>Caps how many bytes a provider response may carry: a longer one is refused by name instead of being read into memory.</summary>
public sealed class BoundedResponseHandler : DelegatingHandler
{
    public const long MaxImageResponseBytes = 72L * 1024 * 1024;
    public const long MaxImageDownloadBytes = 50L * 1024 * 1024;
    private readonly long _limit;

    public BoundedResponseHandler(HttpMessageHandler inner, long limit)
        : base(inner)
    {
        _limit = limit;
    }

    public static AiRefusalException TooLarge() =>
        new(AiJobs.OutputTooLargeCode, "The result is larger than the engine accepts, so it was not stored.");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > _limit)
        {
            response.Dispose();
            throw TooLarge();
        }

        var inner = response.Content;
        var bounded = new BoundedContent(inner, _limit);
        foreach (var header in inner.Headers)
        {
            bounded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = bounded;
        return response;
    }

    private sealed class BoundedContent(HttpContent inner, long limit) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var source = await inner.ReadAsStreamAsync().ConfigureAwait(false);
            await using var bounded = new BoundedStream(source, limit);
            await bounded.CopyToAsync(stream).ConfigureAwait(false);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync() =>
            new BoundedStream(await inner.ReadAsStreamAsync().ConfigureAwait(false), limit);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class BoundedStream(Stream inner, long limit) : Stream
    {
        private long _total;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            return Count(read);
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int Count(int read)
        {
            _total += read;
            return _total > limit ? throw TooLarge() : read;
        }
    }
}
