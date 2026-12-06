using System.Text.Json.Nodes;
using ReelBolt.Inference.Api.Services.Auth;

namespace ReelBolt.Inference.Api.Services.PublicApi;

public sealed record PublicToolRefusal(int Status, string Code, string Message, object? Extras = null);

/// <summary>Turns an assistant tool's refusal body (<c>{ error, code? }</c>) into the status and named code the public API answers.</summary>
public static class PublicToolRefusals
{
    public const string MediaEgressMessage =
        "Sending this project's avatar or object pictures to the AI service is not allowed over the API. Allow it for the project in the app, then repeat the call.";

    public static PublicToolRefusal? From(JsonObject answer)
    {
        string? error = answer["error"] is JsonValue e && e.TryGetValue(out string? text) ? text : null;
        bool failed = error is not null || answer["ok"] is JsonValue ok && ok.TryGetValue(out bool value) && !value || answer["planGate"] is not null;
        if (!failed) return null;

        string? code = answer["code"] is JsonValue c && c.TryGetValue(out string? raw) ? raw : null;
        string message = error ?? "The request was refused.";
        object? extras = null;
        if (answer["details"] is JsonObject details) extras = details.DeepClone();
        else if (answer["planGate"] is JsonObject gate) extras = new JsonObject { ["planGate"] = gate.DeepClone() };

        return code switch
        {
            "media_egress_not_allowed" => new PublicToolRefusal(StatusCodes.Status403Forbidden, "MEDIA_EGRESS_NOT_ALLOWED", MediaEgressMessage),
            "INSUFFICIENT_CREDITS" => new PublicToolRefusal(StatusCodes.Status402PaymentRequired, "INSUFFICIENT_CREDITS", message, extras),
            "GRAPHIC_RATE_LIMITED" => new PublicToolRefusal(StatusCodes.Status429TooManyRequests, "GRAPHIC_RATE_LIMITED", message, extras),
            "INVALID_PICTURE_OPS" => new PublicToolRefusal(StatusCodes.Status400BadRequest, PublicApiErrorCodes.InvalidRequest, message),
            "GRAPHIC_NOT_REVISABLE" => new PublicToolRefusal(StatusCodes.Status409Conflict, "GRAPHIC_NOT_REVISABLE", message, extras),
            EmailVerificationGate.ErrorCode => new PublicToolRefusal(StatusCodes.Status403Forbidden, code, message),
            "GATE_UNAVAILABLE" => new PublicToolRefusal(StatusCodes.Status503ServiceUnavailable, code, message),
            "TURN_CONCURRENCY_LIMIT" => new PublicToolRefusal(StatusCodes.Status429TooManyRequests, code, message),
            not null => new PublicToolRefusal(answer["planGate"] is not null ? StatusCodes.Status402PaymentRequired : StatusCodes.Status409Conflict, code, message, extras),
            null when message.StartsWith("stale confirmationToken", StringComparison.Ordinal) =>
                new PublicToolRefusal(StatusCodes.Status409Conflict, "ESTIMATE_STALE", "The estimate no longer matches this request; get a new estimate and send its estimateToken."),
            null when message is "picture not found" or "no picture open" or "design change not found" =>
                new PublicToolRefusal(StatusCodes.Status404NotFound, PublicApiErrorCodes.NotFound, "The picture was not found."),
            null when answer["planGate"] is not null => new PublicToolRefusal(StatusCodes.Status402PaymentRequired, "PLAN_LIMIT", message, extras),
            _ => new PublicToolRefusal(StatusCodes.Status400BadRequest, PublicApiErrorCodes.InvalidRequest, message, extras)
        };
    }
}
