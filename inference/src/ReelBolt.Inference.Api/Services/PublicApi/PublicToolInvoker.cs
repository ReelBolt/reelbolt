using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Runs one named assistant or timeline tool for a public API call through the very tool set the MCP transport uses:
/// the tool re-authorizes the caller, applies its own plan, billing and output gates and writes through its own shared
/// core. The public surface adds a scope check and an HTTP shape on top, never a second authority path.
/// </summary>
public interface IPublicToolInvoker
{
    Task<JsonObject> InvokeAsync(
        string tool, Guid projectId, Guid? timelineId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);
}

public sealed class PublicToolInvoker(
    InferenceApiDbContext db,
    IWorkflowEditDiffService diff,
    IWorkflowExecutionService executions,
    IAssistantExecutionGuard guard,
    ICurrentUser currentUser,
    IServiceProvider services,
    McpTimelineToolFactory timelines) : IPublicToolInvoker
{
    public const string ClientLabel = "ReelBolt API";

    public async Task<JsonObject> InvokeAsync(
        string tool, Guid projectId, Guid? timelineId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        AssistantToolContext context = new(
            currentUser.UserId, projectId, null, null, ExecutionInitiator.Api, EditTimelineId: timelineId, ClientLabel: ClientLabel);

        IReadOnlyList<AIFunction> tools = McpTimelineCatalog.Contains(tool)
            ? timelines.Create(context)
            : AssistantToolProviderFactory.Create(db, diff, executions, guard, currentUser, services).GetTools(context);

        return await RunToolAsync(tools, tool, arguments, ct);
    }

    internal static async Task<JsonObject> RunToolAsync(
        IReadOnlyList<AIFunction> tools, string tool, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        AIFunction? function = tools.FirstOrDefault(t => string.Equals(t.Name, tool, StringComparison.Ordinal));
        if (function is null)
            return new JsonObject { ["ok"] = false, ["error"] = "unavailable" };

        AIFunctionArguments bound = new();
        foreach ((string key, object? value) in arguments)
            if (value is not null)
                bound[key] = value is JsonElement element ? element.Clone() : JsonSerializer.SerializeToElement(value);

        object? raw = await function.InvokeAsync(bound, ct);
        string text = raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? string.Empty,
            JsonElement e => e.GetRawText(),
            null => string.Empty,
            _ => JsonSerializer.Serialize(raw)
        };

        try
        {
            if (JsonNode.Parse(text) is JsonObject answer)
                return answer;
        }
        catch (JsonException)
        {
            return new JsonObject { ["ok"] = true, ["text"] = text };
        }

        return new JsonObject { ["ok"] = true, ["text"] = text };
    }
}
