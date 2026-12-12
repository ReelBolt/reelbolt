using System.Text;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class FramingTests
{
    private static byte[] Frame(string body) => Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");

    private sealed class OneByteStream(byte[] data) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position >= data.Length || count == 0)
            {
                return 0;
            }

            buffer[offset] = data[position++];
            return 1;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_message_split_across_single_byte_reads_is_reassembled()
    {
        using var stream = new OneByteStream(Frame("{\"a\":1}"));

        var body = await RpcFraming.ReadMessageAsync(stream, 1024, CancellationToken.None);

        Encoding.UTF8.GetString(body!).Should().Be("{\"a\":1}");
    }

    [Fact]
    public async Task Several_messages_in_one_buffer_are_read_in_order()
    {
        using var stream = new MemoryStream([.. Frame("{\"n\":1}"), .. Frame("{\"n\":2}"), .. Frame("{\"n\":3}")]);

        var first = Encoding.UTF8.GetString((await RpcFraming.ReadMessageAsync(stream, 1024, CancellationToken.None))!);
        var second = Encoding.UTF8.GetString((await RpcFraming.ReadMessageAsync(stream, 1024, CancellationToken.None))!);
        var third = Encoding.UTF8.GetString((await RpcFraming.ReadMessageAsync(stream, 1024, CancellationToken.None))!);
        var end = await RpcFraming.ReadMessageAsync(stream, 1024, CancellationToken.None);

        new[] { first, second, third }.Should().Equal("{\"n\":1}", "{\"n\":2}", "{\"n\":3}");
        end.Should().BeNull();
    }

    [Fact]
    public async Task A_message_over_the_limit_raises_the_named_error()
    {
        using var stream = new MemoryStream(Frame(new string('x', 200)));

        var act = () => RpcFraming.ReadMessageAsync(stream, 100, CancellationToken.None);

        (await act.Should().ThrowAsync<MessageTooLargeException>()).Which.Message.Should().Contain("100");
        MessageTooLargeException.Code.Should().Be("ENGINE_MESSAGE_TOO_LARGE");
    }

    [Fact]
    public async Task A_header_without_a_length_is_a_framing_error()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("Content-Type: x\r\n\r\n{}"));

        var act = () => RpcFraming.ReadMessageAsync(stream, 100, CancellationToken.None);

        await act.Should().ThrowAsync<FramingException>();
    }

    [Fact]
    public async Task A_truncated_body_is_a_framing_error()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("Content-Length: 50\r\n\r\n{}"));

        var act = () => RpcFraming.ReadMessageAsync(stream, 100, CancellationToken.None);

        await act.Should().ThrowAsync<FramingException>();
    }

    [Fact]
    public async Task The_length_header_is_case_insensitive_and_other_headers_are_ignored()
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes("Content-Type: application/vscode-jsonrpc\r\ncontent-length: 2\r\n\r\n{}"));

        var body = await RpcFraming.ReadMessageAsync(stream, 100, CancellationToken.None);

        Encoding.ASCII.GetString(body!).Should().Be("{}");
    }
}
