using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Inference;

namespace ReelBolt.Engine.Local.Bridge;

/// <summary>The runner's loopback broker: it signs each call as the paired device and forwards it to ReelBolt cloud. The engine holds only the broker's one-time token.</summary>
public sealed class CloudBrokerClient : IDisposable
{
    public const string CloudPrefix = "/api/v1/device/cloud/";
    private const int MaxErrorChars = 4096;
    private const int MaxMessageChars = 300;
    private readonly HttpClient _http;

    public CloudBrokerClient(AiCloudLink link, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = new Uri(link.BrokerUrl.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(300),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", link.Token);
    }

    public static readonly JsonSerializerOptions BodyOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken)
    {
        using var request = Request(method, path, body);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await RefuseUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? throw new HttpRequestException("The cloud answered with something other than an object.");
    }

    public async Task<(Stream Content, string? ContentType, IDisposable Owner)> OpenAsync(string path, CancellationToken cancellationToken)
    {
        var request = Request(HttpMethod.Get, path, null);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        try
        {
            await RefuseUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return (content, response.Content.Headers.ContentType?.MediaType, new Disposables(request, response));
        }
        catch
        {
            response.Dispose();
            request.Dispose();
            throw;
        }
    }

    public void Dispose() => _http.Dispose();

    private static HttpRequestMessage Request(HttpMethod method, string path, JsonObject? body)
    {
        var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(BodyOptions), Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static async Task RefuseUnlessOkAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var (code, message, feature) = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        switch (status)
        {
            case 401 when code == "ai_device_not_accepted":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud no longer accepts this computer. Sign in again in the ReelBolt app: Settings > This computer.");
            case 401:
                throw new AiRefusalException(AiAccess.NotSignedInCode, AiAccess.NotSignedInMessage);
            case 502 when code == "ai_cloud_unreachable":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud could not be reached. Try again in a moment.");
            case 502 when code == "ai_cloud_response_too_large":
                throw new AiRefusalException(code, message ?? "ReelBolt sent back more data than this computer accepts.");
            case 402:
                throw new AiRefusalException(code ?? "INSUFFICIENT_CREDITS", message ?? "You do not have enough ReelBolt credits for this. Buy credits in the ReelBolt dashboard.");
            case 403:
                throw new AiRefusalException(code ?? "PLAN_NOT_ENTITLED", message ?? $"Your ReelBolt plan does not include {feature ?? "this"}.");
            case 404 when code == "CLOUD_PROVIDER_NOT_CONFIGURED":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud has no provider for this yet.");
            case 409 when code is not null:
                throw new AiRefusalException(code, message ?? "ReelBolt cloud refused the request.");
            case 400 when code is "CONTENT_BLOCKED" or "CLOUD_REQUEST_INVALID" or "CLOUD_RESOLUTION_UNKNOWN" or "CLOUD_VOICE_NOT_ALLOWED" or "CLOUD_IMAGE_SOURCE_INVALID" or "CLOUD_IMAGE_SOURCE_TOO_LARGE":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud refused this request.");
            case 503 when code == "CLOUD_CREDITS_UNAVAILABLE":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud cannot check your credits right now. Try again in a moment.");
            case 404 when code == "CLOUD_JOB_NOT_FOUND":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud has no record of this job.");
            case 410 when code == "CLOUD_RESULT_EXPIRED":
                throw new AiRefusalException(code, message ?? "The result is no longer available.");
            case 429 when code is "CLOUD_TOO_MANY_JOBS" or "CLOUD_RATE_LIMITED":
                throw new AiRefusalException(code, message ?? "ReelBolt cloud is busy. Try again in a moment.");
            case 429:
                throw new AiRefusalException("ai_rate_limited", "ReelBolt cloud is busy. Try again in a moment.");
            default:
                throw new HttpRequestException($"The cloud answered {status}.");
        }
    }

    private static async Task<(string? Code, string? Message, string? Feature)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxErrorChars];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
        }

        try
        {
            var body = JsonNode.Parse(buffer.AsMemory(0, total).Span) as JsonObject;
            return (Bounded(body?["code"], 64) ?? Bounded(body?["error"], 64), Bounded(body?["message"], MaxMessageChars), Bounded(body?["feature"], 64));
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static string? Bounded(JsonNode? node, int max) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && text.All(c => !char.IsControl(c))
            ? text.Length > max ? text[..max] : text
            : null;

    private sealed class Disposables(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
            {
                item.Dispose();
            }
        }
    }
}

/// <summary>An AI capability run by ReelBolt cloud through the runner's broker: credits are held there, the provider runs there, and the result comes back as bytes.</summary>
public sealed partial class CloudAiOperation(string capability, CloudBrokerClient broker) : IAiOperation, IAiVideoOptions
{
    private static readonly string[] HostedResolutions = ["720p", "1080p", "4k"];

    private static readonly string[] HostedKnownResolutions = ["480p", "512p", "720p", "768p", "1080p", "1440p", "2k", "2160p", "4k", "uhd"];

    public AiVideoOptions Options() => capability == AiCapabilityIds.Image ? new AiVideoOptions(null, AiImageParameters.HostedRatios) : new AiVideoOptions(HostedResolutions, null);

    public void Validate(JsonObject parameters)
    {
        if (capability != AiCapabilityIds.Voice)
        {
            Body(parameters);
        }
    }

    private const string VoiceRoute = "speech";
    private const string VideoRoute = "video";
    private const string ImageRoute = "image";

    public string Capability => capability;

    public async Task<AiEstimate> EstimateAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var answer = await broker.SendAsync(HttpMethod.Post, Route("estimate"), Body(parameters), cancellationToken).ConfigureAwait(false);
        var credits = Number(answer, "credits");
        return new AiEstimate(
            AiEstimateKinds.Credits, Number(answer, "creditsLow") ?? credits, Number(answer, "creditsHigh") ?? credits, Number(answer, "balanceCredits"),
            answer["affordable"] is not JsonValue flag || !flag.TryGetValue<bool>(out var affordable) || affordable, Text(answer, "code"), Text(answer, "message"));
    }

    public async Task<AiRemoteJob> StartAsync(JsonObject parameters, AiEstimate accepted, CancellationToken cancellationToken)
    {
        var body = Body(parameters);
        body["acceptCredits"] = accepted.High ?? accepted.Low ?? 0m;
        var answer = await broker.SendAsync(HttpMethod.Post, Route("start"), body, cancellationToken).ConfigureAwait(false);
        return new AiRemoteJob(JobId(Text(answer, "jobId")));
    }

    public async Task<AiPoll> PollAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        var answer = await broker.SendAsync(HttpMethod.Get, $"{CloudBrokerClient.CloudPrefix}jobs/{JobId(job.Id)}", null, cancellationToken).ConfigureAwait(false);
        var state = Text(answer, "state") ?? string.Empty;
        return state switch
        {
            AiJobStates.Queued or AiJobStates.Running or AiJobStates.Succeeded or AiJobStates.Cancelled => new AiPoll(state),
            _ => new AiPoll(AiJobStates.Failed, Text(answer, "errorCode") ?? AiAccess.ProviderFailedCode, Text(answer, "message") ?? AiAccess.ProviderFailedMessage),
        };
    }

    public async Task<AiOutput> ResultAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        var (content, contentType, owner) = await broker.OpenAsync($"{CloudBrokerClient.CloudPrefix}jobs/{JobId(job.Id)}/result", cancellationToken).ConfigureAwait(false);
        if (capability != AiCapabilityIds.Image)
        {
            return new AiOutput(content, ExtensionOf(contentType), owner);
        }

        using (owner)
        {
            var picture = await ReadPictureAsync(content, cancellationToken).ConfigureAwait(false);
            return new AiOutput(new MemoryStream(picture, writable: false), AiImageParameters.ExtensionOf(picture));
        }
    }

    private static async Task<byte[]> ReadPictureAsync(Stream content, CancellationToken cancellationToken)
    {
        using var kept = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (kept.Length + read > AiJobs.MaxImageBytes)
            {
                throw BoundedResponseHandler.TooLarge();
            }

            kept.Write(buffer, 0, read);
        }

        return kept.ToArray();
    }

    public async Task CancelAsync(AiRemoteJob job, CancellationToken cancellationToken) =>
        await broker.SendAsync(HttpMethod.Post, $"{CloudBrokerClient.CloudPrefix}jobs/{JobId(job.Id)}/cancel", new JsonObject(), cancellationToken).ConfigureAwait(false);

    private static string JobId(string? id) =>
        id is not null && JobIdPattern().IsMatch(id) ? id : throw new HttpRequestException("The cloud answered with a job id the engine does not accept.");

    private string Route(string action) => $"{CloudBrokerClient.CloudPrefix}{RouteName()}/{action}";

    private string RouteName() => capability switch
    {
        AiCapabilityIds.Voice => VoiceRoute,
        AiCapabilityIds.Image => ImageRoute,
        _ => VideoRoute,
    };

    private string ExtensionOf(string? contentType) => contentType?.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
        "audio/ogg" or "audio/opus" => ".ogg",
        "video/mp4" => ".mp4",
        "video/webm" => ".webm",
        "video/quicktime" => ".mov",
        _ => capability == AiCapabilityIds.Voice ? ".wav" : ".mp4",
    };

    private JsonObject Body(JsonObject parameters)
    {
        if (capability == AiCapabilityIds.Voice)
        {
            var body = new JsonObject { ["text"] = AiParameters.RequiredText(parameters, "text", AiParameters.MaxVoiceChars, $"Write the text to speak, up to {AiParameters.MaxVoiceChars} characters.") };
            Copy(body, "voiceId", AiParameters.Token(parameters, "voiceId", 128));
            Copy(body, "language", AiParameters.Token(parameters, "language", 16));
            Copy(body, "format", AiParameters.Token(parameters, "format", 8)?.ToLowerInvariant());
            return body;
        }

        if (capability == AiCapabilityIds.Image)
        {
            return ImageBody(parameters);
        }

        return new JsonObject
        {
            ["prompt"] = AiParameters.RequiredText(parameters, "prompt", AiParameters.MaxPromptChars, $"Describe the clip, up to {AiParameters.MaxPromptChars} characters."),
            ["durationSec"] = AiParameters.WholeNumber(parameters, "durationSec", 1, AiParameters.MaxDurationSeconds),
            ["resolution"] = HostedResolution(AiParameters.Token(parameters, "resolution", 16) ?? throw new AiParameterException("'resolution' is required.")),
            ["aspectRatio"] = AiParameters.Ratio(parameters),
        };
    }

    private static JsonObject ImageBody(JsonObject parameters)
    {
        var request = AiImageParameters.Read(parameters, AiImageParameters.HostedRatios, AiImageLimits.CloudSourceBytes);
        var body = new JsonObject
        {
            ["mode"] = request.Mode,
            ["prompt"] = request.Prompt,
        };
        Copy(body, "aspectRatio", request.AspectRatio);
        Copy(body, "sourceImage", request.SourceBase64);
        if (Encoding.UTF8.GetByteCount(body.ToJsonString(CloudBrokerClient.BodyOptions)) + AiImageLimits.CloudBodyMargin > AiImageLimits.CloudBodyBytes)
        {
            throw new AiParameterException(AiImageLimits.TooLargeMessage(AiImageLimits.CloudSourceBytes), AiImageLimits.SourceTooLargeCode);
        }

        return body;
    }

    private static string HostedResolution(string label) =>
        HostedKnownResolutions.Contains(label, StringComparer.OrdinalIgnoreCase)
            ? label
            : throw new AiParameterException($"{label} is not offered; ReelBolt cloud offers {string.Join(", ", HostedResolutions)}.", AiParameterException.ResolutionUnsupportedCode);

    private static void Copy(JsonObject body, string name, string? value)
    {
        if (value is not null)
        {
            body[name] = value;
        }
    }

    private static decimal? Number(JsonObject answer, string name) =>
        answer[name] is JsonValue value && value.TryGetValue<decimal>(out var number) ? number : null;

    private static string? Text(JsonObject answer, string name) =>
        answer[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text.Length > 300 ? text[..300] : text
            : null;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex JobIdPattern();
}

/// <summary>Chooses the operation that runs each capability in its configured mode.</summary>
public sealed class AiOperationSet : IAiOperations, IDisposable
{
    private readonly Dictionary<string, IAiOperation> _operations = [];
    private readonly CloudBrokerClient? _broker;

    public AiOperationSet(AiConfig config, ISpeechSynthesisClientFactory? speech = null, IVideoGenerationClientFactory? video = null, HttpMessageHandler? brokerHandler = null, IImageClientFactory? image = null)
    {
        _broker = config.Cloud is null ? null : new CloudBrokerClient(config.Cloud, brokerHandler);
        foreach (var capability in AiCapabilityIds.All)
        {
            var setup = config.Capability(capability);
            if (setup.Mode == AiModes.Cloud && _broker is not null)
            {
                _operations[capability] = new CloudAiOperation(capability, _broker);
            }
            else if (setup.Mode == AiModes.Key && setup.Provider is { } provider)
            {
                _operations[capability] = capability switch
                {
                    AiCapabilityIds.Voice => new OwnKeyVoiceOperation(provider, speech ?? new OwnKeySpeechClientFactory(provider)),
                    AiCapabilityIds.Image => new OwnKeyImageOperation(provider, image ?? new OwnKeyImageClientFactory(provider)),
                    _ => new OwnKeyVideoOperation(provider, video ?? new OwnKeyVideoClientFactory(provider)),
                };
            }
        }
    }

    public IAiOperation? For(string capability) => _operations.GetValueOrDefault(capability);

    public void Dispose() => _broker?.Dispose();
}
