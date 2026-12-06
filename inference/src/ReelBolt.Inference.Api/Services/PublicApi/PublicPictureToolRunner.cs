using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Runs one picture or design-system assistant tool for a public API call, in-process, as
/// <see cref="ExecutionInitiator.Api"/>: the tool re-authorizes the caller, applies its own consent, plan and
/// billing rules and writes through the editor's own actions, so the public surface adds a scope check and an HTTP
/// shape, never a second authority path. A look at a picture also takes the assistant's credit hold and claim.
/// </summary>
public interface IPublicPictureToolRunner
{
    Task<JsonObject> InvokeAsync(
        string tool, Guid projectId, Guid? documentId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct);
}

public sealed class PublicPictureToolRunner(
    IServiceProvider services, ICurrentUser currentUser, INonWorkflowChargeService? charges = null) : IPublicPictureToolRunner
{
    public const string ClientLabel = "ReelBolt API";
    public const string LookTool = "LookAtPicture";

    public static AssistantToolContext ContextFor(Guid userId, Guid projectId, Guid? documentId) =>
        new(userId, projectId, null, documentId, ExecutionInitiator.Api, ClientLabel: ClientLabel);

    public async Task<JsonObject> InvokeAsync(
        string tool, Guid projectId, Guid? documentId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        AssistantToolContext context = ContextFor(currentUser.UserId, projectId, documentId);
        IEnumerable<AIFunction> all = (services.GetService(typeof(AssistantPictureTools)) as AssistantPictureTools)?.GetTools(context) ?? [];
        if (services.GetService(typeof(AssistantDesignSystemTools)) is AssistantDesignSystemTools design)
            all = all.Concat(design.GetTools(context));
        AIFunction? function = all.FirstOrDefault(t => string.Equals(t.Name, tool, StringComparison.Ordinal));
        if (function is null)
            return new JsonObject { ["error"] = "unavailable", ["code"] = "TOOL_UNAVAILABLE" };

        AIFunctionArguments bound = new();
        foreach ((string key, object? value) in arguments)
            if (value is not null)
                bound[key] = value is JsonElement element ? element.Clone() : value;

        object? raw = string.Equals(tool, LookTool, StringComparison.Ordinal) && charges is not null
            ? await LookAsync(function, bound, context, ct)
            : await function.InvokeAsync(bound, ct);
        return Parse(raw);
    }

    private async Task<object?> LookAsync(AIFunction function, AIFunctionArguments bound, AssistantToolContext context, CancellationToken ct)
    {
        TurnHold? hold = await charges!.BeginTurnAsync(currentUser.OrganizationId, UsageSource.Editor, Guid.NewGuid(), ct: ct);
        if (hold is { Allowed: false })
            return new JsonObject
            {
                ["error"] = NonWorkflowChargeResults.AssistantRefusalText(hold),
                ["code"] = hold.Code switch
                {
                    NonWorkflowChargeCodes.TurnConcurrencyLimit => "TURN_CONCURRENCY_LIMIT",
                    NonWorkflowChargeCodes.InsufficientCredits => "INSUFFICIENT_CREDITS",
                    _ => "GATE_UNAVAILABLE"
                }
            }.ToJsonString();

        await using TurnCharge turnCharge = new(charges, hold, null);
        using (UsageScope.Begin(currentUser.OrganizationId, context.ProjectId, null, null, context.UserId, UsageSource.Editor))
        {
            UsageScopeState? scope = UsageScope.Current;
            AssistantTurnGuard guard = AssistantTurnGuard.ForCall(charges, hold, scope, null, services, context);
            AssistantTurnGuard.StepClaim claim;
            try
            {
                claim = await guard.ClaimToolAsync(LookTool, ct, bound);
            }
            catch (AssistantTurnStoppedException stop)
            {
                return new JsonObject { ["error"] = NonWorkflowChargeResults.AssistantStopText(stop.Code, false), ["code"] = "INSUFFICIENT_CREDITS" }.ToJsonString();
            }

            object? raw;
            await using (claim)
                raw = await function.InvokeAsync(bound, ct);
            await turnCharge.SettleAsync(scope);
            return raw;
        }
    }

    private static JsonObject Parse(object? raw)
    {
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
        }

        return new JsonObject { ["error"] = text.Length == 0 ? "empty answer" : text };
    }
}
