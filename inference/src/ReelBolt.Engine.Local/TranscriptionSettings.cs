using System.Net;

namespace ReelBolt.Engine.Local;

/// <summary>Raised when the transcription environment is set but cannot be used; the message never carries the key.</summary>
public sealed class TranscriptionSettingsException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The one OpenAI-compatible transcription provider the engine was started with: where it is, which model, and the key to call it with.</summary>
public sealed class TranscriptionSettings
{
    public const string EndpointVariable = "REELBOLT_TRANSCRIPTION_ENDPOINT";
    public const string ModelVariable = "REELBOLT_TRANSCRIPTION_MODEL";
    public const string ApiKeyVariable = "REELBOLT_TRANSCRIPTION_API_KEY";
    public const string KeyStdinVariable = "REELBOLT_TRANSCRIPTION_KEY_STDIN";
    public const string KeyUnavailableVariable = "REELBOLT_TRANSCRIPTION_KEY_UNAVAILABLE";
    public const string DefaultModel = "whisper-1";
    public const int MaxModelLength = 128;

    private TranscriptionSettings(Uri endpoint, string model, string apiKey)
    {
        Endpoint = endpoint;
        Model = model;
        ApiKey = apiKey;
    }

    public Uri Endpoint { get; }

    public string Model { get; }

    public string ApiKey { get; }

    public string ProviderHost => Endpoint.Authority;

    public static TranscriptionSettings Create(string endpoint, string? model, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new TranscriptionSettingsException("transcription_config_incomplete", "A transcription key is required.");
        }

        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new TranscriptionSettingsException("transcription_endpoint_invalid", "The transcription endpoint must be a plain http(s) base URL without credentials, a query or a fragment.");
        }

        var allowed = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && IsLoopback(uri));
        if (!allowed)
        {
            throw new TranscriptionSettingsException("transcription_endpoint_insecure", "The transcription endpoint must use https unless it is on this machine.");
        }

        if (IsInternalAddress(uri))
        {
            throw new TranscriptionSettingsException("transcription_endpoint_internal", "The transcription endpoint must not be a private or link-local address.");
        }

        var name = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        if (name.Length > MaxModelLength || name.Any(char.IsControl))
        {
            throw new TranscriptionSettingsException("transcription_model_invalid", "The transcription model name is not valid.");
        }

        return new TranscriptionSettings(uri, name, apiKey.Trim());
    }

    public static bool IsLocalName(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    /// <summary>The settings named by the environment, or null when neither the endpoint nor the key is set. A half-set or invalid configuration throws; it never turns into "not configured".</summary>
    public static TranscriptionSettings? FromEnvironment(Func<string, string?> read)
    {
        var endpoint = Blank(read(EndpointVariable));
        var key = Blank(read(ApiKeyVariable));
        var model = Blank(read(ModelVariable));
        if (endpoint is null && key is null)
        {
            return null;
        }

        if (endpoint is null || key is null)
        {
            throw new TranscriptionSettingsException("transcription_config_incomplete", $"{EndpointVariable} and {ApiKeyVariable} must be set together.");
        }

        return Create(endpoint, model, key);
    }

    public override string ToString() => $"{ProviderHost} ({Model})";

    private static bool IsLoopback(Uri uri) =>
        string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    private static bool IsInternalAddress(Uri uri) =>
        IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && !IPAddress.IsLoopback(address) && IsInternal(address);

    public static bool IsInternal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return IsInternal(address.MapToIPv4());
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] is 0 or 10 or 127
                || (bytes[0] == 100 && bytes[1] is >= 64 and <= 127)
                || (bytes[0] == 169 && bytes[1] == 254)
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168);
        }

        var embedded = EmbeddedIPv4(bytes);
        if (embedded is not null)
        {
            return IsInternal(embedded);
        }

        return address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (bytes[0] & 0xFE) == 0xFC;
    }

    private static IPAddress? EmbeddedIPv4(byte[] bytes)
    {
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
        {
            return new IPAddress(bytes[2..6]);
        }

        var nat64 = bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B && bytes[4..12].All(b => b == 0);
        var compatible = bytes[..12].All(b => b == 0);
        return nat64 || compatible ? new IPAddress(bytes[12..16]) : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>Reads the first line of a stream byte by byte, so whatever follows it stays unread.</summary>
public static class TranscriptionKeyInput
{
    public const int MaxChars = 4096;

    public static async Task<string?> ReadFirstLineAsync(Stream input, TimeSpan timeout, CancellationToken cancellationToken, int maxChars = MaxChars)
    {
        var read = ReadLineAsync(input, maxChars, cancellationToken);
        var finished = await Task.WhenAny(read, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return finished == read ? await read.ConfigureAwait(false) : null;
    }

    private static async Task<string?> ReadLineAsync(Stream input, int maxChars, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count <= maxChars)
        {
            if (await input.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 0)
            {
                break;
            }

            if (one[0] == (byte)'\n')
            {
                return Clean(bytes);
            }

            bytes.Add(one[0]);
        }

        return bytes.Count > maxChars ? null : Clean(bytes);
    }

    private static string? Clean(List<byte> bytes)
    {
        var line = System.Text.Encoding.UTF8.GetString([.. bytes]).Trim();
        return line.Length == 0 ? null : line;
    }
}
