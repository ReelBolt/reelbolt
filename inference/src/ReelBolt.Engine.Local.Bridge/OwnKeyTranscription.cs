using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Engine.Local.Bridge;

public sealed class OwnKeyTranscriptionClientFactory(TranscriptionSettings settings) : ITranscriptionClientFactory
{
    private readonly Lazy<ITranscriptionClient> _client = new(() => new OwnKeyTranscriptionClient(settings));

    public ITranscriptionClient Get(ResolvedTranscriptionProvider provider) => _client.Value;
}

public sealed class OwnKeyTranscriptionClient : ITranscriptionClient
{
    private const int TimeoutSeconds = 300;
    private readonly HttpClient _http;
    private readonly string _model;

    public OwnKeyTranscriptionClient(TranscriptionSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _model = settings.Model;
        var resolver = resolve ?? ((host, token) => Dns.GetHostAddressesAsync(host, token));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, resolver, token),
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(settings.Endpoint.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken token)
    {
        var addresses = await resolve(endpoint.Host, token).ConfigureAwait(false);
        if (!TranscriptionSettings.IsLocalName(endpoint.Host) && (addresses.Length == 0 || addresses.Any(TranscriptionSettings.IsInternal)))
        {
            throw new HttpRequestException("transcription_endpoint_internal: the provider host resolves to an internal address.");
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

    public async Task<TranscriptResult> TranscribeAsync(Stream wav, string fileName, string? language, bool wordTimestamps, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(wav);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "file", fileName);
        form.Add(new StringContent(_model), "model");
        form.Add(new StringContent("verbose_json"), "response_format");
        form.Add(new StringContent("segment"), "timestamp_granularities[]");
        if (wordTimestamps)
        {
            form.Add(new StringContent("word"), "timestamp_granularities[]");
        }

        if (!string.IsNullOrWhiteSpace(language))
        {
            form.Add(new StringContent(language), "language");
        }

        using var response = await _http.PostAsync("audio/transcriptions", form, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The transcription provider answered {(int)response.StatusCode}.");
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var segments = new List<TranscriptSegment>();
        var words = new List<TranscriptWord>();
        if (root.TryGetProperty("segments", out var segmentList) && segmentList.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in segmentList.EnumerateArray())
            {
                segments.Add(new TranscriptSegment(
                    segment.GetProperty("text").GetString() ?? string.Empty, segment.GetProperty("start").GetDouble(), segment.GetProperty("end").GetDouble(),
                    Optional(segment, "no_speech_prob"), Optional(segment, "avg_logprob"), Optional(segment, "compression_ratio")));
            }
        }

        if (root.TryGetProperty("words", out var wordList) && wordList.ValueKind == JsonValueKind.Array)
        {
            foreach (var word in wordList.EnumerateArray())
            {
                words.Add(new TranscriptWord(word.GetProperty("word").GetString() ?? string.Empty, word.GetProperty("start").GetDouble(), word.GetProperty("end").GetDouble(), Confidence: Optional(word, "probability")));
            }
        }

        var text = root.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? string.Empty : string.Empty;
        var detected = root.TryGetProperty("language", out var languageElement) ? languageElement.GetString() : null;
        return new TranscriptResult(text, segments, words, detected);
    }

    private static double? Optional(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}
