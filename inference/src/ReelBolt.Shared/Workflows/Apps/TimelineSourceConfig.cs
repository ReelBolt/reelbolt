using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Workflows.Apps;

/// <summary>One TimelineRange source inside a VideoAnalyze step's stored config: the step, its parsed config and the source.</summary>
public sealed record TimelineSourceSlot(WorkflowStep Step, JsonObject Config, JsonObject SourceNode, VideoSourceRef Source, int Index);

/// <summary>
/// Reads and pins the <see cref="VideoSourceKind.TimelineRange"/> sources of VideoAnalyze step configs
/// (docs/design/apps-on-timeline.md). The run-start gate computes the pins, the snapshot applies them onto its own copy of the
/// steps, and nothing here ever writes a saved workflow.
/// </summary>
public static partial class TimelineSourceConfig
{
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>The TimelineRange sources of <paramref name="step"/>, in source order; empty for any other step.</summary>
    public static IReadOnlyList<TimelineSourceSlot> SlotsOf(WorkflowStep step)
    {
        List<TimelineSourceSlot> slots = [];
        if (step.StepType != StepType.VideoAnalyze || string.IsNullOrWhiteSpace(step.VideoAnalyzeConfigJson) || IsUnreadable(step))
        {
            return slots;
        }

        try
        {
            if (JsonNode.Parse(step.VideoAnalyzeConfigJson) is not JsonObject config)
            {
                return slots;
            }

            JsonArray? many = PropertyOf(config, "sources") as JsonArray;
            JsonNode?[] candidates = many is { Count: > 0 } ? [.. many] : [PropertyOf(config, "source")];
            for (int i = 0; i < candidates.Length; i++)
            {
                if (candidates[i] is JsonObject node
                    && JsonSerializer.Deserialize<VideoSourceRef>(node.ToJsonString(), ConfigOptions) is { Kind: VideoSourceKind.TimelineRange } source)
                {
                    slots.Add(new TimelineSourceSlot(step, config, node, source, i));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return [];
        }

        return slots;
    }

    /// <summary>
    /// Whether the config binds the way the engine binds it (case-insensitive names, the last of a repeated key wins, an enum by name or
    /// number) to a source of <see cref="VideoSourceKind.TimelineRange"/>; false for a config that does not bind at all.
    /// </summary>
    public static bool BindsTimelineRange(WorkflowStep step)
    {
        if (step.StepType != StepType.VideoAnalyze || string.IsNullOrWhiteSpace(step.VideoAnalyzeConfigJson))
        {
            return false;
        }

        try
        {
            VideoAnalyzeStepConfig? config = JsonSerializer.Deserialize<VideoAnalyzeStepConfig>(step.VideoAnalyzeConfigJson, ConfigOptions);
            IEnumerable<VideoSourceRef?> sources = config?.Sources is { Count: > 0 } many ? many : [config?.Source];
            return sources.Any(source => source?.Kind == VideoSourceKind.TimelineRange);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Whether the step may read a timeline range: its bound sources say so, or its raw text names the kind.</summary>
    public static bool MayReadTimelineRange(WorkflowStep step) => BindsTimelineRange(step) || NamesTimelineRange(step);

    /// <summary>Whether the raw config text of a VideoAnalyze step names the <see cref="VideoSourceKind.TimelineRange"/> kind, however it parses.</summary>
    public static bool NamesTimelineRange(WorkflowStep step)
    {
        if (step.StepType != StepType.VideoAnalyze || step.VideoAnalyzeConfigJson is not { } text)
        {
            return false;
        }

        string unescaped = UnicodeEscape().Replace(text, match => ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString());
        return unescaped.Contains(nameof(VideoSourceKind.TimelineRange), StringComparison.OrdinalIgnoreCase)
            || NumericKind().Matches(unescaped).Any(match => match.Groups[1].Value == ((int)VideoSourceKind.TimelineRange).ToString());
    }

    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})")]
    private static partial Regex UnicodeEscape();

    [GeneratedRegex("\"kind\"\\s*:\\s*\"?\\s*(\\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex NumericKind();

    /// <summary>
    /// True when the step's VideoAnalyze config cannot be read unambiguously: it does not parse, a key repeats ignoring case (the
    /// engine would read the last, a first-match reader the first), or the whole config does not bind the way the engine binds it.
    /// Whether it names a timeline range is decided only from the deserialized sources, never from the raw text.
    /// </summary>
    public static bool IsUnreadable(WorkflowStep step)
    {
        if (step.StepType != StepType.VideoAnalyze || string.IsNullOrWhiteSpace(step.VideoAnalyzeConfigJson))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(step.VideoAnalyzeConfigJson) is not JsonObject config || RepeatsKey(config))
            {
                return true;
            }

            foreach (JsonNode? property in config.Select(p => p.Value))
            {
                if (property is JsonObject nested && RepeatsKey(nested))
                {
                    return true;
                }

                if (property is JsonArray array && array.OfType<JsonObject>().Any(RepeatsKey))
                {
                    return true;
                }
            }

            return JsonSerializer.Deserialize<VideoAnalyzeStepConfig>(step.VideoAnalyzeConfigJson, ConfigOptions) is null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool RepeatsKey(JsonObject node) =>
        node.Select(p => p.Key).GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);

    /// <summary>Writes the pinned revision and frames into the step's config text.</summary>
    public static void Pin(TimelineSourceSlot slot, int revision, long inFrame, long outFrame)
    {
        SetProperty(slot.SourceNode, "timelineRevision", JsonValue.Create(revision));
        SetProperty(slot.SourceNode, "timelineInFrame", JsonValue.Create(inFrame));
        SetProperty(slot.SourceNode, "timelineOutFrame", JsonValue.Create(outFrame));
        slot.Step.VideoAnalyzeConfigJson = slot.Config.ToJsonString();
    }

    /// <summary>
    /// Lays <paramref name="pins"/> onto <paramref name="steps"/> in place: a pin applies only to the TimelineRange source at its
    /// step order and index that still names its timeline. Null or empty pins touch nothing.
    /// </summary>
    public static void ApplyPins(IEnumerable<WorkflowStep> steps, IReadOnlyList<TimelinePin>? pins)
    {
        if (pins is not { Count: > 0 })
        {
            return;
        }

        foreach (WorkflowStep step in steps)
        {
            foreach (TimelineSourceSlot slot in SlotsOf(step))
            {
                TimelinePin? pin = pins.FirstOrDefault(p => p.StepOrder == step.StepOrder && p.SourceIndex == slot.Index && p.TimelineId == slot.Source.TimelineId);
                if (pin is not null)
                {
                    Pin(slot, pin.Revision, pin.InFrame, pin.OutFrame);
                }
            }
        }
    }

    private static JsonNode? PropertyOf(JsonObject config, string name) =>
        config.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void SetProperty(JsonObject target, string name, JsonNode? value)
    {
        string? existing = target.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            target.Remove(existing);
        }

        target[name] = value;
    }
}
