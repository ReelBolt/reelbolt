using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Silence;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// A compile's SilenceTrim <c>Mute</c> plan, kept in the compile's own output so the run timeline silences exactly the gaps the compile did.
/// <c>muteSpansPlanned</c> is written whenever the Mute plan ran (even with no gaps to mute), so a stored output that carries no such marker
/// (written before this carry) is refused by name rather than rendered unmuted. Read-only values, first-party code only.
/// </summary>
public static class RunTimelineSilenceMute
{
    /// <summary>The compile output member holding the silence trim plan.</summary>
    public const string Member = "silenceTrim";

    /// <summary>The named refusal of a Mute compile whose stored output cannot name its mute spans.</summary>
    public const string MissingCode = RenderInputRefusals.OutputOutdated;

    /// <summary>The plain sentence of that refusal.</summary>
    public const string MissingMessage =
        "The film's silence trimming was planned before the run timeline kept its mute spans, so the film was not rendered from it. Run the video step again.";

    /// <summary>The program-time spans the compile muted; empty when it planned none; null when the output carries no Mute plan.</summary>
    public static IReadOnlyList<AnchorWindow>? Read(string? outputJson)
    {
        if (Plan(outputJson) is not { } node) return null;
        if (node["muteSpans"] is not { } spansNode) return [];
        if (spansNode is not JsonArray spans) return null;
        List<AnchorWindow> windows = [];
        foreach (JsonNode? node2 in spans)
        {
            if (node2 is not JsonObject window || !TryDouble(window["startSec"], out double start) || !TryDouble(window["endSec"], out double end))
                return null;
            if (!double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start) return null;
            windows.Add(new AnchorWindow(start, end));
        }

        return windows;
    }

    /// <summary>True when a Mute compile's stored output cannot name its mute spans (it predates the planned marker or is malformed).</summary>
    public static bool IsMissing(string? outputJson) => Read(outputJson) is null;

    /// <summary>The named refusal when a Mute compile's spans are unavailable, or null when they are (possibly empty).</summary>
    public static (string Code, string Message)? RefusalFor(string? configJson, string? outputJson)
    {
        if (!MuteRequested(configJson)) return null;
        return IsMissing(outputJson) ? (MissingCode, MissingMessage) : null;
    }

    private static bool MuteRequested(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson)) return false;
        try
        {
            RunTimelineStepConfig? config = JsonSerializer.Deserialize<RunTimelineStepConfig>(configJson, StoredCompileConfigReader.ConfigJson);
            return config?.SilenceTrim is { Mode: SilenceTrimMode.Mute };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static JsonObject? Plan(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(outputJson);
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject rootObject) return null;
        if (rootObject[Member] is not JsonObject node) return null;
        if (node["muteSpansPlanned"] is not JsonValue planned || !planned.TryGetValue(out bool wasPlanned) || !wasPlanned) return null;
        return node;
    }

    private static bool TryDouble(JsonNode? node, out double value)
    {
        value = 0;
        try
        {
            return node is JsonValue json && json.TryGetValue(out value);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
