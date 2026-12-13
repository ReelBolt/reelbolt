using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class RenderMethods(Func<EngineRuntime?> runtime, RpcConnection connection)
{
    public static readonly string[] CallbackCapabilities =
        ["callback.cache.fetch", "callback.cache.store", "callback.text.screen", "callback.insert.resolve", "notification.progress"];

    private static readonly TimeSpan RenderTimeout = TimeSpan.FromMinutes(10);

    public void RegisterOn(RpcConnection target) => target.Register("render.timeline", RenderAsync);

    private async Task<JsonNode?> RenderAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var active = runtime() ?? throw new RpcException(RpcErrorCodes.EngineError, "send initialize before this method", EngineErrorNames.NotInitialized);
        var p = parameters as JsonObject ?? throw RpcException.InvalidParams("params must be an object");
        var document = EngineMethods.ReadDocument(p);
        var config = ReadConfig(p);
        RequireValid(document);
        var lutFiles = TimelineAssetReferences.LutFiles(document).ToHashSet();
        var assets = ReadAssets(p, lutFiles);
        RequireAssets(document, lutFiles, assets);
        IReadOnlyDictionary<string, InsertResolutionWire>? insertResolutions = ReadInsertResolutions(p, document);
        var finalPath = active.Outputs.Validate(RequireString(p, "outputPath"), TimelineRenderPresets.Resolve(config, document.Settings).Extension);
        var revision = p["revision"] is JsonValue r && r.TryGetValue<int>(out var rev) ? rev : 0;
        var clearance = ReadClearance(p, document, assets, revision, active, out var textScreened);
        var masks = ReadMasks(p);
        var token = p["progressToken"] is JsonValue t && t.TryGetValue<string>(out var progressToken) ? progressToken : null;

        var outputPath = active.Outputs.TemporaryNameFor(finalPath);
        active.Scratch.EnsureIntact();
        var scratch = Path.Combine(active.Scratch.WorkDirectory, "render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var gate = textScreened ? null : new RpcTextScreenGate(connection);
            InsertWireRenderContext? insertWire = TimelineFlattener.Flatten(document).Tracks
                .SelectMany(t => t.Items ?? []).OfType<InsertClip>().Any(i => i.InsertIntent is not null)
                ? new InsertWireRenderContext(
                    insertResolutions,
                    (intent, ct) => ResolveInsertFromHostAsync(connection, intent, ct),
                    assets)
                : null;
            var environment = new TimelineRenderEnvironment(
                Runner: active.Runner,
                ScratchDirectory: scratch,
                FontFilePath: active.Parameters.FontFile,
                Timeout: RenderTimeout,
                Threads: Math.Max(1, active.Parameters.Threads),
                Cache: new RpcRegionCache(connection, scratch),
                ProjectId: document.ProjectId,
                Progress: (stage, percent) => HostCallbacks.NotifyAsync(
                    connection,
                    "$/progress",
                    new JsonObject { ["token"] = token, ["stage"] = stage, ["percent"] = percent },
                    cancellationToken),
                Moderation: gate is null
                    ? null
                    : new ModerationAttribution(Guid.Empty, document.ProjectId, null, null, null, ModerationSurface.GeneratedText, ModerationContentKind.Text),
                SegmentationMasks: masks,
                CaptionFontsDir: active.Parameters.CaptionFontsDir)
            {
                Clearance = clearance,
                InsertWireContext = insertWire,
            };

            TimelineRenderResult result;
            try
            {
                result = await new TimelineRenderer(NullLogger.Instance, gate).RenderAsync(document, config, assets, outputPath, environment, cancellationToken).ConfigureAwait(false);
            }
            catch (TimelineContentBlockedException e)
            {
                throw Failed(EngineErrorNames.ContentBlocked, e.Message);
            }
            catch (ContentScreenUnavailableException e)
            {
                throw Failed(EngineErrorNames.ContentScreenUnavailable, e.Message);
            }
            catch (RenderLutException e)
            {
                var reason = e.Reason;
                var details = new JsonObject { ["reason"] = reason.Code };
                if (e.File.ProjectFileId is { } fileId)
                {
                    details["fileId"] = fileId.ToString("D");
                    details["kind"] = "projectFile";
                }
                else if (e.File.StepResultId is { } stepResultId)
                {
                    details["stepResultId"] = stepResultId.ToString("D");
                    details["kind"] = "stepResult";
                }
                if (reason.Expected is { } expected) details["expected"] = expected;
                if (reason.Found is { } found) details["found"] = found;
                if (reason.Keyword is { } keyword) details["keyword"] = keyword;
                throw Failed(
                    reason.IsUnsupported ? EngineErrorNames.LutUnsupported : EngineErrorNames.LutInvalid,
                    $"The LUT file cannot be used ({reason.Code}): {reason.Message}.",
                    details);
            }
            catch (TimelineRenderLimitException e)
            {
                throw new RpcException(RpcErrorCodes.InvalidParams, e.Message, EngineErrorNames.DocumentInvalid);
            }
            catch (InsertContentUnreadableException e)
            {
                throw Failed(UserMediaInputFormats.RefusedCode, e.Message);
            }
            catch (InsertIntentException e)
            {
                throw Failed(e.Code, e.Message, e.Field is null ? null : new JsonObject { ["field"] = e.Field });
            }
            catch (TimelineRenderException e)
            {
                throw Failed(EngineErrorNames.RenderFailed, e.Message);
            }

            active.Outputs.Commit(outputPath, finalPath);
            var report = TimelineRenderReport.Build(config, document.Id, revision, result.Target, result, outputStorageKey: null, timelineStorageKey: null, artifactStorageKey: null, result.Target.Fps);
            report["outputPath"] = finalPath;
            report["timelineResult"] = JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
            if (gate is not null && gate.ReviewCount > 0)
            {
                report["textScreening"] = new JsonObject { ["reviewAnswers"] = gate.ReviewCount };
            }

            report["outputSha256"] = await Sha256Async(finalPath, cancellationToken).ConfigureAwait(false);
            report["invocations"] = new JsonArray(result.Invocations.Select(argv => (JsonNode?)new JsonArray(argv.Select(a => (JsonNode?)JsonValue.Create(a.Replace(outputPath, finalPath, StringComparison.Ordinal))).ToArray())).ToArray());
            return report;
        }
        finally
        {
            TryDelete(scratch);
            TryDeleteFile(outputPath);
        }
    }

    private static TimelineRenderStepConfig ReadConfig(JsonObject p)
    {
        try
        {
            return p["config"].Deserialize<TimelineRenderStepConfig>(TimelineRenderStepExecutor.ConfigJsonOptions)
                ?? throw RpcException.InvalidParams("params.config must be an object");
        }
        catch (JsonException e)
        {
            throw new RpcException(RpcErrorCodes.InvalidParams, $"params.config does not match the render config: {e.Message}", EngineErrorNames.InvalidParams, new JsonObject { ["field"] = "config" });
        }
    }

    private static void RequireValid(EditTimeline document)
    {
        var result = EditTimelineValidator.ValidateStructure(document);
        if (!result.IsValid)
        {
            var first = result.Violations.First();
            throw new RpcException(
                RpcErrorCodes.InvalidParams,
                $"the timeline document is not valid: {first.Path}: {first.Message}",
                EngineErrorNames.DocumentInvalid,
                new JsonObject { ["violationCount"] = result.Violations.Count });
        }
    }

    private static Dictionary<AssetRef, LocalAsset> ReadAssets(JsonObject p, HashSet<AssetRef> lutFiles)
    {
        if (p["assets"] is not JsonObject node)
        {
            throw RpcException.InvalidParams("params.assets must be an object");
        }

        var assets = new Dictionary<AssetRef, LocalAsset>();
        foreach (var (key, value) in node)
        {
            var reference = ParseAssetKey(key);
            if (value is not JsonObject entry
                || entry["localPath"] is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var rawPath)
                || entry["fingerprint"] is not JsonValue fingerprintValue || !fingerprintValue.TryGetValue<string>(out var fingerprint))
            {
                throw RpcException.InvalidParams($"params.assets[{key}] needs localPath and fingerprint");
            }

            var path = HostPathRules.MediaInput($"assets[{key}].localPath", rawPath);
            MediaProbeResult probe;
            if (lutFiles.Contains(reference))
            {
                probe = new MediaProbeResult(0, 0, 1, 0, 0, null, null, null);
            }
            else
            {
                try
                {
                    probe = (entry["probe"] as JsonObject)?.Deserialize<MediaProbeResult>(JsonSerializerOptions.Web) ?? throw new JsonException("empty");
                }
                catch (JsonException)
                {
                    throw RpcException.InvalidParams($"params.assets[{key}] needs a probe, which is a media.probe result");
                }
            }

            assets[reference] = new LocalAsset(path, fingerprint, probe);
        }

        return assets;
    }

    internal static AssetRef ParseAssetKey(string key)
    {
        var parts = key.Split(':', 2);
        if (parts.Length == 2 && Guid.TryParse(parts[1], out var id))
        {
            if (parts[0] == "projectFile")
            {
                return new AssetRef(AssetRefKind.ProjectFile, id, null);
            }

            if (parts[0] == "stepResult")
            {
                return new AssetRef(AssetRefKind.StepResult, null, id);
            }
        }

        throw RpcException.InvalidParams($"params.assets key '{key}' must be projectFile:<id> or stepResult:<id>");
    }

    private static void RequireAssets(EditTimeline document, HashSet<AssetRef> lutFiles, Dictionary<AssetRef, LocalAsset> assets)
    {
        foreach (var reference in TimelineAssetReferences.MediaSources(document).Concat(lutFiles).Distinct())
        {
            if (!assets.ContainsKey(reference))
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams,
                    $"the timeline uses an asset that params.assets does not carry ({reference.Kind})",
                    EngineErrorNames.DocumentInvalid);
            }
        }
    }

    private static CensorClearance? ReadClearance(
        JsonObject p,
        EditTimeline document,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        int revision,
        EngineRuntime active,
        out bool textScreened)
    {
        textScreened = false;
        if (p["clearance"] is not JsonObject node || node["kind"] is not JsonValue kind || !kind.TryGetValue<string>(out var name))
        {
            throw RpcException.InvalidParams("params.clearance must be an object with a kind");
        }

        if (name == "grant")
        {
            if (node["grant"] is not JsonObject grantNode)
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams,
                    "params.clearance.grant must be the signed grant object",
                    EngineErrorNames.InvalidParams,
                    new JsonObject { ["field"] = "clearance.grant" });
            }

            if (node["signature"] is not JsonValue signatureValue || !signatureValue.TryGetValue<string>(out var signature))
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams,
                    "params.clearance.signature must be the base64 P-256 signature",
                    EngineErrorNames.InvalidParams,
                    new JsonObject { ["field"] = "clearance.signature" });
            }

            CensorGrant grant;
            try
            {
                grant = grantNode.Deserialize<CensorGrant>(JsonSerializerOptions.Web)
                    ?? throw new JsonException("empty");
            }
            catch (JsonException)
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams,
                    "the signed grant does not match its shape",
                    EngineErrorNames.ClearanceGrantInvalid,
                    new JsonObject { ["reason"] = "format" });
            }

            if (active.GrantPublicKey is null)
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams,
                    "this engine has no grant key pinned, so it cannot verify a run timeline; set ENGINE_GRANT_PUBLIC_KEY or send a stored timeline",
                    EngineErrorNames.ClearanceGrantKeyUnavailable);
            }

            try
            {
                CensorClearance clearance = CensorGrantVerifier.Verify(
                    grant, signature, active.GrantPublicKey, document, revision, assets, active.GrantNonceCache, DateTimeOffset.UtcNow);
                textScreened = grant.TextScreened;
                return clearance;
            }
            catch (CensorGrantException e)
            {
                throw new RpcException(
                    RpcErrorCodes.InvalidParams, e.Message, EngineErrorNames.ClearanceGrantInvalid, new JsonObject { ["reason"] = e.Reason });
            }
        }

        if (name != "stored")
        {
            throw new RpcException(
                RpcErrorCodes.InvalidParams,
                "a run timeline needs a signed clearance grant; a host that cannot sign cannot render one",
                EngineErrorNames.ClearanceGrantRequired,
                new JsonObject { ["kind"] = name });
        }

        if (string.Equals(document.Name, RunTimelineDocumentNames.Shadow, StringComparison.Ordinal))
        {
            throw new RpcException(
                RpcErrorCodes.InvalidParams,
                "a run timeline cannot be rendered with a stored clearance; a run timeline needs a signed grant",
                RunTimelineCensorGuard.RefusalCode);
        }

        textScreened = node["textScreened"] is JsonValue flag && flag.TryGetValue<bool>(out var screened) && screened;
        return null;
    }

    private static Dictionary<SegmentationMaskRef, LocalSegmentationMask>? ReadMasks(JsonObject p)
    {
        if (p["segmentationMasks"] is not JsonArray array || array.Count == 0)
        {
            return null;
        }

        var masks = new Dictionary<SegmentationMaskRef, LocalSegmentationMask>();
        foreach (var node in array)
        {
            if (node is not JsonObject o
                || o["analysisId"] is not JsonValue analysis || !analysis.TryGetValue<string>(out var analysisText) || !Guid.TryParse(analysisText, out var analysisId)
                || o["trackId"] is not JsonValue track || !track.TryGetValue<string>(out var trackId)
                || o["localPath"] is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var rawPath)
                || o["contentHash"] is not JsonValue hashValue || !hashValue.TryGetValue<string>(out var hash))
            {
                throw RpcException.InvalidParams("every entry of params.segmentationMasks needs analysisId, trackId, localPath and contentHash");
            }

            masks[new SegmentationMaskRef(analysisId, trackId)] = new LocalSegmentationMask(HostPathRules.MediaInput("segmentationMasks.localPath", rawPath), hash);
        }

        return masks;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Dictionary<string, InsertResolutionWire>? ReadInsertResolutions(JsonObject p, EditTimeline document)
    {
        if (p["insertResolutions"] is null)
        {
            return null;
        }

        if (p["insertResolutions"] is not JsonObject map)
        {
            throw InvalidInsert("insertResolutions", "params.insertResolutions must be an object");
        }

        int bytes = JsonSerializer.SerializeToUtf8Bytes(map).Length;
        if (bytes > InsertResolutionWire.MaxPayloadBytes)
        {
            throw InvalidInsert(
                "insertResolutions",
                $"the resolved inserts must stay under {InsertResolutionWire.MaxPayloadBytes} bytes, and these are {bytes}");
        }

        var intentKeys = TimelineFlattener.Flatten(document).Tracks
            .SelectMany(t => t.Items ?? []).OfType<InsertClip>()
            .Where(i => i.InsertIntent is not null)
            .Select(i => InsertIntentKey.For(i.InsertIntent!))
            .ToHashSet(StringComparer.Ordinal);
        var parsed = new Dictionary<string, InsertResolutionWire>(StringComparer.Ordinal);
        foreach (var (key, node) in map)
        {
            if (!intentKeys.Contains(key))
            {
                throw InvalidInsert($"insertResolutions.{key}", "the key names no insert intent in the document");
            }

            InsertResolutionWire wire;
            try
            {
                wire = node.Deserialize<InsertResolutionWire>(JsonSerializerOptions.Web)
                    ?? throw new JsonException("empty");
            }
            catch (JsonException)
            {
                throw InvalidInsert($"insertResolutions.{key}", "the value does not match a resolved insert");
            }

            try
            {
                wire.Validate();
            }
            catch (InsertResolutionWireException e)
            {
                throw InvalidInsert($"insertResolutions.{key}.{e.Field}", e.Message);
            }

            parsed[key] = wire;
        }

        return parsed;
    }

    private static async Task<InsertResolutionWire?> ResolveInsertFromHostAsync(
        RpcConnection connection, InsertIntent intent, CancellationToken ct)
    {
        JsonNode? answer;
        try
        {
            answer = await HostCallbacks.CallAsync(
                connection,
                "insert.resolve",
                new JsonObject
                {
                    ["intentKey"] = InsertIntentKey.For(intent),
                    ["intent"] = JsonSerializer.SerializeToNode(intent, JsonSerializerOptions.Web),
                },
                ct).ConfigureAwait(false);
        }
        catch (RpcRemoteException e) when (HostCallbacks.IsNotAvailable(e))
        {
            return null;
        }
        catch (HostCallbackTimeoutException)
        {
            throw new InsertIntentException(InsertWireCodes.Unresolved, InsertWireCodes.UnresolvedMessage);
        }

        if (answer is null)
        {
            return null;
        }

        int bytes = JsonSerializer.SerializeToUtf8Bytes(answer).Length;
        if (bytes > InsertResolutionWire.MaxPayloadBytes)
        {
            throw new InsertIntentException(
                InsertWireCodes.Invalid,
                $"{InsertWireCodes.InvalidMessage} (insert.resolve: the answer is {bytes} bytes, over the {InsertResolutionWire.MaxPayloadBytes} limit)",
                "insert.resolve");
        }

        try
        {
            InsertResolutionWire wire = answer.Deserialize<InsertResolutionWire>(JsonSerializerOptions.Web)
                ?? throw new JsonException("empty");
            wire.Validate();
            return wire;
        }
        catch (InsertResolutionWireException e)
        {
            throw new InsertIntentException(
                InsertWireCodes.Invalid,
                $"{InsertWireCodes.InvalidMessage} (insert.resolve: {e.Field}: {e.Message})",
                $"insert.resolve.{e.Field}");
        }
        catch (JsonException)
        {
            throw new InsertIntentException(
                InsertWireCodes.Invalid,
                $"{InsertWireCodes.InvalidMessage} (insert.resolve: not a resolved insert)",
                "insert.resolve");
        }
    }

    private static RpcException InvalidInsert(string field, string message) =>
        new(RpcErrorCodes.EngineError, message, "INSERT_INVALID", new JsonObject { ["field"] = field });

    private static RpcException Failed(string code, string message, JsonObject? details = null) =>
        new(RpcErrorCodes.EngineError, message, code, details);

    private static string RequireString(JsonObject p, string name) =>
        p[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw RpcException.InvalidParams($"params.{name} must be a string");
}

