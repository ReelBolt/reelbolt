using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Services.Assistant;

namespace ReelBolt.Inference.Api.Agents.Tools;

/// <summary>
/// The closed set of tools that accept a <c>payloadFileId</c>, and the decorator that resolves it before
/// the tool runs.
/// </summary>
public static class PayloadFileTools
{
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
    {
        "ValidateWorkflow",
        "ProposeWorkflow",
        "ApplyWorkflow",
        "ProposePatchWorkflow",
        "ApplyPatchWorkflow",
        "ProposeStepChange",
        "ApplyStepChange",
        "ProposeEditPictureLayers",
        "ApplyEditPictureLayers",
        "ProposePictureOps",
        "ApplyPictureOps",
        "ProposeDeletePictureLayers",
        "ApplyDeletePictureLayers",
        "ProposeRunPictureTool",
        "ApplyRunPictureTool",
        "ProposeCutOutPictureSubject",
        "ApplyCutOutPictureSubject",
        "ProposeSaveDesignSystem",
        "ApplySaveDesignSystem",
        "ProposeSaveStyle",
        "ApplySaveStyle"
    };

    public static IReadOnlyList<AIFunction> Wrap(IReadOnlyList<AIFunction> tools, IPayloadFileReader reader)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(reader);

        return tools
            .Select(tool => Names.Contains(tool.Name) ? (AIFunction)new PayloadFileFunction(tool, reader) : tool)
            .ToList();
    }
}

/// <summary>
/// Resolves a project-file payload into the tool's arguments before the inner function runs, so every
/// wrapper outside it (the turn guard, the approval interceptor, the progress caption) sees the resolved
/// arguments, never a file id.
/// </summary>
public sealed class PayloadFileFunction : DelegatingAIFunction
{
    private const string PayloadArgumentName = "payloadFileId";

    private static readonly HashSet<string> Denied = new(StringComparer.Ordinal)
    {
        "payloadFileId",
        "payloadFile",
        "context",
        "confirmationToken"
    };

    private const string PayloadSchemaJson = """
    {
      "type": "string",
      "format": "uuid",
      "description": "A project file holding a JSON object whose members are this tool's arguments. Use it instead of repeating the document; the file must be in a project you can view. Over stdio, payloadFile (a path) is the lower-token alternative."
    }
    """;

    private readonly AIFunction _inner;
    private readonly IPayloadFileReader _reader;
    private JsonElement? _jsonSchema;

    public PayloadFileFunction(AIFunction inner, IPayloadFileReader reader)
        : base(inner)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _inner = inner;
        _reader = reader;
    }

    public override JsonElement JsonSchema => _jsonSchema ??= WithPayloadProperty(_inner.JsonSchema);

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (!arguments.TryGetValue(PayloadArgumentName, out object? rawFileId))
            return await base.InvokeCoreAsync(arguments, cancellationToken);

        if (!TryReadGuid(rawFileId, out Guid fileId))
            return Refuse("The payload file was not found in a project you can view.", "PAYLOAD_FILE_NOT_FOUND");

        PayloadFileRead read = await _reader.ReadAsync(fileId, cancellationToken);
        if (!read.Ok)
            return read.RefusalJson!;

        JsonElement payload;
        try
        {
            using JsonDocument document = JsonDocument.Parse(read.Json!);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Refuse("The payload file must contain a JSON object.", "PAYLOAD_FILE_INVALID_JSON");
        }

        HashSet<string> declared = DeclaredProperties();
        AIFunctionArguments resolved = new()
        {
            Context = arguments.Context,
            Services = arguments.Services
        };
        foreach (KeyValuePair<string, object?> argument in arguments)
        {
            if (!string.Equals(argument.Key, PayloadArgumentName, StringComparison.Ordinal))
                resolved[argument.Key] = argument.Value;
        }

        List<string> supplied = new();
        foreach (JsonProperty member in payload.EnumerateObject())
        {
            if (Denied.Contains(member.Name))
                return Refuse(
                    $"The payload cannot set '{member.Name}'; it is not an argument this tool takes.",
                    "PAYLOAD_KEY_NOT_ALLOWED");

            if (resolved.ContainsKey(member.Name))
                return Refuse(
                    $"The payload also sets '{member.Name}', which was passed inline; pass it in one place only.",
                    "PAYLOAD_KEY_CONFLICT");

            if (!declared.Contains(member.Name))
                return Refuse(
                    $"The payload cannot set '{member.Name}'; it is not an argument this tool takes.",
                    "PAYLOAD_KEY_NOT_ALLOWED");

            resolved[member.Name] = member.Value.Clone();
            supplied.Add(member.Name);
        }

        object? result = await base.InvokeCoreAsync(resolved, cancellationToken);
        return WithDigest(result, fileId, read, supplied);
    }

    private static JsonElement WithPayloadProperty(JsonElement current)
    {
        if (current.ValueKind is JsonValueKind.Undefined)
            return current;

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(current.GetRawText());
        }
        catch (JsonException)
        {
            return current;
        }

        if (parsed is not JsonObject root)
            return current;

        if (root["properties"] is not JsonObject properties)
        {
            properties = new JsonObject();
            root["properties"] = properties;
        }

        properties[PayloadArgumentName] = JsonNode.Parse(PayloadSchemaJson);
        return JsonSerializer.SerializeToElement(root);
    }

    /// <summary>
    /// The file id as a tool argument can arrive: a <see cref="Guid"/>, a string, or the
    /// <see cref="JsonElement"/> a chat client or the MCP bridge hands through verbatim.
    /// </summary>
    private static bool TryReadGuid(object? raw, out Guid id)
    {
        switch (raw)
        {
            case Guid guid:
                id = guid;
                return true;
            case string text when Guid.TryParse(text, out Guid fromText):
                id = fromText;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } element
                when Guid.TryParse(element.GetString(), out Guid fromElement):
                id = fromElement;
                return true;
            default:
                id = default;
                return false;
        }
    }

    private HashSet<string> DeclaredProperties()
    {
        JsonElement schema = _inner.JsonSchema;
        if (schema.ValueKind is not JsonValueKind.Object
            || !schema.TryGetProperty("properties", out JsonElement properties)
            || properties.ValueKind is not JsonValueKind.Object)
            return new HashSet<string>(StringComparer.Ordinal);

        return properties.EnumerateObject().Select(member => member.Name).ToHashSet(StringComparer.Ordinal);
    }

    private static object? WithDigest(object? result, Guid fileId, PayloadFileRead read, List<string> supplied)
    {
        switch (result)
        {
            case string text:
                if (ParseObject(text) is not JsonObject stringBody)
                    return result;

                AddDigest(stringBody, fileId, read, supplied);
                return stringBody.ToJsonString();

            case JsonObject body:
                AddDigest(body, fileId, read, supplied);
                return body;

            case JsonElement { ValueKind: JsonValueKind.Object } element:
                if (JsonNode.Parse(element.GetRawText()) is not JsonObject elementBody)
                    return result;

                AddDigest(elementBody, fileId, read, supplied);
                return JsonSerializer.SerializeToElement(elementBody);

            default:
                return result;
        }
    }

    private static JsonObject? ParseObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddDigest(JsonObject body, Guid fileId, PayloadFileRead read, List<string> supplied)
    {
        if (body.ContainsKey("payload"))
            return;

        body["payload"] = new JsonObject
        {
            ["fileId"] = fileId.ToString(),
            ["sha256"] = read.Sha256,
            ["bytes"] = read.Bytes,
            ["arguments"] = new JsonArray(
                supplied
                    .Order(StringComparer.Ordinal)
                    .Select(name => (JsonNode?)JsonValue.Create(name))
                    .ToArray())
        };
    }

    private static string Refuse(string message, string code) =>
        JsonSerializer.Serialize(new { error = message, code });
}
