using System.Diagnostics;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Moderation;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>One engine child's stdio, behind an interface so the protocol is testable without spawning a process.</summary>
public interface IEngineTransport : IAsyncDisposable
{
    Stream Input { get; }

    Stream Output { get; }
}

/// <summary>
/// The hosted engine switch's process side: one long-lived <c>reelbolt-engine rpc</c> child per replica,
/// started lazily, restarted after a failure, and serialising one render at a time through it.
/// </summary>
public sealed class ProcessEngineClient(
    EngineProcessOptions processOptions,
    VideoEditingOptions editing,
    ILogger<ProcessEngineClient> logger,
    Func<CancellationToken, Task<IEngineTransport>>? transportFactory = null) : IEngineHost, IAsyncDisposable
{
    public ProcessEngineClient(
        EngineProcessOptions processOptions,
        VideoEditingOptions editing,
        ILogger<ProcessEngineClient> logger)
        : this(processOptions, editing, logger, null)
    {
    }

    private readonly SemaphoreSlim gate = new(1, 1);
    private IEngineTransport? transport;
    private string scratchRoot = string.Empty;
    private int nextId;

    public string Name => "process";

    public async Task<TimelineRenderResult> RenderAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        IContentModerationGate? moderation,
        int moderationMaxChars,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool fresh = false;
            if (transport is null)
            {
                transport = transportFactory is null
                    ? await EngineProcessTransport.StartAsync(processOptions, editing, logger, ct).ConfigureAwait(false)
                    : await transportFactory(ct).ConfigureAwait(false);
                fresh = true;
            }

            try
            {
                if (fresh)
                {
                    await InitializeAsync(ct).ConfigureAwait(false);
                }

                return await RenderOnceAsync(document, config, assets, outputPath, environment, moderation, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ResetAsync().ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException)
            {
                await ResetAsync().ConfigureAwait(false);
                throw new TimelineRenderException("The engine render timed out.");
            }
            catch (Exception e) when (e is IOException or RpcTransportException or TimeoutException)
            {
                await ResetAsync().ConfigureAwait(false);
                throw new TimelineRenderException($"The engine process failed: {e.Message}");
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        scratchRoot = Path.Combine(Path.GetFullPath(editing.ScratchPath), "engine-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratchRoot);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(scratchRoot, (UnixFileMode)0x1C0);
        }

        var parameters = new JsonObject
        {
            ["protocolVersion"] = 1,
            ["hostName"] = processOptions.HostName,
            ["scratchRoot"] = scratchRoot,
            ["fontFile"] = editing.FontFilePath,
            ["captionFontsDir"] = editing.CaptionFontsDir,
            ["threads"] = Math.Max(1, editing.FfmpegThreads),
            ["outputRoot"] = Path.GetFullPath(editing.ScratchPath),
        };
        if (Path.IsPathRooted(editing.FfmpegPath))
        {
            parameters["ffmpegPath"] = editing.FfmpegPath;
        }

        if (Path.IsPathRooted(editing.FfprobePath))
        {
            parameters["ffprobePath"] = editing.FfprobePath;
        }

        JsonObject answer = await CallAsync("initialize", parameters, new OperationTimeout(processOptions.StartupTimeoutSeconds), ct, null)
            .ConfigureAwait(false);
        if (answer["error"] is { } refusal)
        {
            string code = refusal["data"]?["code"]?.GetValue<string>() ?? refusal["message"]?.GetValue<string>() ?? "initialize";
            await ResetAsync().ConfigureAwait(false);
            throw new TimelineRenderException($"The engine refused initialize: {code}");
        }
    }

    private async Task<TimelineRenderResult> RenderOnceAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        IContentModerationGate? moderation,
        CancellationToken ct)
    {
        JsonObject parameters = await BuildRenderParamsAsync(document, config, assets, outputPath, environment, moderation, ct).ConfigureAwait(false);
        JsonObject answer = await CallAsync(
            "render.timeline", parameters,
            processOptions.RenderTimeoutSeconds > 0 ? new OperationTimeout(processOptions.RenderTimeoutSeconds) : null,
            ct,
            async (method, callback) => await HandleCallbackAsync(method, callback, environment, moderation, ct).ConfigureAwait(false),
            environment.Progress).ConfigureAwait(false);

        if (answer["error"] is { } error)
        {
            throw MapError(error);
        }

        JsonNode? result = answer["result"]?["timelineResult"];
        if (result is null)
        {
            throw new TimelineRenderException("The engine answered without a render result.");
        }

        return result.Deserialize<TimelineRenderResult>(TimelineRenderStepExecutor.ConfigJsonOptions)
            ?? throw new TimelineRenderException("The engine's render result could not be read.");
    }

    private async Task<JsonObject> BuildRenderParamsAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        IContentModerationGate? moderation,
        CancellationToken ct)
    {
        var assetNodes = new JsonObject();
        HashSet<AssetRef> luts = [.. TimelineAssetReferences.LutFiles(document)];
        foreach (var (reference, asset) in assets)
        {
            var node = new JsonObject
            {
                ["localPath"] = asset.LocalPath,
                ["fingerprint"] = asset.Fingerprint,
            };
            if (!luts.Contains(reference))
            {
                node["probe"] = JsonSerializer.SerializeToNode(asset.Probe, JsonSerializerOptions.Web);
            }

            assetNodes[AssetKey(reference)] = node;
        }

        JsonObject clearance = environment.EngineGrant is { } grant
            ? new JsonObject
            {
                ["kind"] = "grant",
                ["grant"] = JsonSerializer.SerializeToNode(grant.Grant, JsonSerializerOptions.Web),
                ["signature"] = grant.Signature,
            }
            : new JsonObject { ["kind"] = "stored", ["textScreened"] = moderation is null };

        var parameters = new JsonObject
        {
            ["document"] = JsonSerializer.SerializeToNode(document, EditTimelineJson.Options),
            ["config"] = JsonSerializer.SerializeToNode(config, TimelineRenderStepExecutor.ConfigJsonOptions),
            ["assets"] = assetNodes,
            ["outputPath"] = outputPath,
            ["clearance"] = clearance,
            ["progressToken"] = "engine-process",
            ["revision"] = environment.EngineGrant?.Grant.Revision ?? 0,
        };

        if (environment.InsertResolver is { } resolver && environment.InsertIntents is { } intents)
        {
            IReadOnlyDictionary<string, InsertResolutionWire> wires =
                await InsertIntentStage.ResolveWireAsync(document, resolver, intents, ct).ConfigureAwait(false);
            if (wires.Count > 0)
            {
                var resolutions = new JsonObject();
                foreach (var (key, wire) in wires)
                {
                    resolutions[key] = JsonSerializer.SerializeToNode(wire, JsonSerializerOptions.Web);
                }

                parameters["insertResolutions"] = resolutions;
            }
        }

        if (environment.SegmentationMasks is { Count: > 0 } masks)
        {
            var array = new JsonArray();
            foreach (var (maskRef, mask) in masks)
            {
                array.Add(new JsonObject
                {
                    ["analysisId"] = maskRef.AnalysisStepResultId.ToString("D"),
                    ["trackId"] = maskRef.TrackId,
                    ["localPath"] = mask.LocalPath,
                    ["contentHash"] = mask.ContentHash,
                });
            }

            parameters["segmentationMasks"] = array;
        }

        return parameters;
    }

    private async Task<JsonNode?> HandleCallbackAsync(
        string method, JsonNode? parameters, TimelineRenderEnvironment environment, IContentModerationGate? moderation, CancellationToken ct)
    {
        switch (method)
        {
            case "cache.fetch" when parameters is JsonObject fetch
                && Guid.TryParse(fetch["projectId"]?.GetValue<string>(), out Guid fetchProject)
                && fetchProject == environment.ProjectId
                && UnderScratch(fetch["destinationPath"]?.GetValue<string>()):
                bool hit = await environment.Cache.TryFetchAsync(
                    fetchProject,
                    fetch["recipeHash"]!.GetValue<string>(),
                    fetch["destinationPath"]!.GetValue<string>(),
                    ct).ConfigureAwait(false);
                if (!hit)
                {
                    return new JsonObject { ["hit"] = false };
                }

                string destination = fetch["destinationPath"]!.GetValue<string>();
                await using (FileStream stream = File.OpenRead(destination))
                {
                    return new JsonObject
                    {
                        ["hit"] = true,
                        ["sizeBytes"] = stream.Length,
                        ["sha256"] = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)),
                    };
                }

            case "cache.store" when parameters is JsonObject store
                && Guid.TryParse(store["projectId"]?.GetValue<string>(), out Guid storeProject)
                && storeProject == environment.ProjectId
                && UnderScratch(store["localPath"]?.GetValue<string>()):
                await environment.Cache.StoreAsync(
                    storeProject,
                    store["recipeHash"]!.GetValue<string>(),
                    store["localPath"]!.GetValue<string>(),
                    ct).ConfigureAwait(false);
                return null;

            case "text.screen" when parameters is JsonObject screen && moderation is not null && environment.Moderation is { } attribution:
                ModerationDecision decision = await moderation.ModerateAsync(
                    new ModerationInput(screen["text"]?.GetValue<string>(), [], ModerationContentKind.Text), attribution, ct).ConfigureAwait(false);
                return new JsonObject
                {
                    ["action"] = decision.Action.ToString().ToLowerInvariant(),
                    ["userMessage"] = decision.UserMessage,
                    ["reasonCode"] = decision.ReasonCode,
                };

            case "insert.resolve":
                return new JsonObject { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "not available", ["data"] = new JsonObject { ["code"] = "not_available" } } };

            default:
                return new JsonObject { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "not available", ["data"] = new JsonObject { ["code"] = "not_available" } } };
        }
    }

    private static Exception MapError(JsonNode error)
    {
        string? code = error["data"]?["code"]?.GetValue<string>();
        string message = error["message"]?.GetValue<string>() ?? "the engine render failed";
        return code switch
        {
            "CONTENT_BLOCKED" => new TimelineContentBlockedException(message),
            "CONTENT_SCREEN_UNAVAILABLE" => new TimelineScreenUnavailableException(message),
            "DOCUMENT_INVALID" => new TimelineRenderLimitException(message),
            "LUT_INVALID" or "LUT_UNSUPPORTED" when LutError(error, code!, message) is { } lut => lut,
            "INSERT_INVALID" or "INSERT_UNRESOLVED" => new InsertIntentException(code!, message),
            _ when code?.StartsWith("insert_intent_", StringComparison.Ordinal) == true => new InsertIntentException(code, message),
            _ => new TimelineRenderException($"{code}: {message}"),
        };
    }

    private static RenderLutException? LutError(JsonNode error, string code, string message)
    {
        JsonNode? data = error["data"];
        AssetRef? reference = null;
        if (data?["stepResultId"]?.GetValue<string>() is { Length: > 0 } stepResultRaw && Guid.TryParse(stepResultRaw, out Guid stepResultId))
        {
            reference = new AssetRef(AssetRefKind.StepResult, null, stepResultId);
        }
        else if (data?["fileId"]?.GetValue<string>() is { Length: > 0 } fileRaw && Guid.TryParse(fileRaw, out Guid fileId))
        {
            reference = new AssetRef(AssetRefKind.ProjectFile, fileId, null);
        }

        if (reference is null)
        {
            return null;
        }

        string reason = data["reason"]?.GetValue<string>() ?? code;
        long? expected = data["expected"] is { } expectedNode ? expectedNode.GetValue<long>() : null;
        long? found = data["found"] is { } foundNode ? foundNode.GetValue<long>() : null;
        string? keyword = data["keyword"]?.GetValue<string>();
        return new RenderLutException(reference, new CubeLutException(reason, message, expected, found, keyword));
    }

    private async Task<JsonObject> CallAsync(
        string method, JsonNode parameters, OperationTimeout? timeout, CancellationToken ct, Func<string, JsonNode?, Task<JsonNode?>>? callback, Func<string, int, Task>? progress = null)
    {
        if (transport is null)
        {
            throw new RpcTransportException("the engine process is not running");
        }

        int id = Interlocked.Increment(ref nextId);
        using var inner = timeout is { } limit ? new CancellationTokenSource(limit.Value) : null;
        using var call = inner is not null ? CancellationTokenSource.CreateLinkedTokenSource(ct, inner.Token) : null;
        CancellationToken token = call?.Token ?? ct;
        await WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, token).ConfigureAwait(false);
        while (true)
        {
            JsonObject message = await ReadAsync(token).ConfigureAwait(false);
            if (message["method"] is JsonValue methodName)
            {
                if (message["id"] is null && methodName.GetValue<string>() == "$/progress" && progress is not null)
                {
                    string? stage = message["params"]?["stage"]?.GetValue<string>();
                    double percent = message["params"]?["percent"]?.GetValue<double>() ?? 0;
                    if (stage is not null)
                    {
                        await progress(stage, (int)Math.Round(percent)).ConfigureAwait(false);
                    }
                }

                if (message["id"] is not null && callback is not null)
                {
                    JsonNode? answer = await callback(methodName.GetValue<string>(), message["params"]).ConfigureAwait(false);
                    var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.DeepClone() };
                    if (answer is JsonObject failed && failed["error"] is { } error)
                    {
                        reply["error"] = error.DeepClone();
                    }
                    else
                    {
                        reply["result"] = answer;
                    }

                    await WriteAsync(reply, token).ConfigureAwait(false);
                }

                continue;
            }

            if (message["id"]?.GetValue<int>() == id)
            {
                return message;
            }
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await transport!.Input.WriteAsync(header, ct).ConfigureAwait(false);
        await transport.Input.WriteAsync(body, ct).ConfigureAwait(false);
        await transport.Input.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> ReadAsync(CancellationToken ct)
    {
        Stream output = transport!.Output;
        int length = -1;
        while (true)
        {
            string? line = await ReadLineAsync(output, ct).ConfigureAwait(false);
            if (line is null)
            {
                throw new RpcTransportException("the engine closed its output");
            }

            if (line.Length == 0)
            {
                break;
            }

            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line["Content-Length:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                length = parsed;
            }
        }

        if (length is < 0 or > 16 * 1024 * 1024)
        {
            throw new RpcTransportException("the engine sent an invalid frame length");
        }

        byte[] body = new byte[length];
        int read = 0;
        while (read < length)
        {
            int n = await output.ReadAsync(body.AsMemory(read, length - read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new RpcTransportException("the engine closed mid-frame");
            }

            read += n;
        }

        return JsonNode.Parse(body)?.AsObject() ?? throw new RpcTransportException("the engine sent an empty frame");
    }

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var builder = new StringBuilder();
        byte[] one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return builder.Length == 0 ? null : builder.ToString();
            }

            if (one[0] == (byte)'\n')
            {
                return builder.ToString().TrimEnd('\r');
            }

            if (builder.Length > 1024)
            {
                throw new RpcTransportException("the engine sent an oversized header");
            }

            builder.Append((char)one[0]);
        }
    }

    private async Task ResetAsync()
    {
        if (transport is not null)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            transport = null;
        }

        if (!string.IsNullOrEmpty(scratchRoot))
        {
            try
            {
                if (Directory.Exists(scratchRoot))
                {
                    Directory.Delete(scratchRoot, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            scratchRoot = string.Empty;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync().ConfigureAwait(false);
        gate.Dispose();
    }

    private bool UnderScratch(string? path) => IsUnderScratch(scratchRoot, path);

    /// <summary>Whether <paramref name="path"/> (which may not exist yet) is inside the resolved scratch root.</summary>
    public static bool IsUnderScratch(string scratchRoot, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        string root = Path.GetFullPath(RealPath(Path.GetFullPath(scratchRoot))) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(path);
        string? parent = Path.GetDirectoryName(full);
        if (parent is null)
        {
            return false;
        }

        string combined = Path.GetFullPath(Path.Combine(RealPath(parent), Path.GetFileName(full)));
        if (!combined.StartsWith(root, StringComparison.Ordinal))
        {
            return false;
        }

        if ((File.Exists(full) || new FileInfo(full).LinkTarget is not null)
            && File.ResolveLinkTarget(full, returnFinalTarget: true) is { } target)
        {
            return (Path.GetFullPath(target.FullName) + Path.DirectorySeparatorChar).StartsWith(root, StringComparison.Ordinal);
        }

        return true;
    }

    private static string RealPath(string directory)
    {
        string current = Path.GetFullPath(directory);
        while (!Directory.Exists(current))
        {
            string? parent = Path.GetDirectoryName(current);
            if (parent is null)
            {
                return current;
            }

            current = parent;
        }

        return new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
    }

    private static string AssetKey(AssetRef reference) => reference.Kind switch
    {
        AssetRefKind.ProjectFile when reference.ProjectFileId is { } id => $"projectFile:{id:D}",
        AssetRefKind.StepResult when reference.StepResultId is { } id => $"stepResult:{id:D}",
        _ => throw new ArgumentOutOfRangeException(nameof(reference), "an asset ref needs a project file id or a step result id"),
    };

    private readonly record struct OperationTimeout(int Seconds)
    {
        public TimeSpan Value => TimeSpan.FromSeconds(Seconds);
    }
}

internal sealed class RpcTransportException(string message) : Exception(message);

/// <summary>The engine child process and its stdio.</summary>
public sealed class EngineProcessTransport : IEngineTransport
{
    private readonly Process process;

    private EngineProcessTransport(Process process)
    {
        this.process = process;
    }

    public Stream Input => process.StandardInput.BaseStream;

    public Stream Output => process.StandardOutput.BaseStream;

    public static Task<IEngineTransport> StartAsync(
        EngineProcessOptions options, VideoEditingOptions editing, ILogger logger, CancellationToken ct)
    {
        if (!File.Exists(options.Path))
        {
            throw new TimelineRenderException($"The engine binary '{options.Path}' does not exist.");
        }

        var start = new ProcessStartInfo(options.Path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("rpc");
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        start.Environment["TMPDIR"] = Path.GetTempPath();
        start.Environment["HOME"] = Path.GetTempPath();
        if (Environment.GetEnvironmentVariable("ENGINE_GRANT_PUBLIC_KEY") is { Length: > 0 } publicKey)
        {
            start.Environment["ENGINE_GRANT_PUBLIC_KEY"] = publicKey;
        }

        var process = new Process { StartInfo = start };
        process.Start();
        _ = Task.Run(() => DrainAsync(process, logger), CancellationToken.None);
        return Task.FromResult<IEngineTransport>(new EngineProcessTransport(process));
    }

    private static async Task DrainAsync(Process process, ILogger logger)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                logger.LogDebug("reelbolt-engine: {Line}", line);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        process.Dispose();
    }
}
