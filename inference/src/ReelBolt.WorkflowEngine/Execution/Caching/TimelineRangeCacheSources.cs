using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Execution.Caching;

/// <summary>
/// The timeline-range sources of a VideoAnalyze config, as the step cache keys them: timeline, revision, range and renderer
/// version. A config naming no such source contributes nothing, so every other key is unchanged.
/// </summary>
public static class TimelineRangeCacheSources
{
    /// <summary>The <see cref="VideoSourceKind.TimelineRange"/> sources a config JSON names, in config order; empty when it names none or does not parse.</summary>
    public static IReadOnlyList<VideoSourceRef> Read(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return [];

        try
        {
            List<VideoSourceRef> found = [];
            Collect(JsonNode.Parse(configJson), found);
            return found;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>True when the config JSON names at least one timeline-range source.</summary>
    public static bool Any(string? configJson) => Read(configJson).Count > 0;

    /// <summary>
    /// The key component for <paramref name="sources"/>: one <c>{timelineId}@{revision}[{in}-{out})</c> entry each, then the renderer
    /// version. <paramref name="currentRevisionOf"/> supplies the revision of a source that pins none (null when unknown).
    /// </summary>
    public static string? Component(IReadOnlyList<VideoSourceRef> sources, Func<Guid, int?> currentRevisionOf)
    {
        if (sources.Count == 0)
            return null;

        IEnumerable<string> parts = sources.Select(s =>
        {
            int? revision = s.TimelineRevision ?? currentRevisionOf(s.TimelineId ?? Guid.Empty);
            string range = s.TimelineInFrame is { } inFrame && s.TimelineOutFrame is { } outFrame ? $"{inFrame}-{outFrame}" : "all";
            return $"{s.TimelineId:D}@{(revision is { } r ? r.ToString(System.Globalization.CultureInfo.InvariantCulture) : "\0missing")}[{range})";
        });
        return string.Join('|', parts) + "|" + TimelineRangeSourceRenderer.RendererVersion;
    }

    private static void Collect(JsonNode? node, List<VideoSourceRef> found)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj.Any(p => string.Equals(p.Key, "kind", StringComparison.OrdinalIgnoreCase))
                    && TryBind(obj) is { Kind: VideoSourceKind.TimelineRange } source)
                {
                    found.Add(source);
                }

                foreach (KeyValuePair<string, JsonNode?> property in obj)
                {
                    if (property.Value is JsonObject or JsonArray)
                        Collect(property.Value, found);
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                    Collect(item, found);
                break;
        }
    }

    private static VideoSourceRef? TryBind(JsonObject obj)
    {
        try
        {
            return obj.Deserialize<VideoSourceRef>(VideoAnalyzeStepExecutor.ConfigJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
