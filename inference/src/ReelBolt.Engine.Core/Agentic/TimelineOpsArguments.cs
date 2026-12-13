using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Agentic;

/// <summary>Why the ops argument of ApplyTimelineOps was refused, as the coded answer's parts.</summary>
public sealed record TimelineOpsRefusal(string Error, string Code, string Detail, string? Path = null);

/// <summary>The closed op catalogue, the per-call cap, and the checks of the ops argument that need no document.</summary>
public static class TimelineOpsArguments
{
    public const int MaxOpsPerCall = TimelineActionCap.MaxActionsPerChangeSet;

    public static readonly IReadOnlySet<string> OpTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "insert", "overwrite", "lift", "extract", "trim", "blade", "deleteGap", "closeGaps", "move", "setProperty",
        "addMarker", "setMarker", "removeMarker", "append", "replace", "fitToFill", "placeOnTop", "join", "nudge",
        "addTrack", "removeTrack", "moveTrack", "setTrackProperty", "setTimelineSettings", "setInOut", "setKeyframe",
        "removeKeyframe", "moveKeyframe", "retime", "addTransition", "removeTransition", "setColorGroup", "setSequence",
        "setBus",
    };

    public static bool TryReadOps(object? raw, int maxBytes, out List<JsonObject>? ops, out string? error, out bool tooLarge)
    {
        ops = null;
        error = null;
        tooLarge = false;
        if (raw is null)
        {
            error = "ops is required: an array of edit ops";
            return false;
        }

        JsonElement element = raw switch
        {
            JsonElement value => value,
            JsonNode node => JsonSerializer.SerializeToElement(node),
            _ => JsonSerializer.SerializeToElement(raw),
        };
        if (Encoding.UTF8.GetByteCount(element.GetRawText()) > maxBytes)
        {
            tooLarge = true;
            return false;
        }

        if (element.ValueKind != JsonValueKind.Array)
        {
            error = "ops must be an array of edit ops";
            return false;
        }

        List<JsonObject> parsed = [];
        int index = 0;
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                error = $"ops[{index}] must be an op object";
                return false;
            }

            parsed.Add(JsonNode.Parse(item.GetRawText())!.AsObject());
            index++;
        }

        ops = parsed;
        return true;
    }

    public static TimelineOpsRefusal? Check(IReadOnlyList<JsonObject> ops)
    {
        if (ops.Count == 0)
            return new("invalid_argument", "NO_OPS", "ops must carry at least one edit op");

        if (ops.Count > MaxOpsPerCall)
            return new("action_cap", "ACTION_CAP", $"at most {MaxOpsPerCall} edit ops may be applied in one call, found {ops.Count}");

        for (int i = 0; i < ops.Count; i++)
        {
            string? type = ops[i]["type"] is JsonValue v && v.TryGetValue(out string? word) ? word : null;
            if (string.IsNullOrEmpty(type))
                return new("invalid_argument", "INVALID_ARGUMENT", $"ops[{i}] must be an object with a string type", $"ops[{i}]");
            if (!OpTypes.Contains(type))
                return new("invalid_argument", "UNKNOWN_OP", $"'{type}' is not a member of the closed 34-op catalogue", $"ops[{i}]");
        }

        return null;
    }
}
