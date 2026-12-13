using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Turns a run-timeline config into the config of a render plan step (<c>shadowOnly</c> and <c>shadowTimeline</c> on).</summary>
internal static class PlanConfig
{
    public static string With(string? config)
    {
        JsonObject node;
        try
        {
            node = string.IsNullOrWhiteSpace(config) ? [] : JsonNode.Parse(config) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return config!;
        }

        node["shadowTimeline"] = true;
        node["shadowOnly"] = true;
        return node.ToJsonString();
    }
}
