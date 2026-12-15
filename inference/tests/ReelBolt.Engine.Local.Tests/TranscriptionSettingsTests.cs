using AwesomeAssertions;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TranscriptionSettingsTests
{
    private const string Key = "sk-secret-value";

    private static Func<string, string?> Env(params (string Name, string Value)[] values) =>
        name => values.Where(v => v.Name == name).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void An_environment_without_endpoint_or_key_is_not_configured()
    {
        TranscriptionSettings.FromEnvironment(Env()).Should().BeNull();
        TranscriptionSettings.FromEnvironment(Env((TranscriptionSettings.ModelVariable, "whisper-2"))).Should().BeNull();
        TranscriptionSettings.FromEnvironment(Env((TranscriptionSettings.EndpointVariable, "  "), (TranscriptionSettings.ApiKeyVariable, ""))).Should().BeNull();
    }

    [Fact]
    public void An_https_endpoint_with_a_key_is_configured_with_the_default_model()
    {
        var settings = TranscriptionSettings.FromEnvironment(Env(
            (TranscriptionSettings.EndpointVariable, "https://api.example.test/v1"), (TranscriptionSettings.ApiKeyVariable, Key)))!;

        settings.ProviderHost.Should().Be("api.example.test");
        settings.Model.Should().Be("whisper-1");
        settings.ApiKey.Should().Be(Key);
        settings.ToString().Should().NotContain(Key);
    }

    [Theory]
    [InlineData("http://127.0.0.1:9000/v1", "127.0.0.1:9000")]
    [InlineData("http://localhost:9000/v1", "localhost:9000")]
    [InlineData("http://[::1]:9000/v1", "[::1]:9000")]
    public void A_loopback_endpoint_may_use_plain_http(string endpoint, string host)
    {
        TranscriptionSettings.Create(endpoint, "whisper-2", Key).ProviderHost.Should().Be(host);
    }

    [Theory]
    [InlineData("http://api.example.test/v1", "transcription_endpoint_insecure")]
    [InlineData("ftp://api.example.test/v1", "transcription_endpoint_insecure")]
    [InlineData("not a url", "transcription_endpoint_invalid")]
    [InlineData("https://user:pw@api.example.test/v1", "transcription_endpoint_invalid")]
    [InlineData("https://api.example.test/v1?key=abc", "transcription_endpoint_invalid")]
    public void An_unusable_endpoint_is_refused_with_a_named_code_and_no_secret_in_the_message(string endpoint, string code)
    {
        var failure = Assert.Throws<TranscriptionSettingsException>(() => TranscriptionSettings.Create(endpoint, null, Key));

        failure.Code.Should().Be(code);
        failure.Message.Should().NotContain(Key).And.NotContain("pw");
    }

    [Theory]
    [InlineData("https://[64:ff9b::a00:1]/v1")]
    [InlineData("https://[64:ff9b::7f00:1]/v1")]
    [InlineData("https://[::10.0.0.1]/v1")]
    [InlineData("https://[2002:a00:1::1]/v1")]
    [InlineData("https://[2002:a9fe:a9fe::1]/v1")]
    [InlineData("https://[::ffff:192.168.1.1]/v1")]
    public void An_internal_address_hidden_in_an_ipv6_form_is_refused(string endpoint)
    {
        Assert.Throws<TranscriptionSettingsException>(() => TranscriptionSettings.Create(endpoint, null, Key)).Code.Should().Be("transcription_endpoint_internal");
    }

    [Theory]
    [InlineData("https://[64:ff9b::808:808]/v1")]
    [InlineData("https://[2002:808:808::1]/v1")]
    public void A_public_address_in_an_ipv6_form_is_allowed(string endpoint)
    {
        TranscriptionSettings.Create(endpoint, null, Key).Should().NotBeNull();
    }

    [Theory]
    [InlineData("https://10.0.0.5/v1")]
    [InlineData("https://192.168.1.2/v1")]
    [InlineData("https://172.20.0.1/v1")]
    [InlineData("https://169.254.169.254/latest")]
    [InlineData("https://[fe80::1]/v1")]
    [InlineData("https://[fd00::1]/v1")]
    [InlineData("https://0.0.0.0/v1")]
    public void A_private_or_link_local_address_is_refused_even_over_https(string endpoint)
    {
        Assert.Throws<TranscriptionSettingsException>(() => TranscriptionSettings.Create(endpoint, null, Key)).Code.Should().Be("transcription_endpoint_internal");
    }

    [Theory]
    [InlineData("https://127.0.0.1:9000/v1")]
    [InlineData("https://8.8.8.8/v1")]
    [InlineData("http://127.5.5.5:9000/v1")]
    public void Loopback_over_https_and_public_addresses_are_allowed(string endpoint)
    {
        TranscriptionSettings.Create(endpoint, null, Key).Should().NotBeNull();
    }

    [Fact]
    public void A_model_name_is_at_most_128_characters_without_control_characters()
    {
        TranscriptionSettings.Create("https://api.example.test/v1", new string('m', 128), Key).Should().NotBeNull();
        Assert.Throws<TranscriptionSettingsException>(() => TranscriptionSettings.Create("https://api.example.test/v1", new string('m', 129), Key));
        Assert.Throws<TranscriptionSettingsException>(() => TranscriptionSettings.Create("https://api.example.test/v1", "a\nb", Key));
    }

    [Fact]
    public void A_half_set_environment_is_refused_not_ignored()
    {
        var onlyEndpoint = Assert.Throws<TranscriptionSettingsException>(() =>
            TranscriptionSettings.FromEnvironment(Env((TranscriptionSettings.EndpointVariable, "https://api.example.test/v1"))));
        var onlyKey = Assert.Throws<TranscriptionSettingsException>(() =>
            TranscriptionSettings.FromEnvironment(Env((TranscriptionSettings.ApiKeyVariable, Key))));

        onlyEndpoint.Code.Should().Be("transcription_config_incomplete");
        onlyKey.Code.Should().Be("transcription_config_incomplete");
        onlyKey.Message.Should().NotContain(Key);
    }

    [Fact]
    public async Task The_key_is_the_first_line_of_the_stream_and_the_rest_stays_unread()
    {
        using var input = new MemoryStream("sk-from-pipe\r\nlifecycle"u8.ToArray());

        var key = await TranscriptionKeyInput.ReadFirstLineAsync(input, TimeSpan.FromSeconds(5), CancellationToken.None);

        key.Should().Be("sk-from-pipe");
        input.ReadByte().Should().Be('l');
    }

    [Fact]
    public async Task A_missing_empty_or_oversized_key_line_is_null()
    {
        (await TranscriptionKeyInput.ReadFirstLineAsync(new MemoryStream(), TimeSpan.FromSeconds(5), CancellationToken.None)).Should().BeNull();
        (await TranscriptionKeyInput.ReadFirstLineAsync(new MemoryStream("\n"u8.ToArray()), TimeSpan.FromSeconds(5), CancellationToken.None)).Should().BeNull();
        (await TranscriptionKeyInput.ReadFirstLineAsync(new MemoryStream(new byte[TranscriptionKeyInput.MaxChars + 10]), TimeSpan.FromSeconds(5), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_silent_stream_that_ignores_cancellation_times_out_to_null()
    {
        using var never = new BlockingStream();

        (await TranscriptionKeyInput.ReadFirstLineAsync(never, TimeSpan.FromMilliseconds(100), CancellationToken.None)).Should().BeNull();
    }

    private sealed class BlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await new TaskCompletionSource().Task;
            return 0;
        }
    }
}
