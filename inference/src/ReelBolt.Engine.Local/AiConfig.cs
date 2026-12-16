using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Local;

/// <summary>Raised when the AI configuration document cannot be used; the message never carries a key.</summary>
public sealed class AiConfigException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The AI capabilities the local engine can run, with the feature id each one reports.</summary>
public static class AiCapabilityIds
{
    public const string Voice = "voice";
    public const string Video = "video";
    public const string Image = "image";
    public const string VoiceFeature = "voice";
    public const string VideoFeature = "video-generation";
    public const string ImageFeature = "image-generation";

    public static readonly IReadOnlyList<string> All = [Voice, Video, Image];

    public static bool IsKnown(string capability) => capability is Voice or Video or Image;

    public static string FeatureOf(string capability) => capability switch
    {
        Voice => VoiceFeature,
        Image => ImageFeature,
        _ => VideoFeature,
    };

    public static string Label(string capability) => capability switch
    {
        Voice => "Voice-over",
        Image => "Image generation",
        _ => "Video generation",
    };
}

/// <summary>The ways a capability can be run: not at all, with the customer's own key, or through ReelBolt cloud.</summary>
public static class AiModes
{
    public const string Off = "off";
    public const string Key = "key";
    public const string Cloud = "cloud";
}

/// <summary>The provider kinds an own-key capability accepts in the configuration document.</summary>
public static class AiProviderKinds
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string FishAudio = "fish-audio";
    public const string MiniMax = "minimax";
    public const string Higgsfield = "higgsfield";
    public const string ComfyUi = "comfyui";
    public const string Fal = "fal";

    public static IReadOnlyList<string> For(string capability) => capability switch
    {
        AiCapabilityIds.Voice => [OpenAiCompatible, FishAudio],
        AiCapabilityIds.Image => [OpenAiCompatible, Fal],
        _ => [MiniMax, Higgsfield, ComfyUi],
    };
}

/// <summary>One own-key provider: where it is, which model, and the key to call it with.</summary>
public sealed class AiProviderSettings
{
    public const int MaxModelLength = 128;

    private AiProviderSettings(string kind, Uri endpoint, string? model, string apiKey)
    {
        Kind = kind;
        Endpoint = endpoint;
        Model = model;
        ApiKey = apiKey;
    }

    public string Kind { get; }

    public Uri Endpoint { get; }

    public string? Model { get; }

    public string ApiKey { get; }

    public string ProviderHost => Endpoint.Authority;

    public bool IsLoopback => TranscriptionSettings.IsLocalName(Endpoint.Host);

    public static AiProviderSettings Create(string capability, string? kind, string? endpoint, string? model, string? apiKey)
    {
        var allowed = AiProviderKinds.For(capability);
        var normalizedKind = kind?.Trim().ToLowerInvariant();
        if (normalizedKind is null || !allowed.Contains(normalizedKind))
        {
            throw new AiConfigException("ai_provider_kind_invalid", $"The {capability} provider kind must be one of: {string.Join(", ", allowed)}.");
        }

        if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new AiConfigException("ai_endpoint_invalid", $"The {capability} endpoint must be a plain http(s) base URL without credentials, a query or a fragment.");
        }

        var loopback = TranscriptionSettings.IsLocalName(uri.Host);
        if (!(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && loopback)))
        {
            throw new AiConfigException("ai_endpoint_insecure", $"The {capability} endpoint must use https unless it is on this machine.");
        }

        if (!loopback && System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var literal) && TranscriptionSettings.IsInternal(literal))
        {
            throw new AiConfigException("ai_endpoint_internal", $"The {capability} endpoint must not be a private or link-local address.");
        }

        var name = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        if (name is not null && (name.Length > MaxModelLength || name.Any(char.IsControl)))
        {
            throw new AiConfigException("ai_model_invalid", $"The {capability} model name is not valid.");
        }

        if (name is null && capability is AiCapabilityIds.Video or AiCapabilityIds.Image)
        {
            throw new AiConfigException("ai_model_invalid", $"A {capability} model is required.");
        }

        var key = apiKey?.Trim() ?? string.Empty;
        if (key.Length == 0 && !(loopback && normalizedKind is AiProviderKinds.OpenAiCompatible or AiProviderKinds.ComfyUi))
        {
            throw new AiConfigException("ai_key_missing", $"A {capability} key is required.");
        }

        return new AiProviderSettings(normalizedKind, uri, name, key);
    }

    public override string ToString() => $"{ProviderHost} ({Model ?? "default"})";
}

/// <summary>How one capability is set up: its mode, its own-key provider when the mode is key, and the per-action spend limit in US dollars.</summary>
public sealed record AiCapabilityConfig(string Mode, AiProviderSettings? Provider, decimal? CapUsd, bool KeyUnavailable = false, string? InvalidReason = null)
{
    public static AiCapabilityConfig Off { get; } = new(AiModes.Off, null, null);

    public static AiCapabilityConfig Invalid(string reason, string mode = AiModes.Off) => new(mode, null, null, false, reason);
}

/// <summary>The runner's loopback broker for ReelBolt cloud: where it listens and the one-time bearer token.</summary>
public sealed class AiCloudLink
{
    private AiCloudLink(Uri brokerUrl, string token)
    {
        BrokerUrl = brokerUrl;
        Token = token;
    }

    public Uri BrokerUrl { get; }

    public string Token { get; }

    public static AiCloudLink Create(string? brokerUrl, string? token)
    {
        if (!Uri.TryCreate(brokerUrl?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp
            || !System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) || !System.Net.IPAddress.IsLoopback(address)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new AiConfigException("ai_cloud_invalid", "The cloud broker must be a plain http URL on a loopback address.");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new AiConfigException("ai_cloud_invalid", "The cloud broker token is missing.");
        }

        return new AiCloudLink(uri, token.Trim());
    }

    public override string ToString() => BrokerUrl.Authority;
}

/// <summary>What the runner passes on stdin when it sets <c>REELBOLT_AI_CONFIG_STDIN=1</c>: transcription, voice, video, image and the cloud broker.</summary>
public sealed class AiConfig
{
    public const string StdinVariable = "REELBOLT_AI_CONFIG_STDIN";
    public const int MaxChars = 65536;
    public const decimal MaxCapUsd = 1000m;
    public const string SettingsInvalidReason = "ai_settings_invalid";
    public const string KeyMissingReason = "ai_key_missing";

    public static AiConfig Empty { get; } = new();

    public TranscriptionSettings? Transcription { get; private init; }

    public AiCapabilityConfig Voice { get; private init; } = AiCapabilityConfig.Off;

    public AiCapabilityConfig Video { get; private init; } = AiCapabilityConfig.Off;

    public AiCapabilityConfig Image { get; private init; } = AiCapabilityConfig.Off;

    public AiCloudLink? Cloud { get; private init; }

    public string? TranscriptionProblem { get; private init; }

    public bool TranscriptionKeyUnavailable { get; private init; }

    public string? DegradedSummary()
    {
        var parts = new List<string>();
        if (TranscriptionProblem is not null)
        {
            parts.Add($"transcription: {TranscriptionProblem}");
        }
        else if (TranscriptionKeyUnavailable)
        {
            parts.Add($"transcription: {TranscriptionAccess.KeyUnavailableCode}");
        }

        foreach (var capability in AiCapabilityIds.All)
        {
            var setup = Capability(capability);
            if (setup.InvalidReason is not null)
            {
                parts.Add($"{capability}: {setup.InvalidReason}");
            }
            else if (setup.KeyUnavailable)
            {
                parts.Add($"{capability}: key unavailable");
            }
            else if (setup.Mode == AiModes.Key && setup.Provider is null)
            {
                parts.Add($"{capability}: {KeyMissingReason}");
            }
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    public AiCapabilityConfig Capability(string capability) => capability switch
    {
        AiCapabilityIds.Voice => Voice,
        AiCapabilityIds.Image => Image,
        _ => Video,
    };

    public static AiConfig Parse(string json)
    {
        JsonObject root;
        try
        {
            root = Materialized(JsonNode.Parse(json)) as JsonObject ?? throw new AiConfigException("ai_config_invalid", "The AI configuration must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new AiConfigException("ai_config_invalid", "The AI configuration is not valid JSON.");
        }

        return new AiConfig
        {
            Transcription = ParseTranscription(root["transcription"]),
            TranscriptionKeyUnavailable = FlaggedUnreadable(root["transcription"]),
            Voice = ParseCapability(AiCapabilityIds.Voice, root["voice"]),
            Video = ParseCapability(AiCapabilityIds.Video, root["video"]),
            Image = ParseCapability(AiCapabilityIds.Image, root["image"]),
            Cloud = ParseCloud(root["cloud"]),
        };
    }

    public static AiConfig ParseLenient(string json)
    {
        JsonObject root;
        try
        {
            root = Materialized(JsonNode.Parse(json)) as JsonObject ?? throw new AiConfigException("ai_config_invalid", "The AI configuration must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or AiConfigException)
        {
            return Unreadable(ex is AiConfigException ? ex.Message : "The AI configuration is not valid JSON.");
        }

        string? transcriptionProblem = null;
        TranscriptionSettings? transcription = null;
        try
        {
            transcription = ParseTranscription(root["transcription"]);
        }
        catch (Exception ex) when (ex is AiConfigException or TranscriptionSettingsException)
        {
            transcriptionProblem = $"The transcription setup is not valid: {ex.Message}";
        }

        AiCloudLink? cloud = null;
        string? cloudProblem = null;
        try
        {
            cloud = ParseCloud(root["cloud"]);
        }
        catch (AiConfigException ex)
        {
            cloudProblem = ex.Message;
        }

        return new AiConfig
        {
            Transcription = transcription,
            TranscriptionKeyUnavailable = transcription is null && FlaggedUnreadable(root["transcription"]),
            TranscriptionProblem = transcriptionProblem,
            Voice = LenientCapability(AiCapabilityIds.Voice, root["voice"], cloudProblem),
            Video = LenientCapability(AiCapabilityIds.Video, root["video"], cloudProblem),
            Image = LenientCapability(AiCapabilityIds.Image, root["image"], cloudProblem),
            Cloud = cloud,
        };
    }

    public static AiConfig Unreadable(string reason) => new()
    {
        TranscriptionProblem = $"The transcription setup could not be read: {reason}",
        Voice = AiCapabilityConfig.Invalid(reason),
        Video = AiCapabilityConfig.Invalid(reason),
        Image = AiCapabilityConfig.Invalid(reason),
    };

    private static AiCapabilityConfig LenientCapability(string capability, JsonNode? node, string? cloudProblem)
    {
        try
        {
            var parsed = ParseCapability(capability, node);
            return parsed.Mode == AiModes.Cloud && cloudProblem is not null ? AiCapabilityConfig.Invalid(cloudProblem, AiModes.Cloud) : parsed;
        }
        catch (AiConfigException ex)
        {
            return AiCapabilityConfig.Invalid($"The {capability} setup is not valid: {ex.Message}", ChosenMode(node));
        }
    }

    private static JsonNode? Materialized(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject section:
                foreach (var property in section)
                {
                    Materialized(property.Value);
                }

                break;
            case JsonArray items:
                foreach (var item in items)
                {
                    Materialized(item);
                }

                break;
        }

        return node;
    }

    private static string ChosenMode(JsonNode? node) =>
        node is JsonObject section && Text(section, "mode")?.ToLowerInvariant() is AiModes.Key or AiModes.Cloud ? Text(section, "mode")!.ToLowerInvariant() : AiModes.Off;

    private static bool FlaggedUnreadable(JsonNode? node) =>
        node is JsonObject section && section["keyUnavailable"] is JsonValue flag && flag.TryGetValue<bool>(out var set) && set;

    private static TranscriptionSettings? ParseTranscription(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var section = Section(node, "transcription");
        if (FlaggedUnreadable(node))
        {
            if (Text(section, "endpoint") is null)
            {
                throw new AiConfigException("ai_endpoint_invalid", EndpointMissingMessage("transcription"));
            }

            return null;
        }

        return TranscriptionSettings.Create(Text(section, "endpoint") ?? string.Empty, Text(section, "model"), Text(section, "apiKey") ?? string.Empty);
    }

    private static AiCapabilityConfig ParseCapability(string capability, JsonNode? node)
    {
        if (node is null)
        {
            return AiCapabilityConfig.Off;
        }

        var section = Section(node, capability);
        var mode = Text(section, "mode")?.ToLowerInvariant();
        if (mode is not (AiModes.Off or AiModes.Key or AiModes.Cloud))
        {
            throw new AiConfigException("ai_mode_invalid", $"The {capability} mode must be off, key or cloud.");
        }

        var cap = ParseCap(capability, section["capUsd"]);
        if (Text(section, "reason") == SettingsInvalidReason)
        {
            return AiCapabilityConfig.Invalid($"The saved {capability} settings are not valid. Check them in the ReelBolt app: Settings > Voice and video.", mode);
        }

        var unreadable = section["keyUnavailable"] is JsonValue flag && flag.TryGetValue<bool>(out var set) && set;
        if (unreadable)
        {
            if (section["provider"] is JsonObject carried)
            {
                if (Text(carried, "endpoint") is null)
                {
                    throw new AiConfigException("ai_endpoint_invalid", EndpointMissingMessage(capability));
                }

                if (capability is AiCapabilityIds.Video or AiCapabilityIds.Image && Text(carried, "model") is null)
                {
                    throw new AiConfigException("ai_model_invalid", $"Provider model missing: choose a {capability} model in the ReelBolt app: Settings > Voice and video.");
                }
            }

            return new AiCapabilityConfig(mode, null, cap, true);
        }

        if (mode == AiModes.Key && section["provider"] is { } provider)
        {
            var settings = Section(provider, capability + " provider");
            return new AiCapabilityConfig(mode, AiProviderSettings.Create(capability, Text(settings, "kind"), Text(settings, "endpoint"), Text(settings, "model"), Text(settings, "apiKey")), cap);
        }

        return new AiCapabilityConfig(mode, null, cap);
    }

    private static decimal? ParseCap(string capability, JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonValue value || !value.TryGetValue<decimal>(out var cap) || cap <= 0 || cap > MaxCapUsd)
        {
            throw new AiConfigException("ai_cap_invalid", $"The {capability} spend limit must be a positive amount of at most {MaxCapUsd.ToString(CultureInfo.InvariantCulture)} US dollars.");
        }

        return cap;
    }

    private static AiCloudLink? ParseCloud(JsonNode? node)
    {
        if (node is null)
        {
            return null;
        }

        var section = Section(node, "cloud");
        return AiCloudLink.Create(Text(section, "brokerUrl"), Text(section, "brokerToken"));
    }

    private static string EndpointMissingMessage(string capability) =>
        capability == "transcription"
            ? "Provider endpoint missing: set the transcription endpoint in the ReelBolt app: Settings > AI keys."
            : $"Provider endpoint missing: set the {capability} endpoint in the ReelBolt app: Settings > Voice and video.";

    private static JsonObject Section(JsonNode node, string name) =>
        node as JsonObject ?? throw new AiConfigException("ai_config_invalid", $"The {name} section must be a JSON object.");

    private static string? Text(JsonObject section, string name) =>
        section[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
