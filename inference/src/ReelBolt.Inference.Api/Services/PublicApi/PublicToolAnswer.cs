using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>
/// Turns the answer of a shared tool into a status, a stable code and a message. A tool that names its own HTTP status
/// and code (render, proposals, ops) keeps them; the plain words every tool answers with map to one status each.
/// </summary>
public static class PublicToolAnswer
{
    public sealed record Refusal(int Status, string Code, string Message, JsonObject Extras);

    public static bool IsOk(JsonObject answer)
    {
        if (answer["ok"] is JsonValue v && v.TryGetValue(out bool ok))
            return ok;
        return Text(answer, "error") is null && Text(answer, "code") is null;
    }

    public static Refusal ToRefusal(JsonObject answer)
    {
        string error = Text(answer, "error") ?? Text(answer, "status") ?? Text(answer, "code") ?? "internal";
        string? namedCode = Text(answer, "code");
        bool sentence = error.Contains(' ');
        int status = Number(answer, "httpStatus") ?? Number(answer, "status") ?? StatusOfCode(namedCode) ?? StatusOf(error);
        string code = namedCode ?? (status == 404 ? "NOT_FOUND" : sentence ? "REFUSED" : error.ToUpperInvariant());
        string message = Text(answer, "message") ?? Text(answer, "detail") ?? Text(answer, "reason") ?? (sentence ? error : Describe(error));

        JsonObject extras = new();
        foreach ((string key, JsonNode? value) in answer)
        {
            if (key is "ok" or "error" or "status" or "httpStatus" or "code" or "message" or "detail")
                continue;
            if (value is not null)
                extras[key] = value.DeepClone();
        }

        return new Refusal(status, code, message, extras);
    }

    private static int? StatusOfCode(string? code) => code switch
    {
        "CONTENT_BLOCKED" or "OUTPUT_UNAVAILABLE" => 403,
        "FILE_UNAVAILABLE" => 404,
        _ when code is not null && code.EndsWith("_FAILED", StringComparison.Ordinal) => 500,
        _ => null
    };

    private static int StatusOf(string error) => error switch
    {
        "not_found" or "file not found" or "output not found" => 404,
        _ when error.StartsWith("No video analysis with events", StringComparison.Ordinal) => 404,
        "rate_limited" => 429,
        "busy" or "conflict" or "change_set_changed" or "change_set_dropped" or "change_set_not_pending"
            or "anchor_not_played" => 409,
        "too_large" => 413,
        "not_applicable" or "invalid" or "invalid_document" => 422,
        "estimate_unavailable" or "validation_unavailable" or "unavailable" => 503,
        "internal" or "timeline_unreadable" or "revision_unreadable" => 500,
        _ => 400
    };

    private static string Describe(string error) => error == "not_found"
        ? "The project, timeline or item was not found."
        : $"The request was refused: {error.Replace('_', ' ')}.";

    private static string? Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static int? Number(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out int n) ? n : null;
}
