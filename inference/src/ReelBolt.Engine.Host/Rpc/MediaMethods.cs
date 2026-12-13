using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class MediaMethods(Func<EngineRuntime?> runtime)
{
    public const string NotAvailable = "PASS_NOT_AVAILABLE";
    private const string FrameGridKind = "frameGrid";

    private static readonly (string Pass, string Kind)[] Supported =
    [
        ("silence", FootageKinds.Silence),
        ("shots", FootageKinds.Shots),
        ("frameGrid", FrameGridKind),
        ("beats", FootageKinds.Beats),
        ("events", FootageKinds.Events),
        ("chroma", "chroma"),
        ("feature", "feature"),
    ];

    public static IEnumerable<string> PassCapabilities => Supported.Select(s => $"analysis.pass.{s.Pass}");

    public void RegisterOn(RpcConnection connection)
    {
        connection.Register("media.probe", ProbeAsync);
        connection.Register("analysis.run", RunAsync);
    }

    private async Task<JsonNode?> ProbeAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var active = Active();
        var p = parameters as JsonObject ?? throw RpcException.InvalidParams("params must be an object");
        var path = HostPathRules.MediaInput("path", RequireString(p, "path"));
        try
        {
            var probed = await active.Probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.SerializeToNode(probed, JsonSerializerOptions.Web);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failed("probe", "the probe ran out of time");
        }
        catch (Exception e) when (e is not OperationCanceledException and not RpcException)
        {
            throw Failed("probe", "the file could not be read as media");
        }
    }

    private async Task<JsonNode?> RunAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var active = Active();
        var p = parameters as JsonObject ?? throw RpcException.InvalidParams("params must be an object");
        var path = HostPathRules.MediaInput("path", RequireString(p, "path"));
        var requested = RequirePasses(p);
        ReadSeeds(p, requested, out ChromaSeed? chromaSeed, out FeatureSeedOptions? featureSeed);
        var seeded = new SeededMediaPasses(active);
        var seededOutcomes = new Dictionary<string, SeededPassOutcome>(StringComparer.Ordinal);

        var results = new JsonObject();
        foreach (var pass in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (pass)
            {
                case "chroma":
                    if (chromaSeed is null)
                    {
                        results[pass] = new JsonObject { ["ok"] = false, ["code"] = NotAvailable };
                    }
                    else
                    {
                        seededOutcomes[pass] = await SeededAsync(
                            SeededMediaPasses.ChromaVersion,
                            () => seeded.RunChromaAsync(path, chromaSeed, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                    }

                    continue;
                case "feature":
                    if (featureSeed is null)
                    {
                        results[pass] = new JsonObject { ["ok"] = false, ["code"] = NotAvailable };
                    }
                    else
                    {
                        seededOutcomes[pass] = await SeededAsync(
                            SeededMediaPasses.FeatureVersion,
                            () => seeded.RunFeatureAsync(path, featureSeed, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                    }

                    continue;
            }

            var kind = Supported.First(s => s.Pass == pass).Kind;
            var outcome = kind == FrameGridKind
                ? await active.Passes.RunFrameGridAsync(path, cancellationToken).ConfigureAwait(false)
                : await active.Passes.RunAsync(path, "{}", kind, cancellationToken).ConfigureAwait(false);
            results[pass] = outcome.Json is not null
                ? new JsonObject { ["ok"] = true, ["version"] = outcome.Version, ["result"] = JsonNode.Parse(outcome.Json) }
                : new JsonObject { ["ok"] = false, ["version"] = outcome.Version, ["code"] = outcome.ErrorCode };
        }

        IReadOnlyList<double>? shotStarts = ShotStarts(results["shots"]);
        int nextId = 0;
        foreach (string pass in IdentityOrder(requested, seededOutcomes))
        {
            results[pass] = SeededResult(seededOutcomes[pass], shotStarts, ref nextId);
        }

        return new JsonObject { ["passes"] = results };
    }

    /// <summary>Chromas regions are numbered before features, whatever order the caller requested them in.</summary>
    private static IEnumerable<string> IdentityOrder(
        List<string> requested, IReadOnlyDictionary<string, SeededPassOutcome> seeded) =>
        requested.Where(seeded.ContainsKey).OrderBy(pass => pass == "chroma" ? 0 : 1);

    private static async Task<SeededPassOutcome> SeededAsync(
        string version, Func<Task<SeededPassOutcome>> run, CancellationToken cancellationToken)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is not RpcException)
        {
            return new SeededPassOutcome(version, null, "PASS_FAILED");
        }
    }

    /// <summary>
    /// Turns one seeded pass's tracks into the answer, giving each the artifact identity the hosted
    /// merge gives it: a contiguous <c>r{n}</c> id across the whole call, the owning shot when the
    /// caller also asked for <c>shots</c>, and the single source's index.
    /// </summary>
    private static JsonObject SeededResult(SeededPassOutcome outcome, IReadOnlyList<double>? shotStarts, ref int nextId)
    {
        if (outcome.Regions is null)
        {
            return new JsonObject { ["ok"] = false, ["version"] = outcome.Version, ["code"] = outcome.Code };
        }

        var regions = new JsonArray();
        foreach (VideoInsertRegionTrack track in outcome.Regions)
        {
            VideoInsertRegionTrack identified = track with
            {
                Id = $"r{nextId++}",
                ShotId = ShotFor(shotStarts, (track.StartSec + track.EndSec) / 2),
                SourceIndex = 0,
            };
            regions.Add(JsonSerializer.SerializeToNode(identified, JsonSerializerOptions.Web));
        }

        var inner = new JsonObject { ["regions"] = regions };
        if (outcome.Degraded is { } degraded)
        {
            inner["degraded"] = degraded;
        }

        if (outcome.Reason is not null)
        {
            inner["reason"] = outcome.Reason;
        }

        return new JsonObject { ["ok"] = true, ["version"] = outcome.Version, ["result"] = inner };
    }

    private static IReadOnlyList<double>? ShotStarts(JsonNode? shotsPass)
    {
        if (shotsPass is null || !SeedOptions.TryValue(shotsPass["ok"], out bool ok) || !ok)
        {
            return null;
        }

        if (shotsPass["result"]?["shots"] is not JsonArray shots)
        {
            return null;
        }

        var starts = new List<double>(shots.Count);
        foreach (JsonNode? shot in shots)
        {
            if (shot?["startSec"] is not { } start || !SeedOptions.TryValue(start, out double value))
            {
                return null;
            }

            starts.Add(value);
        }

        return starts;
    }

    private static string? ShotFor(IReadOnlyList<double>? starts, double timeSec)
    {
        if (starts is null)
        {
            return null;
        }

        int index = -1;
        for (int i = 0; i < starts.Count; i++)
        {
            if (starts[i] <= timeSec)
            {
                index = i;
            }
            else
            {
                break;
            }
        }

        return index < 0 ? null : $"s{index}";
    }

    private static void ReadSeeds(
        JsonObject p, List<string> requested, out ChromaSeed? chromaSeed, out FeatureSeedOptions? featureSeed)
    {
        chromaSeed = null;
        featureSeed = null;
        if (p["options"] is null)
        {
            return;
        }

        if (p["options"] is not JsonObject options)
        {
            throw SeedOptions.Refuse("options", "params.options must be an object");
        }

        foreach (var (name, node) in options)
        {
            if (!requested.Contains(name, StringComparer.Ordinal))
            {
                throw SeedOptions.Refuse($"options.{name}", $"params.options.{name} names a pass this call did not request");
            }

            switch (name)
            {
                case "chroma":
                    chromaSeed = SeedOptions.Chroma(node);
                    break;
                case "feature":
                    featureSeed = SeedOptions.Feature(node);
                    break;
                default:
                    throw SeedOptions.Refuse($"options.{name}", $"params.options.{name} is not a seeded pass");
            }
        }
    }

    private static List<string> RequirePasses(JsonObject p)
    {
        if (p["passes"] is not JsonArray array || array.Count == 0)
        {
            throw RpcException.InvalidParams("params.passes must be a non-empty array");
        }

        var known = Supported.Select(s => s.Pass).ToHashSet(StringComparer.Ordinal);
        var passes = new List<string>(array.Count);
        foreach (var node in array)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var name) || !known.Contains(name))
            {
                throw RpcException.InvalidParams($"every entry of params.passes must be one of: {string.Join(", ", known.Order(StringComparer.Ordinal))}");
            }

            if (!passes.Contains(name, StringComparer.Ordinal))
            {
                passes.Add(name);
            }
        }

        return passes;
    }

    private EngineRuntime Active() =>
        runtime() ?? throw new RpcException(RpcErrorCodes.EngineError, "send initialize before this method", EngineErrorNames.NotInitialized);

    private static RpcException Failed(string operation, string reason) =>
        new(RpcErrorCodes.EngineError, $"{operation} failed: {reason}", EngineErrorNames.MediaFailed, new JsonObject { ["operation"] = operation });

    private static string RequireString(JsonObject p, string name) =>
        p[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw RpcException.InvalidParams($"params.{name} must be a string");
}
