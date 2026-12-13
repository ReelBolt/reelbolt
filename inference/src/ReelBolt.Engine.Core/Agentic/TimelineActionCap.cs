using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>The per-change-set action cap: its size, the units an action spends of it, and the single refusal code it answers with.</summary>
public static class TimelineActionCap
{
    /// <summary>The most actions one open change set may hold.</summary>
    public const int MaxActionsPerChangeSet = 200;

    /// <summary>The cap has one refusal code over MCP, whichever layer hit it.</summary>
    public const string ActionCapCode = "action_cap";

    /// <summary>
    /// The units one action spends of the cap: the ids of a list tool (KeepSpans), one for every other tool. The same count on a write
    /// (the tool reserves it) and on a replay (the stored actions are seeded with it), so the total over all calls never passes the cap.
    /// </summary>
    public static int Units(TimelineAction a) => a.Kind == TimelineActionKind.KeepSpans ? Math.Max(1, a.Ids.Count) : 1;

    public static string NormalizeCap(string text)
    {
        if (!text.Contains("too_many_actions", StringComparison.Ordinal))
            return text;
        try
        {
            if (JsonNode.Parse(text) is JsonObject o && o["error"]?.GetValue<string>() == "too_many_actions")
            {
                o["error"] = ActionCapCode;
                return o.ToJsonString();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return text;
        }

        return text;
    }
}
