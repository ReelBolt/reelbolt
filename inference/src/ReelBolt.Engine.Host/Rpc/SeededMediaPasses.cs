using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Tracking;

namespace ReelBolt.Engine.Host.Rpc;

/// <summary>The seed of one chroma pass: which plate colour, and the author knobs that shape the search.</summary>
internal sealed record ChromaSeed(
    string ColorName,
    int GridWidth,
    int GridHeight,
    double SampleFps,
    int MaxSampleFrames,
    double MinAreaRatio,
    double MinTrackSeconds,
    int MaxRegions,
    int MaxPlatesPerFrame,
    bool MeasureCurvature,
    bool SolveChromaKey);

/// <summary>One placed seed for the feature pass: the region to follow, where it starts, and what to call it.</summary>
internal sealed record FeatureSeed(string Label, double AtSec, VideoInsertSurfaceQuad Region);

/// <summary>The seed of one feature pass: every placed region to follow and the tracking knobs.</summary>
internal sealed record FeatureSeedOptions(IReadOnlyList<FeatureSeed> Seeds, double SampleFps, int MaxSide, int MaxTracks);

/// <summary>One seeded pass's answer: its tracks (null when the pass could not run), version and degradation.</summary>
internal sealed record SeededPassOutcome(
    string Version,
    IReadOnlyList<VideoInsertRegionTrack>? Regions,
    string? Code,
    bool? Degraded = null,
    string? Reason = null);

/// <summary>
/// The two seeded analysis passes of <c>analysis.run</c>: <c>chroma</c> follows a uniform-colour
/// plate, <c>feature</c> follows a region the host placed. Both are provider-free by construction —
/// the host supplies the seed, never a model — and both run the same first-party tracking code the
/// hosted analysis runs (<see cref="ChromaInsertRegions"/>, <see cref="ObjectTrackingService"/>), so
/// the tracks are identical for the same source and seed. See docs/engine-binary.md.
/// </summary>
internal sealed class SeededMediaPasses(EngineRuntime runtime)
{
    public const string ChromaVersion = "chroma-1";
    public const string FeatureVersion = "feature-1";

    public async Task<SeededPassOutcome> RunChromaAsync(string path, ChromaSeed seed, CancellationToken cancellationToken)
    {
        var probe = await runtime.Probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (!(probe.DurationSec > 0) || probe.Width <= 0 || probe.Height <= 0)
        {
            return new SeededPassOutcome(ChromaVersion, null, "NOT_APPLICABLE");
        }

        var options = new ChromaInsertRegionOptions(
            ColorName: seed.ColorName,
            MinAreaRatio: seed.MinAreaRatio,
            MinTrackSeconds: seed.MinTrackSeconds,
            MaxRegions: seed.MaxRegions,
            MaxPlatesPerFrame: seed.MaxPlatesPerFrame,
            MeasureCurvature: seed.MeasureCurvature,
            SolveChromaKey: seed.SolveChromaKey,
            GridWidth: seed.GridWidth,
            GridHeight: seed.GridHeight,
            SampleFps: seed.SampleFps,
            MaxSampleFrames: seed.MaxSampleFrames);
        IReadOnlyList<VideoInsertRegionTrack> regions = await ChromaInsertRegions.RunAsync(
            probe, options, plan => SampleChromaAsync(path, plan, probe.DurationSec, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new SeededPassOutcome(ChromaVersion, regions, null);
    }

    public async Task<SeededPassOutcome> RunFeatureAsync(string path, FeatureSeedOptions seed, CancellationToken cancellationToken)
    {
        var probe = await runtime.Probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
        if (!(probe.DurationSec > 0) || probe.Width <= 0 || probe.Height <= 0)
        {
            return new SeededPassOutcome(FeatureVersion, null, "NOT_APPLICABLE");
        }

        using var scratch = NewScratch();
        string link = LinkInto(scratch, path);
        var service = new ObjectTrackingService(runtime.GridSampler, runtime.KeyframeExtractor, NullLogger<ObjectTrackingService>.Instance);
        var targets = seed.Seeds
            .Select(s => new ObjectTrackTarget(s.Label, s.AtSec, s.Region, ObjectTrackMethod.Feature))
            .ToList();
        var config = new VideoAnalyzeStepConfig(
            1,
            new VideoSourceRef(VideoSourceKind.ProjectFile),
            TrackObjects: targets,
            ObjectTrackSampleFps: seed.SampleFps,
            ObjectTrackMaxSide: seed.MaxSide,
            MaxObjectTracks: seed.MaxTracks);
        ObjectTrackingResult tracked = await service.TrackAsync(
            link, scratch, probe.Width, probe.Height, probe.DurationSec, config, _ => Task.CompletedTask, cancellationToken).ConfigureAwait(false);
        return new SeededPassOutcome(FeatureVersion, tracked.Tracks, null, tracked.Degraded, tracked.DegradedReason);
    }

    private VideoScratchSpace NewScratch()
    {
        runtime.Scratch.EnsureIntact();
        return VideoScratchSpace.Create(runtime.SeededEditing, Guid.NewGuid(), Guid.NewGuid());
    }

    private static string LinkInto(VideoScratchSpace scratch, string path)
    {
        string link = scratch.GetPath("source" + Path.GetExtension(path));
        ReelBolt.Engine.Local.ScratchSource.Place(path, link);
        return link;
    }

    private async Task<FrameGridResult> SampleChromaAsync(
        string path, ChromaSamplingPlan plan, double durationSec, CancellationToken cancellationToken)
    {
        using var scratch = NewScratch();
        string link = LinkInto(scratch, path);
        var workspace = LocalMediaWorkspace.Create(scratch, runtime.Runner);
        string virtualPath = LocalMediaWorkspace.VirtualPathOf(link, scratch.DirectoryPath);
        return await runtime.GridSampler.SampleAsync(
            workspace, virtualPath, plan.SampleFps, plan.GridWidth, plan.GridHeight,
            durationSec, plan.MaxSampleFrames, GridChroma.FullChroma, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Parses and bounds the <c>analysis.run</c> seed objects. Every refusal names the field.</summary>
internal static class SeedOptions
{
    private static readonly string[] Colors = ["green", "blue", "magenta"];

    public static ChromaSeed Chroma(JsonNode? node)
    {
        JsonObject p = Object("chroma", node);
        string color = RequiredString(p, "color").ToLowerInvariant();
        if (!Colors.Contains(color, StringComparer.Ordinal))
        {
            throw Invalid("chroma.color", $"chroma.color must be one of: {string.Join(", ", Colors)}");
        }

        int gridWidth = OptionalIntAllowingZero(p, "gridWidth", 64, 640);
        int gridHeight = OptionalIntAllowingZero(p, "gridHeight", 36, 360);
        if ((gridWidth == 0) != (gridHeight == 0))
        {
            string missing = gridWidth == 0 ? "chroma.gridWidth" : "chroma.gridHeight";
            throw Invalid(missing, "chroma.gridWidth and chroma.gridHeight must both be set, or both 0 for auto");
        }

        return new ChromaSeed(
            color,
            gridWidth,
            gridHeight,
            OptionalDoubleAllowingZero(p, "sampleFps", 0.5, 30),
            OptionalInt(p, "maxSampleFrames", 3000, 10, 20000),
            OptionalDouble(p, "minAreaRatio", 0.004, 0.0001, 0.9),
            OptionalDouble(p, "minTrackSeconds", 1.0, 0.1, 3600),
            OptionalInt(p, "maxRegions", 8, 0, 32),
            OptionalInt(p, "maxPlatesPerFrame", 1, 1, 16),
            OptionalBool(p, "measureCurvature", true),
            OptionalBool(p, "solveChromaKey", true));
    }

    public static FeatureSeedOptions Feature(JsonNode? node)
    {
        JsonObject p = Object("feature", node);
        if (p["seeds"] is not JsonArray seeds || seeds.Count == 0)
        {
            throw Invalid("feature.seeds", "feature.seeds must be a non-empty array of placed regions");
        }

        if (seeds.Count > 32)
        {
            throw Invalid("feature.seeds", "feature.seeds may hold at most 32 regions");
        }

        var parsed = new List<FeatureSeed>(seeds.Count);
        for (int i = 0; i < seeds.Count; i++)
        {
            string field = $"feature.seeds[{i}]";
            JsonObject seed = Object(field, seeds[i]);
            JsonObject regionNode = Object($"{field}.region", seed["region"]);
            var region = new VideoInsertSurfaceQuad(
                RegionValue(regionNode, field, "x0"), RegionValue(regionNode, field, "y0"),
                RegionValue(regionNode, field, "x1"), RegionValue(regionNode, field, "y1"),
                RegionValue(regionNode, field, "x2"), RegionValue(regionNode, field, "y2"),
                RegionValue(regionNode, field, "x3"), RegionValue(regionNode, field, "y3"));
            double atSec = OptionalDouble(seed, "atSec", 0, 0, 86_400, field);
            string? given = OptionalString(seed, "label", field)?.Trim();
            string label = string.IsNullOrEmpty(given) ? "object" : given;
            if (label.Length > 200)
            {
                throw Invalid($"{field}.label", $"{field}.label may hold at most 200 characters");
            }

            parsed.Add(new FeatureSeed(label, atSec, region));
        }

        return new FeatureSeedOptions(
            parsed,
            OptionalDouble(p, "sampleFps", 15, 2, 30),
            OptionalInt(p, "maxSide", 960, 320, 1920),
            OptionalInt(p, "maxTracks", 32, 0, 64));
    }

    private static double RegionValue(JsonObject region, string field, string name)
    {
        double value = RequiredDouble(region, name, field);
        if (value is < 0 or > 1)
        {
            throw Invalid($"{field}.{name}", $"{field}.{name} must be between 0 and 1");
        }

        return value;
    }

    private static JsonObject Object(string field, JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            throw Invalid(field, $"{field} must be an object");
        }

        return obj;
    }

    private static string RequiredString(JsonObject obj, string name, string? field = "chroma")
    {
        if (TryValue(obj[name], out string value))
        {
            return value;
        }

        throw Invalid($"{field}.{name}", $"{field}.{name} must be a string");
    }

    private static string? OptionalString(JsonObject obj, string name, string? field = "chroma")
    {
        if (obj[name] is null)
        {
            return null;
        }

        if (TryValue(obj[name], out string value))
        {
            return value;
        }

        throw Invalid($"{field}.{name}", $"{field}.{name} must be a string");
    }

    private static int OptionalInt(JsonObject obj, string name, int fallback, int min, int max, string? field = null)
    {
        field ??= "chroma";
        if (obj[name] is null)
        {
            return fallback;
        }

        if (!TryValue(obj[name], out int value))
        {
            throw Invalid($"{field}.{name}", $"{field}.{name} must be an integer");
        }

        if (value < min || value > max)
        {
            throw Invalid($"{field}.{name}", $"{field}.{name} must be between {min} and {max}");
        }

        return value;
    }

    private static int OptionalIntAllowingZero(JsonObject obj, string name, int min, int max)
    {
        if (obj[name] is null)
        {
            return 0;
        }

        if (!TryValue(obj[name], out int value))
        {
            throw Invalid($"chroma.{name}", $"chroma.{name} must be an integer");
        }

        if (value != 0 && (value < min || value > max))
        {
            throw Invalid($"chroma.{name}", $"chroma.{name} must be 0 or between {min} and {max}");
        }

        return value;
    }

    private static double OptionalDouble(JsonObject obj, string name, double fallback, double min, double max, string? field = null)
    {
        field ??= "chroma";
        if (obj[name] is null)
        {
            return fallback;
        }

        if (!TryValue(obj[name], out double value) || !double.IsFinite(value))
        {
            throw Invalid($"{field}.{name}", $"{field}.{name} must be a finite number");
        }

        if (value < min || value > max)
        {
            throw Invalid($"{field}.{name}", $"{field}.{name} must be between {Format(min)} and {Format(max)}");
        }

        return value;
    }

    private static double OptionalDoubleAllowingZero(JsonObject obj, string name, double min, double max)
    {
        if (obj[name] is null)
        {
            return 0;
        }

        if (!TryValue(obj[name], out double value) || !double.IsFinite(value))
        {
            throw Invalid($"chroma.{name}", $"chroma.{name} must be a finite number");
        }

        if (value != 0 && (value < min || value > max))
        {
            throw Invalid($"chroma.{name}", $"chroma.{name} must be 0 or between {Format(min)} and {Format(max)}");
        }

        return value;
    }

    private static double RequiredDouble(JsonObject obj, string name, string field)
    {
        if (TryValue(obj[name], out double value) && double.IsFinite(value))
        {
            return value;
        }

        throw Invalid($"{field}.{name}", $"{field}.{name} must be a finite number");
    }

    private static bool OptionalBool(JsonObject obj, string name, bool fallback)
    {
        if (obj[name] is null)
        {
            return fallback;
        }

        if (TryValue(obj[name], out bool value))
        {
            return value;
        }

        throw Invalid($"chroma.{name}", $"chroma.{name} must be a boolean");
    }

    internal static bool TryValue<T>(JsonNode? node, out T value)
    {
        value = default!;
        if (node is not JsonValue v)
        {
            return false;
        }

        try
        {
            JsonElement element = v.GetValue<JsonElement>();
            switch (element.ValueKind)
            {
                case JsonValueKind.Number when typeof(T) == typeof(double):
                    value = (T)(object)element.GetDouble();
                    return true;
                case JsonValueKind.Number when typeof(T) == typeof(int):
                    value = (T)(object)element.GetInt32();
                    return true;
                case JsonValueKind.String when typeof(T) == typeof(string):
                    value = (T)(object)(element.GetString() ?? string.Empty);
                    return true;
                case JsonValueKind.True or JsonValueKind.False when typeof(T) == typeof(bool):
                    value = (T)(object)element.GetBoolean();
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or NotSupportedException)
        {
        }

        try
        {
            value = v.GetValue<T>();
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Format(double value) => value.ToString(CultureInfo.InvariantCulture);

    internal static RpcException Refuse(string field, string message) => Invalid(field, message);

    private static RpcException Invalid(string field, string message) =>
        new(RpcErrorCodes.InvalidParams, message, EngineErrorNames.InvalidParams, new JsonObject { ["field"] = field });
}
