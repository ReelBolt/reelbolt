using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Services.PublicApi;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The base of the public controllers that run a shared assistant tool as an API caller (<see cref="IPublicToolInvoker"/>). The
/// tool re-authorizes the caller, applies the plan, consent, statement and credit rules of the app and writes through the
/// shared services; this base turns its plain answer into the public error envelope with a named code and a status.
/// </summary>
public abstract class PublicToolControllerBase(IPublicToolInvoker tools) : PublicResourceControllerBase
{
    public const string EstimateRequiredCode = "estimate_required";
    public const string ConfirmationStaleCode = "confirmation_stale";

    private static readonly HashSet<string> Handled = new(StringComparer.Ordinal) { "ok", "error", "code", "message", "httpStatus" };

    protected async Task<(JsonObject? Answer, ObjectResult? Refusal)> RunToolAsync(
        string tool, Guid projectId, IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        ToolRefusalStatus reported = ToolRefusalStatus.Begin();
        JsonObject answer = await tools.InvokeAsync(tool, projectId, null, arguments, ct);
        return IsRefusal(answer) ? (null, ToolRefusal(answer, reported.Status)) : (answer, null);
    }

    internal static bool IsRefusal(JsonObject answer) =>
        !PublicToolAnswer.IsOk(answer) || answer["error"] is JsonValue;

    protected ObjectResult ToolRefusal(JsonObject answer, int? reportedStatus = null)
    {
        string? error = Text(answer, "error");
        string message = Text(answer, "message") ?? error ?? "The request was refused.";
        string? code = Text(answer, "code");
        if (code is null && error is not null && error.StartsWith("stale confirmationToken", StringComparison.Ordinal))
            code = ConfirmationStaleCode;
        if (code is null && error == "unavailable")
            code = "unavailable";
        code ??= PublicApiErrorCodes.InvalidRequest;

        int status = reportedStatus ?? (answer["httpStatus"] is JsonValue v && v.TryGetValue(out int given) ? given : StatusOf(code));
        JsonObject extras = new();
        foreach ((string key, JsonNode? value) in answer)
            if (!Handled.Contains(key) && value is not null)
                extras[key] = value.DeepClone();
        return PublicError(status, code, message, extras.Count == 0 ? null : extras);
    }

    internal static int StatusOf(string code) => code.ToLowerInvariant() switch
    {
        "media_egress_not_allowed" => StatusCodes.Status403Forbidden,
        "confirmation_stale" => StatusCodes.Status409Conflict,
        "unavailable" => StatusCodes.Status503ServiceUnavailable,
        "avatars_not_available" => StatusCodes.Status404NotFound,
        "needs_customer_ok" or "consent_required" or "object_consent_required" => StatusCodes.Status409Conflict,
        "insufficient_credits" => StatusCodes.Status402PaymentRequired,
        "email_not_verified" => StatusCodes.Status403Forbidden,
        { } c when c.Contains("not_found", StringComparison.Ordinal) => StatusCodes.Status404NotFound,
        _ => StatusCodes.Status400BadRequest
    };

    protected static string? Text(JsonObject node, string key) =>
        node[key] is JsonValue v && v.TryGetValue(out string? text) ? text : null;

    protected static bool Flag(JsonObject node, string key) =>
        node[key] is JsonValue v && v.TryGetValue(out bool flag) && flag;

    protected static int? Count(JsonObject node, string key) =>
        node[key] is JsonValue v && v.TryGetValue(out int count) ? count : null;
}
