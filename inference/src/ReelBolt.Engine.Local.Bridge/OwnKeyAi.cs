using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;

namespace ReelBolt.Engine.Local.Bridge;

internal static partial class AiParameters
{
    public const int MaxVoiceChars = 4096;
    public const int MaxPromptChars = 2000;
    public const int MaxDurationSeconds = 60;

    public static string RequiredText(JsonObject parameters, string name, int max, string message)
    {
        var value = Optional(parameters, name)?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > max)
        {
            throw new AiParameterException(message);
        }

        return value;
    }

    public static string? Optional(JsonObject parameters, string name) =>
        parameters[name] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => text,
            _ => throw new AiParameterException($"'{name}' must be text."),
        };

    public static string? Token(JsonObject parameters, string name, int max)
    {
        var value = Optional(parameters, name)?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.Length > max || value.Any(char.IsControl))
        {
            throw new AiParameterException($"'{name}' is not valid.");
        }

        return value;
    }

    public static double? Number(JsonObject parameters, string name, double min, double max)
    {
        if (parameters[name] is null)
        {
            return null;
        }

        if (parameters[name] is not JsonValue value || !value.TryGetValue<double>(out var number) || number < min || number > max)
        {
            throw new AiParameterException($"'{name}' must be a number from {min} to {max}.");
        }

        return number;
    }

    public static int WholeNumber(JsonObject parameters, string name, int min, int max)
    {
        if (parameters[name] is not JsonValue value || !value.TryGetValue<int>(out var number) || number < min || number > max)
        {
            throw new AiParameterException($"'{name}' must be a whole number from {min} to {max}.");
        }

        return number;
    }

    public static string Ratio(JsonObject parameters)
    {
        var ratio = Token(parameters, "aspectRatio", 8);
        return ratio is not null && RatioPattern().IsMatch(ratio) ? ratio : throw new AiParameterException("'aspectRatio' must look like 16:9.");
    }

    [GeneratedRegex(@"^\d{1,2}:\d{1,2}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RatioPattern();
}

public sealed class OwnKeySpeechClientFactory(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : ISpeechSynthesisClientFactory
{
    private const int TimeoutSeconds = 180;
    private readonly Lazy<ISpeechSynthesisClient> _client = new(() => Build(settings, resolve));

    public ISpeechSynthesisClient Get(ResolvedSpeechSynthesisProvider provider) => _client.Value;

    private static ISpeechSynthesisClient Build(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve)
    {
        var http = new HttpClient(OwnKeyHttp.CreateHandler("ai_endpoint_internal", resolve))
        {
            BaseAddress = new Uri(settings.Endpoint.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        if (settings.ApiKey.Length > 0)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        return settings.Kind == AiProviderKinds.FishAudio
            ? new FishAudioSpeechSynthesisClient(http, settings.Model)
            : new OpenAICompatibleSpeechSynthesisClient(http, settings.Model);
    }
}

public sealed class OwnKeyVideoClientFactory(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : IVideoGenerationClientFactory
{
    private const int TimeoutSeconds = 120;
    private readonly Lazy<IVideoGenerationClient> _client = new(() => Build(settings, resolve));

    public IVideoGenerationClient Get(ResolvedVideoGenerationProvider provider) => _client.Value;

    private static IVideoGenerationClient Build(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve)
    {
        var http = new HttpClient(OwnKeyHttp.CreateHandler("ai_endpoint_internal", resolve))
        {
            BaseAddress = settings.Endpoint,
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        var download = new HttpClient(GeneratedClipUrlGuard.CreateUserUrlHandler()) { Timeout = TimeSpan.FromSeconds(TimeoutSeconds) };
        return settings.Kind switch
        {
            AiProviderKinds.MiniMax => new MiniMaxVideoGenerationClient(http, settings.ApiKey, downloadClient: download),
            AiProviderKinds.Higgsfield => new HiggsfieldVideoGenerationClient(http, settings.ApiKey, downloadClient: download),
            _ => new ComfyUiVideoGenerationClient(http, settings.ApiKey),
        };
    }
}

/// <summary>Voice-over with the customer's own key: synthesis is one provider call, so the job holds the audio until the engine stores it.</summary>
public sealed class OwnKeyVoiceOperation(AiProviderSettings settings, ISpeechSynthesisClientFactory factory) : IAiOperation
{
    private const double MinSpeed = 0.5;
    private const double MaxSpeed = 2.0;
    private readonly ConcurrentDictionary<string, Running> _running = new();

    public string Capability => AiCapabilityIds.Voice;

    public Task<AiEstimate> EstimateAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var request = Parse(parameters);
        var price = PricePerByte();
        var cost = price is null ? (decimal?)null : price.Value * Encoding.UTF8.GetByteCount(request.Text);
        return Task.FromResult(new AiEstimate(AiEstimateKinds.ProviderUsd, cost, cost));
    }

    public Task<AiRemoteJob> StartAsync(JsonObject parameters, AiEstimate accepted, CancellationToken cancellationToken)
    {
        var request = Parse(parameters);
        var client = factory.Get(new ResolvedSpeechSynthesisProvider(null, settings.ProviderHost, ProviderKind(), settings.Endpoint.AbsoluteUri, settings.Model ?? string.Empty, settings.ApiKey, 180, IsPlatformManaged: false));
        var id = Guid.NewGuid().ToString("N");
        var cancel = new CancellationTokenSource();
        _running[id] = new Running(Task.Run(() => client.SynthesizeAsync(request, cancel.Token), CancellationToken.None), cancel);
        return Task.FromResult(new AiRemoteJob(id));
    }

    public Task<AiPoll> PollAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (!_running.TryGetValue(job.Id, out var running))
        {
            return Task.FromResult(new AiPoll(AiJobStates.Failed, AiAccess.ProviderFailedCode, AiAccess.ProviderFailedMessage));
        }

        if (!running.Speech.IsCompleted)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Running));
        }

        if (running.Speech.IsCompletedSuccessfully)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Succeeded));
        }

        Forget(job);
        if (running.Speech.IsCanceled)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Cancelled));
        }

        var failure = AiFailures.Of(running.Speech.Exception!);
        return Task.FromResult(new AiPoll(AiJobStates.Failed, failure.Code, failure.Message));
    }

    public async Task<AiOutput> ResultAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (!_running.TryGetValue(job.Id, out var running))
        {
            throw new AiRefusalException(AiAccess.ProviderFailedCode, AiAccess.ProviderFailedMessage);
        }

        var speech = await running.Speech.ConfigureAwait(false);
        Forget(job);
        return new AiOutput(speech.Wav, ExtensionOf(speech.ContentType));
    }

    public Task CancelAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (_running.TryGetValue(job.Id, out var running))
        {
            running.Cancel.Cancel();
        }

        return Task.CompletedTask;
    }

    private static string ExtensionOf(string contentType) => contentType.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => ".mp3",
        "audio/ogg" or "audio/opus" => ".ogg",
        _ => ".wav",
    };

    private void Forget(AiRemoteJob job)
    {
        if (_running.TryRemove(job.Id, out var running))
        {
            running.Cancel.Dispose();
        }
    }

    private InferenceProviderKind ProviderKind() =>
        settings.Kind == AiProviderKinds.FishAudio ? InferenceProviderKind.FishAudio : InferenceProviderKind.OpenAICompatible;

    private decimal? PricePerByte()
    {
        if (settings.IsLoopback)
        {
            return 0m;
        }

        var model = settings.Model ?? (settings.Kind == AiProviderKinds.FishAudio ? "drama-3" : string.Empty);
        var entry = ModelPriceCatalog.All.FirstOrDefault(price =>
            price.ProviderKind == ProviderKind() && price.Capability == InferenceProviderCapability.SpeechSynthesis
            && string.Equals(price.Model, model, StringComparison.OrdinalIgnoreCase) && price.IsPriced);
        return entry is not null && entry.UsdPerUnit.TryGetValue(UsageKind.TtsInputBytes, out var perByte) ? perByte : null;
    }

    private static SpeechRequest Parse(JsonObject parameters)
    {
        var text = AiParameters.RequiredText(parameters, "text", AiParameters.MaxVoiceChars, $"Write the text to speak, up to {AiParameters.MaxVoiceChars} characters.");
        var format = AiParameters.Token(parameters, "format", 8);
        if (format is not null && !string.Equals(format, "wav", StringComparison.OrdinalIgnoreCase))
        {
            throw new AiParameterException("Voice-over with your own key makes wav audio.");
        }

        return new SpeechRequest(
            text, AiParameters.Token(parameters, "voiceId", 128), null, Language: AiParameters.Token(parameters, "language", 16), Speed: AiParameters.Number(parameters, "speed", MinSpeed, MaxSpeed));
    }

    private sealed record Running(Task<SynthesizedSpeech> Speech, CancellationTokenSource Cancel);
}

/// <summary>Video generation with the customer's own key: submit, poll the provider, download the clip.</summary>
public sealed class OwnKeyVideoOperation(AiProviderSettings settings, IVideoGenerationClientFactory factory) : IAiOperation, IAiVideoOptions
{
    private readonly Lazy<IVideoGenerationClient> _client = new(() => factory.Get(new ResolvedVideoGenerationProvider(
        null, settings.ProviderHost, ProviderKind(settings), settings.Endpoint.AbsoluteUri, settings.Model!, settings.ApiKey, 120, IsPlatformManaged: false)));

    public string Capability => AiCapabilityIds.Video;

    public void Validate(JsonObject parameters) => Parse(parameters);

    public AiVideoOptions Options()
    {
        VideoGenerationCapabilities? capabilities;
        try
        {
            capabilities = Capabilities();
        }
        catch (Exception ex) when (ex is AiParameterException or ArgumentException)
        {
            capabilities = null;
        }

        return capabilities is null
            ? new AiVideoOptions(null, null)
            : new AiVideoOptions(
                capabilities.PricePerSecondByResolution.Count > 0 ? capabilities.PricePerSecondByResolution.Keys.Select(label => label.ToLowerInvariant()).ToArray() : null,
                capabilities.AllowedRatios.Count > 0 ? capabilities.AllowedRatios : null);
    }

    public async Task<AiEstimate> EstimateAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var request = Parse(parameters);
        if (settings.Kind == AiProviderKinds.ComfyUi)
        {
            return new AiEstimate(AiEstimateKinds.ProviderUsd, 0m, 0m);
        }

        try
        {
            var quote = await _client.Value.QuoteClipAsync(new VideoGenerationPriceQuery(request.Model, request.Resolution, request.Ratio, request.DurationSeconds), cancellationToken).ConfigureAwait(false);
            return new AiEstimate(AiEstimateKinds.ProviderUsd, quote.TotalUsd, quote.TotalUsd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return new AiEstimate(AiEstimateKinds.ProviderUsd, null, null);
        }
    }

    public async Task<AiRemoteJob> StartAsync(JsonObject parameters, AiEstimate accepted, CancellationToken cancellationToken)
    {
        var request = Parse(parameters) with { IdempotencyKey = Guid.NewGuid().ToString("N") };
        var handle = await _client.Value.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
        return new AiRemoteJob(handle.RemoteJobId);
    }

    public async Task<AiPoll> PollAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        var status = await _client.Value.PollAsync(new ExternalJobHandle(job.Id), cancellationToken).ConfigureAwait(false);
        return status.State switch
        {
            ExternalJobState.Queued => new AiPoll(AiJobStates.Queued),
            ExternalJobState.Running => new AiPoll(AiJobStates.Running),
            ExternalJobState.Succeeded => new AiPoll(AiJobStates.Succeeded),
            ExternalJobState.Cancelled => new AiPoll(AiJobStates.Cancelled),
            _ => new AiPoll(AiJobStates.Failed, AiAccess.ProviderFailedCode, "The provider did not make the clip."),
        };
    }

    public async Task<AiOutput> ResultAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        var status = await _client.Value.PollAsync(new ExternalJobHandle(job.Id), cancellationToken).ConfigureAwait(false);
        if (status.State != ExternalJobState.Succeeded || string.IsNullOrWhiteSpace(status.DownloadUrl))
        {
            throw new AiRefusalException(AiAccess.ProviderFailedCode, "The provider did not hand over the clip.");
        }

        try
        {
            var stream = await _client.Value.DownloadAsync(status.DownloadUrl, cancellationToken).ConfigureAwait(false);
            return new AiOutput(stream, ".mp4");
        }
        catch (Exception ex) when (IsDownloadRefusal(ex))
        {
            throw new AiRefusalException(AiAccess.DownloadRefusedCode, AiAccess.DownloadRefusedMessage);
        }
    }

    private static bool IsDownloadRefusal(Exception ex) => ex.GetBaseException() is NonPublicAddressException
        || (ex is InvalidOperationException && ex.Message.StartsWith("Download URL", StringComparison.Ordinal))
        || (ex is HttpRequestException { StatusCode: { } code } && (int)code is >= 300 and < 400);

    public Task CancelAsync(AiRemoteJob job, CancellationToken cancellationToken) => Task.CompletedTask;

    private static InferenceProviderKind ProviderKind(AiProviderSettings settings) => settings.Kind switch
    {
        AiProviderKinds.MiniMax => InferenceProviderKind.MiniMax,
        AiProviderKinds.Higgsfield => InferenceProviderKind.Higgsfield,
        _ => InferenceProviderKind.ComfyUI,
    };

    private VideoGenerationCapabilities? Capabilities()
    {
        try
        {
            return _client.Value.Describe(settings.Model!);
        }
        catch (NotSupportedException) when (settings.Kind != AiProviderKinds.ComfyUi)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            throw new AiParameterException("The video model set in the ReelBolt app is not one this engine can run.");
        }
    }

    private VideoGenerationRequest Parse(JsonObject parameters)
    {
        var prompt = AiParameters.RequiredText(parameters, "prompt", AiParameters.MaxPromptChars, $"Describe the clip, up to {AiParameters.MaxPromptChars} characters.");
        var duration = AiParameters.WholeNumber(parameters, "durationSec", 1, AiParameters.MaxDurationSeconds);
        var resolution = AiParameters.Token(parameters, "resolution", 16) ?? throw new AiParameterException("'resolution' is required.");
        var ratio = AiParameters.Ratio(parameters);
        var model = settings.Model!;
        var capabilities = Capabilities();
        if (capabilities is not null)
        {
            if (duration < capabilities.MinDurationSeconds || duration > capabilities.MaxDurationSeconds)
            {
                throw new AiParameterException($"This model makes clips of {capabilities.MinDurationSeconds} to {capabilities.MaxDurationSeconds} seconds.");
            }

            if (capabilities.AllowedRatios.Count > 0 && !capabilities.AllowedRatios.Contains(ratio))
            {
                throw new AiParameterException($"This model accepts the aspect ratios {string.Join(", ", capabilities.AllowedRatios)}.");
            }

            if (capabilities.PricePerSecondByResolution.Count > 0)
            {
                resolution = capabilities.PricePerSecondByResolution.Keys.FirstOrDefault(known => string.Equals(known, resolution, StringComparison.OrdinalIgnoreCase))
                    ?? throw new AiParameterException(
                        $"{resolution} is not offered; this model offers {string.Join(", ", capabilities.PricePerSecondByResolution.Keys.Select(label => label.ToLowerInvariant()))}.",
                        AiParameterException.ResolutionUnsupportedCode);
            }
        }

        return new VideoGenerationRequest(model, prompt, duration, resolution, ratio);
    }
}

public sealed class OwnKeyImageClientFactory(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : IImageClientFactory
{
    private const int TimeoutSeconds = 180;
    private readonly Lazy<IImageClient> _client = new(() => Build(settings, resolve));

    public IImageClient Get(ResolvedImageProvider provider) => _client.Value;

    private static IImageClient Build(AiProviderSettings settings, Func<string, CancellationToken, Task<IPAddress[]>>? resolve)
    {
        var http = new HttpClient(new BoundedResponseHandler(OwnKeyHttp.CreateHandler("ai_endpoint_internal", resolve), BoundedResponseHandler.MaxImageResponseBytes))
        {
            BaseAddress = new Uri(settings.Endpoint.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        var download = new HttpClient(new BoundedResponseHandler(GeneratedClipUrlGuard.CreateUserUrlHandler(), BoundedResponseHandler.MaxImageDownloadBytes))
        {
            Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        };
        if (settings.Kind == AiProviderKinds.Fal)
        {
            return new FalAiImageClient(http, settings.ApiKey, download);
        }

        if (settings.ApiKey.Length > 0)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        return new OpenAICompatibleImageClient(http, download);
    }
}

/// <summary>Image generation and editing with the customer's own key: one provider call, so the job holds the picture until the engine stores it.</summary>
public sealed class OwnKeyImageOperation(AiProviderSettings settings, IImageClientFactory factory) : IAiOperation, IAiVideoOptions
{
    private readonly ConcurrentDictionary<string, Running> _running = new();
    private readonly Lazy<IImageClient> _client = new(() => factory.Get(new ResolvedImageProvider(
        null, settings.ProviderHost, ProviderKindOf(settings), InferenceProviderCapability.ImageGeneration, settings.Endpoint.AbsoluteUri, settings.Model!, settings.ApiKey, 180, IsPlatformManaged: false)));

    public string Capability => AiCapabilityIds.Image;

    public AiVideoOptions Options() => new(null, null);

    public void Validate(JsonObject parameters) => Check(AiImageParameters.Read(parameters, null));

    public Task<AiEstimate> EstimateAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var request = AiImageParameters.Read(parameters, null);
        Check(request);
        var price = UnitPrice(request.IsEdit);
        return Task.FromResult(new AiEstimate(AiEstimateKinds.ProviderUsd, price, price));
    }

    public Task<AiRemoteJob> StartAsync(JsonObject parameters, AiEstimate accepted, CancellationToken cancellationToken)
    {
        var request = AiImageParameters.Read(parameters, null);
        Check(request);
        var client = _client.Value;
        var model = settings.Model!;
        var id = Guid.NewGuid().ToString("N");
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        _running[id] = new Running(Task.Run(() => RunAsync(client, model, request, token), CancellationToken.None), cancel);
        return Task.FromResult(new AiRemoteJob(id));
    }

    public Task<AiPoll> PollAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (!_running.TryGetValue(job.Id, out var running))
        {
            return Task.FromResult(new AiPoll(AiJobStates.Failed, AiAccess.ProviderFailedCode, AiAccess.ProviderFailedMessage));
        }

        if (!running.Picture.IsCompleted)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Running));
        }

        if (running.Picture.IsCompletedSuccessfully)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Succeeded));
        }

        Forget(job);
        if (running.Picture.IsCanceled)
        {
            return Task.FromResult(new AiPoll(AiJobStates.Cancelled));
        }

        var failure = AiFailures.Of(running.Picture.Exception!);
        return Task.FromResult(new AiPoll(AiJobStates.Failed, failure.Code, failure.Message));
    }

    public async Task<AiOutput> ResultAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (!_running.TryGetValue(job.Id, out var running))
        {
            throw new AiRefusalException(AiAccess.ProviderFailedCode, AiAccess.ProviderFailedMessage);
        }

        try
        {
            var bytes = await running.Picture.ConfigureAwait(false);
            return new AiOutput(new MemoryStream(bytes, writable: false), AiImageParameters.ExtensionOf(bytes));
        }
        finally
        {
            Forget(job);
        }
    }

    public Task CancelAsync(AiRemoteJob job, CancellationToken cancellationToken)
    {
        if (_running.TryRemove(job.Id, out var running))
        {
            running.Cancel.Cancel();
            running.Cancel.Dispose();
        }

        return Task.CompletedTask;
    }

    private static bool IsDownloadRefusal(Exception ex) => ex.GetBaseException() is NonPublicAddressException
        || (ex is InvalidOperationException && ex.Message.StartsWith("Download URL", StringComparison.Ordinal));

    private static InferenceProviderKind ProviderKindOf(AiProviderSettings settings) =>
        settings.Kind == AiProviderKinds.Fal ? InferenceProviderKind.FalAi : InferenceProviderKind.OpenAICompatible;

    private static async Task<byte[]> RunAsync(IImageClient client, string model, AiImageRequest request, CancellationToken token)
    {
        try
        {
            var bytes = await RequestAsync(client, model, request, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return bytes;
        }
        catch (Exception ex) when (IsDownloadRefusal(ex))
        {
            throw new AiRefusalException(AiAccess.DownloadRefusedCode, AiAccess.DownloadRefusedMessage);
        }
    }

    private static async Task<byte[]> RequestAsync(IImageClient client, string model, AiImageRequest request, CancellationToken token)
    {
        var set = request.IsEdit
            ? await client.EditAsync(new ImageEditRequest(model, request.Prompt, $"data:{AiImageParameters.ContentTypeOf(Convert.FromBase64String(request.SourceBase64!))};base64,{request.SourceBase64}", request.AspectRatio), token).ConfigureAwait(false)
            : await client.GenerateAsync(new ImageGenerationRequest(model, request.Prompt, request.AspectRatio), token).ConfigureAwait(false);
        return set.Images.Count > 0 ? set.Images[0].Bytes : throw new HttpRequestException("The provider returned no picture.");
    }

    private void Check(AiImageRequest request)
    {
        if (settings.Kind != AiProviderKinds.Fal)
        {
            return;
        }

        var edits = _client.Value.Describe(settings.Model!).SupportsInstructionEdit;
        if (request.IsEdit && !edits)
        {
            throw new AiParameterException("The image model set in the ReelBolt app cannot edit pictures.");
        }

        if (!request.IsEdit && edits)
        {
            throw new AiParameterException("The image model set in the ReelBolt app only edits pictures. Choose a picture to edit.");
        }
    }

    private decimal? UnitPrice(bool edit)
    {
        if (settings.IsLoopback)
        {
            return 0m;
        }

        var capability = edit ? InferenceProviderCapability.ImageEdit : InferenceProviderCapability.ImageGeneration;
        var usage = edit ? UsageKind.ImageEditImages : UsageKind.ImageGenImages;
        var entry = ModelPriceCatalog.All.FirstOrDefault(price =>
            price.ProviderKind == ProviderKindOf(settings) && price.Capability == capability
            && string.Equals(price.Model, settings.Model, StringComparison.OrdinalIgnoreCase) && price.IsPriced);
        return entry is not null && entry.UsdPerUnit.TryGetValue(usage, out var perImage) ? perImage : null;
    }

    private void Forget(AiRemoteJob job)
    {
        if (_running.TryRemove(job.Id, out var running))
        {
            running.Cancel.Dispose();
        }
    }

    private sealed record Running(Task<byte[]> Picture, CancellationTokenSource Cancel);
}
