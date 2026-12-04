using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.StepOutputs;

/// <summary>Reads a step's stored output text as JSON, the way an analyzer's answer is written (bare, or inside a code fence).</summary>
public static class StepOutputJson
{
    /// <summary>
    /// Parses <paramref name="output"/>; null when it is not a JSON object or array. A single surrounding Markdown code fence is
    /// removed first, since an agent often wraps its JSON in one.
    /// </summary>
    public static JsonNode? TryParse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        string text = output.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int firstBreak = text.IndexOf('\n');
            int lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (firstBreak < 0 || lastFence <= firstBreak)
                return null;
            text = text[(firstBreak + 1)..lastFence].Trim();
        }

        if (text.Length == 0 || (text[0] != '{' && text[0] != '['))
            return null;
        try
        {
            JsonNode? node = JsonNode.Parse(text);
            // The parser is lazy about a repeated key: it throws only when the object is first walked. Walk it here, once, so a caller
            // gets either a node it can read or null.
            Walk(node);
            return node;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not JSON, or JSON the parser refuses (a repeated key throws ArgumentException): not a structured output.
            return null;
        }
    }

    private static void Walk(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> member in obj)
                    Walk(member.Value);
                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                    Walk(item);
                break;
        }
    }
}
