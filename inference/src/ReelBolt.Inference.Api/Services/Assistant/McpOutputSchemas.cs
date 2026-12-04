using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// F10: the output schemas the MCP catalog publishes for a few core tools whose results are JSON with a stable shape, and the
/// structured result built from a tool's text. The schemas are deliberately LOOSE: an object, every property optional and
/// additional properties allowed, with a type only where the tool always writes the same one. They describe what a client
/// can rely on, they never reject a real result (a refusal such as <c>{ "error": "..." }</c> is a valid object too), and a drift
/// test keeps them honest. A tool that returns a top-level JSON array is published as <c>{ items: [...] }</c> (the spec asks for
/// an object); its text block stays the array.
/// </summary>
public static class McpOutputSchemas
{
    /// <summary>The key a top-level array result is wrapped under in <c>structuredContent</c>.</summary>
    public const string ItemsKey = "items";

    private const string Obj = "\"type\":\"object\",\"additionalProperties\":true";
    private const string StrOrNull = "[\"string\",\"null\"]";
    private const string NumOrNull = "[\"number\",\"null\"]";

    private static readonly Dictionary<string, string> Sources = new(StringComparer.Ordinal)
    {
        ["GetExecutionStatus"] = "{" + Obj + ",\"properties\":{\"executionId\":{\"type\":\"string\"},\"status\":{\"type\":\"string\"},\"terminal\":{\"type\":\"boolean\"},"
            + "\"retryAfterSeconds\":{\"type\":[\"integer\",\"null\"]},\"hint\":{\"type\":\"string\"},"
            + "\"progress\":{" + Obj + ",\"properties\":{\"stepsTotal\":{\"type\":\"integer\"},\"stepsDone\":{\"type\":\"integer\"}}},"
            + "\"creditsCharged\":{\"type\":" + NumOrNull.Replace("]", ",\"integer\"]") + "},\"billingEnabled\":{\"type\":\"boolean\"},"
            + "\"errorMessage\":{\"type\":" + StrOrNull + "},\"failureCode\":{\"type\":\"string\"},"
            + "\"outputs\":{\"type\":\"array\",\"items\":{" + Obj + ",\"properties\":{\"outputId\":{\"type\":\"string\"},\"stepOrder\":{\"type\":\"integer\"},"
            + "\"label\":{\"type\":" + StrOrNull + "},\"name\":{\"type\":\"string\"},\"kind\":{\"type\":\"string\"},\"savedAsFile\":{\"type\":" + StrOrNull + "}}}},"
            + "\"outputsOmitted\":{\"type\":\"integer\"},\"warnings\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},"
            + "\"failure\":{" + Obj + ",\"properties\":{\"code\":{\"type\":\"string\"},\"message\":{\"type\":\"string\"}}},\"error\":{\"type\":\"string\"}}}",

        ["GetCreditBalance"] = "{" + Obj + ",\"properties\":{\"billingEnabled\":{\"type\":\"boolean\"},\"balance\":{\"type\":\"number\"},\"reserved\":{\"type\":\"number\"},"
            + "\"available\":{\"type\":\"number\"},\"plan\":{\"type\":" + StrOrNull + "},\"renewsAt\":{\"type\":" + StrOrNull + "},\"error\":{\"type\":\"string\"}}}",

        ["GetOutput"] = "{" + Obj + ",\"properties\":{\"projectName\":{\"type\":\"string\"},\"appLink\":{\"type\":\"string\"},"
            + "\"output\":{" + Obj + ",\"properties\":{\"id\":{\"type\":\"string\"},\"kind\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"mimeType\":{\"type\":\"string\"},"
            + "\"sizeBytes\":{\"type\":\"integer\"},\"durationSec\":{\"type\":[\"number\",\"null\"]},\"width\":{\"type\":[\"integer\",\"null\"]},\"height\":{\"type\":[\"integer\",\"null\"]}}},"
            + "\"link\":{" + Obj + ",\"properties\":{\"url\":{\"type\":\"string\"},\"expiresAt\":{\"type\":\"string\"}}},"
            + "\"frames\":{" + Obj + ",\"properties\":{\"status\":{\"type\":\"string\"},\"contactSheets\":{\"type\":\"array\"},\"stills\":{\"type\":\"array\"}}},\"error\":{\"type\":\"string\"}}}",

        ["ListVideoEvents"] = "{" + Obj + ",\"properties\":{\"total\":{\"type\":\"integer\"},\"shown\":{\"type\":\"integer\"},\"truncated\":{\"type\":\"boolean\"},"
            + "\"order\":{\"type\":\"string\"},\"events\":{\"type\":\"array\",\"items\":{" + Obj + ",\"properties\":{\"id\":{\"type\":\"string\"},\"type\":{\"type\":\"string\"}}}},"
            + "\"note\":{\"type\":\"string\"},\"error\":{\"type\":\"string\"}}}",

        ["GetProject"] = "{" + Obj + ",\"properties\":{\"id\":{\"type\":\"string\"},\"name\":{\"type\":\"string\"},\"description\":{\"type\":" + StrOrNull + "},"
            + "\"status\":{\"type\":\"string\"},\"fileCount\":{\"type\":\"integer\"},\"workflowCount\":{\"type\":\"integer\"},\"error\":{\"type\":\"string\"}}}",

        // A top-level array in the text; published (and returned) wrapped as { items: [...] }.
        ["ListProjects"] = "{" + Obj + ",\"properties\":{\"" + ItemsKey + "\":{\"type\":\"array\",\"items\":{" + Obj + ",\"properties\":{\"id\":{\"type\":\"string\"},"
            + "\"name\":{\"type\":\"string\"},\"description\":{\"type\":" + StrOrNull + "},\"status\":{\"type\":\"string\"},\"tags\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},"
            + "\"folder\":{\"type\":" + StrOrNull + "}}}},\"error\":{\"type\":\"string\"}}}",

        ["GetWorkflowExecution"] = "{" + Obj + ",\"properties\":{\"executionId\":{\"type\":\"string\"},\"status\":{\"type\":\"string\"},\"errorMessage\":{\"type\":" + StrOrNull + "},"
            + "\"totals\":{" + Obj + "},\"warnings\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"steps\":{\"type\":\"array\",\"items\":{" + Obj + "}},\"error\":{\"type\":\"string\"}}}",
    };

    private static readonly Dictionary<string, JsonElement> Parsed = Sources.ToDictionary(
        kv => kv.Key, kv => JsonDocument.Parse(kv.Value).RootElement.Clone(), StringComparer.Ordinal);

    /// <summary>The tool names that publish an output schema.</summary>
    public static IReadOnlyCollection<string> ToolNames => Parsed.Keys;

    /// <summary>The output schema of <paramref name="toolName"/>, or null when it publishes none.</summary>
    public static JsonElement? For(string toolName) => Parsed.TryGetValue(toolName, out JsonElement schema) ? schema : null;

    /// <summary>
    /// The <c>structuredContent</c> for a non-error result of a tool that publishes an output schema; null for a tool with none.
    /// A tool that declares an output schema must return conforming structured content (MCP 2025-06-18), so this never fails:
    /// a result that validates is returned as it is (a top-level array wrapped as <c>{ items }</c>), anything else (text that is
    /// not JSON, or JSON that contradicts the schema) is returned as <c>{ "text": "..." }</c>, which every schema accepts because
    /// each allows additional properties and requires nothing.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject? BuildStructured(string toolName, string text)
    {
        if (!Parsed.ContainsKey(toolName)) return null;
        return TryBuildStructured(toolName, text, out JsonObject structured)
            ? structured
            : new JsonObject { ["text"] = text };
    }

    /// <summary>
    /// The <c>structuredContent</c> for a tool's text result, or false (text only) when the tool publishes no schema, the text is
    /// not a JSON object or array, or the value does not validate against the schema. A top-level array is wrapped as
    /// <c>{ items: [...] }</c>.
    /// </summary>
    public static bool TryBuildStructured(string toolName, string text, out JsonObject structured)
    {
        structured = null!;
        if (!Parsed.TryGetValue(toolName, out JsonElement schema) || string.IsNullOrWhiteSpace(text))
            return false;

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return false;
        }

        JsonObject? candidate = node switch
        {
            JsonObject o => o,
            // Only a tool whose schema declares an items list returns a top-level array; for any other tool it is no valid result.
            JsonArray a when schema.TryGetProperty("properties", out JsonElement props) && props.TryGetProperty(ItemsKey, out _) => new JsonObject { [ItemsKey] = a },
            _ => null
        };
        if (candidate is null || !LooseJsonSchema.IsValid(schema, candidate))
            return false;

        structured = candidate;
        return true;
    }
}

/// <summary>
/// The small subset of JSON Schema the output schemas use: <c>type</c> (a name or a list of names), <c>properties</c> and
/// <c>items</c>. Everything else is ignored, so an unknown keyword can never reject a result.
/// </summary>
public static class LooseJsonSchema
{
    public static bool IsValid(JsonElement schema, JsonNode? value)
    {
        if (schema.ValueKind != JsonValueKind.Object) return true;

        if (schema.TryGetProperty("type", out JsonElement type) && !TypeMatches(type, value))
            return false;

        if (value is JsonObject obj && schema.TryGetProperty("properties", out JsonElement props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in props.EnumerateObject())
            {
                if (obj.TryGetPropertyValue(p.Name, out JsonNode? child) && !IsValid(p.Value, child))
                    return false;
            }
        }

        if (value is JsonArray arr && schema.TryGetProperty("items", out JsonElement items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonNode? item in arr)
            {
                if (!IsValid(items, item)) return false;
            }
        }

        return true;
    }

    private static bool TypeMatches(JsonElement type, JsonNode? value) => type.ValueKind switch
    {
        JsonValueKind.String => OneTypeMatches(type.GetString(), value),
        JsonValueKind.Array => type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && OneTypeMatches(t.GetString(), value)),
        _ => true
    };

    private static bool OneTypeMatches(string? name, JsonNode? value) => name switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue s && s.TryGetValue(out string? _),
        "boolean" => value is JsonValue b && b.TryGetValue(out bool _),
        "number" => value is JsonValue n && n.TryGetValue(out decimal _),
        "integer" => value is JsonValue i && i.TryGetValue(out decimal d) && d == decimal.Truncate(d),
        _ => true
    };
}
