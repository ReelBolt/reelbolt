using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed record InitializeParams(
    string HostName,
    string ScratchRoot,
    string FontFile,
    string CaptionFontsDir,
    int Threads,
    string? FfmpegPath,
    string? FfprobePath,
    string? OutputRoot = null);

internal sealed class EngineMethods : IDisposable
{
    private static readonly string[] Capabilities =
        ["timeline.validate", "timeline.applyOps", "job.cancel", "media.probe", "analysis.run", "render.timeline", .. RenderMethods.CallbackCapabilities, .. MediaMethods.PassCapabilities];

    private readonly EditTimelineOpsApplier applier = new();
    private EngineRuntime? runtime;

    public InitializeParams? Initialized => runtime?.Parameters;

    /// <summary>The ECDSA P-256 public key a censor grant must verify with; null reads ENGINE_GRANT_PUBLIC_KEY. Tests set it directly.</summary>
    public byte[]? GrantPublicKey { get; set; }

    /// <summary>Where the engine looks when the host names no ffmpeg or ffprobe. Tests set it directly.</summary>
    public PackagedTools Tools { get; set; } = PackagedTools.ForThisProcess();

    public void Dispose() => Interlocked.Exchange(ref runtime, null)?.Dispose();

    private string? PackagedPath(string name)
    {
        try
        {
            return Tools.Bundled(name);
        }
        catch (PackagedToolMissingException missing)
        {
            throw new RpcException(RpcErrorCodes.EngineError, missing.Message, missing.Code);
        }
    }

    public void RegisterOn(RpcConnection connection)
    {
        connection.Register("initialize", (parameters, _) => Task.FromResult(Initialize(parameters)));
        connection.Register("timeline.validate", (parameters, _) => Task.FromResult(Validate(parameters)));
        connection.Register("timeline.applyOps", (parameters, _) => Task.FromResult(ApplyOps(parameters)));
        new MediaMethods(() => runtime).RegisterOn(connection);
        new RenderMethods(() => runtime, connection).RegisterOn(connection);
        foreach (var method in EngineProtocol.UnavailableMethods)
        {
            connection.Register(method, (_, _) => throw new RpcException(
                RpcErrorCodes.EngineError,
                $"method '{method}' is not available in this engine build",
                EngineErrorNames.MethodNotAvailable,
                new JsonObject { ["method"] = method }));
        }
    }

    private JsonNode? Initialize(JsonNode? parameters)
    {
        var p = RequireObject(parameters);
        if (runtime is not null)
        {
            throw AlreadyInitialized();
        }

        if (p["protocolVersion"] is JsonNode requested && !(requested is JsonValue v && v.TryGetValue<int>(out var number) && number == EngineProtocol.Version))
        {
            throw new RpcException(
                RpcErrorCodes.EngineError,
                $"the engine speaks protocol version {EngineProtocol.Version}, the host asked for {requested.ToJsonString()}",
                EngineErrorNames.ProtocolMismatch,
                new JsonObject { ["supported"] = new JsonArray(EngineProtocol.Version) });
        }

        var validated = new InitializeParams(
            RequireString(p, "hostName"),
            HostPathRules.ScratchRoot("scratchRoot", RequireString(p, "scratchRoot")),
            HostPathRules.ExistingFile("fontFile", RequireString(p, "fontFile")),
            HostPathRules.ExistingDirectory("captionFontsDir", RequireString(p, "captionFontsDir")),
            RequireInt(p, "threads"),
            OptionalString(p, "ffmpegPath") is { } ffmpeg ? HostPathRules.Executable("ffmpegPath", ffmpeg) : PackagedPath("ffmpeg"),
            OptionalString(p, "ffprobePath") is { } ffprobe ? HostPathRules.Executable("ffprobePath", ffprobe) : PackagedPath("ffprobe"),
            OptionalString(p, "outputRoot") is { } outputRoot ? HostPathRules.OutputRoot("outputRoot", outputRoot) : null);
        byte[]? grantKey = GrantPublicKey ?? GrantKeyFromEnvironment();
        var created = new EngineRuntime(validated, ScratchRootClaim.Acquire(validated.ScratchRoot), grantKey);
        if (Interlocked.CompareExchange(ref runtime, created, null) is not null)
        {
            created.Dispose();
            throw AlreadyInitialized();
        }

        return new JsonObject
        {
            ["engineVersion"] = EngineVersion.Current,
            ["protocolVersion"] = EngineProtocol.Version,
            ["rendererVersion"] = EngineProtocol.RendererVersion,
            ["capabilities"] = new JsonArray(Capabilities.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
        };
    }

    private static byte[]? GrantKeyFromEnvironment() =>
        ParseGrantKey(Environment.GetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY"));

    /// <summary>Reads the pinned run-timeline grant key: a base64 ECDSA P-256 public key in SubjectPublicKeyInfo form.</summary>
    internal static byte[]? ParseGrantKey(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return null;
        }

        try
        {
            byte[] key = Convert.FromBase64String(encoded);
            using ECDsa probe = ECDsa.Create();
            probe.ImportSubjectPublicKeyInfo(key, out _);
            if (probe.KeySize != 256)
            {
                throw new CryptographicException("not P-256");
            }

            return key;
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
        }

        throw new RpcException(
            RpcErrorCodes.InvalidParams,
            "ENGINE_GRANT_PUBLIC_KEY must be a base64 ECDSA P-256 public key in SubjectPublicKeyInfo form",
            EngineErrorNames.InvalidParams,
            new JsonObject { ["field"] = "ENGINE_GRANT_PUBLIC_KEY" });
    }

    private static RpcException AlreadyInitialized() =>
        new(RpcErrorCodes.EngineError, "the engine is already initialized; start a new engine to change its settings", EngineErrorNames.AlreadyInitialized);

    private static JsonNode? Validate(JsonNode? parameters)
    {
        var p = RequireObject(parameters);
        var errors = new JsonArray();
        EditTimeline document;
        try
        {
            document = ReadDocument(p);
        }
        catch (RpcException e) when (e.DataCode != EngineErrorNames.InvalidParams)
        {
            errors.Add(new JsonObject { ["path"] = "$", ["message"] = e.Message });
            return new JsonObject { ["ok"] = false, ["errors"] = errors };
        }

        var result = EditTimelineValidator.ValidateStructure(document);
        foreach (var (path, message) in result.Violations)
        {
            errors.Add(new JsonObject { ["path"] = path, ["message"] = message });
        }

        return new JsonObject { ["ok"] = result.IsValid, ["errors"] = errors };
    }

    private JsonNode? ApplyOps(JsonNode? parameters)
    {
        var p = RequireObject(parameters);
        var document = ReadDocument(p);
        if (p["ops"] is not JsonArray opsNode)
        {
            throw RpcException.InvalidParams("params.ops must be an array");
        }

        var ops = new List<JsonObject>(opsNode.Count);
        foreach (var node in opsNode)
        {
            ops.Add(node as JsonObject ?? throw RpcException.InvalidParams("every entry of params.ops must be an object"));
        }

        var batch = applier.ApplyBatch(document, ops);
        if (!batch.Applied)
        {
            var refusal = batch.Refusal!;
            throw new RpcException(
                RpcErrorCodes.EngineError,
                refusal.Message,
                EngineErrorNames.OpsRefused,
                new JsonObject { ["reason"] = refusal.Reason.ToString(), ["op"] = refusal.Op });
        }

        return new JsonObject
        {
            ["document"] = JsonSerializer.SerializeToNode(batch.Document, EditTimelineJson.Options),
            ["inverse"] = new JsonArray(batch.UndoProgram.Select(op => (JsonNode?)op.DeepClone()).ToArray()),
        };
    }

    internal static EditTimeline ReadDocument(JsonObject parameters)
    {
        if (parameters["document"] is not JsonObject node)
        {
            throw RpcException.InvalidParams("params.document must be an object");
        }

        try
        {
            return node.Deserialize<EditTimeline>(EditTimelineJson.Options)
                ?? throw new RpcException(RpcErrorCodes.InvalidParams, "document is empty", EngineErrorNames.DocumentInvalid);
        }
        catch (JsonException e)
        {
            throw new RpcException(RpcErrorCodes.InvalidParams, $"document does not match the timeline schema: {e.Message}", EngineErrorNames.DocumentInvalid);
        }
    }

    private static JsonObject RequireObject(JsonNode? parameters) =>
        parameters as JsonObject ?? throw RpcException.InvalidParams("params must be an object");

    private static string RequireString(JsonObject p, string name) =>
        p[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw RpcException.InvalidParams($"params.{name} must be a string");

    private static int RequireInt(JsonObject p, string name) =>
        p[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : throw RpcException.InvalidParams($"params.{name} must be an integer");

    private static string? OptionalString(JsonObject p, string name) =>
        p[name] is null ? null : RequireString(p, name);
}
