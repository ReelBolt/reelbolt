using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal sealed record ParsedAnalysisRequest(IReadOnlyList<string> Kinds, IResult? Refusal);

internal static class AnalysisRequests
{
    public const string NoAnalysisToolsMessage = "This engine was started without its analysis tools, so footage cannot be analysed.";
    private const int MaxLanguageLength = 16;
    private static readonly string[] HostedOnlyKinds = ["shot_look", "subtitle_track", "shot_captions"];

    public static string? EditorKind(string? kind)
    {
        var word = kind?.Trim().ToLowerInvariant();
        return MediaAnalysisStates.Kinds.FirstOrDefault(k => k == word);
    }

    public static string UnknownKindMessage(string? kind) =>
        $"'{kind}' is not an analysis kind. Use one of: {string.Join(", ", MediaAnalysisStates.Kinds)}.";

    public static string NotReadyMessage(MediaKindState state) => state.State switch
    {
        MediaAnalysisStates.Queued or MediaAnalysisStates.Running => "This analysis is still being made. Read it again shortly.",
        MediaAnalysisStates.Failed => state.Reason ?? "This analysis did not finish for this file.",
        _ => "This analysis has not been run for this file yet.",
    };

    public static async Task<ParsedAnalysisRequest> ReadAsync(HttpContext context, FileRecord file)
    {
        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
        {
            return Refused(ApiResults.Flat(StatusCodes.Status400BadRequest, "invalid_request", AnalysisReader.NotAnalysableMessage));
        }

        JsonNode? body;
        try
        {
            body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Refused(Invalid("The body must be a JSON object."));
        }

        if (body is not JsonObject request || request["kinds"] is not JsonArray { Count: > 0 } names)
        {
            return Refused(Invalid("Name at least one kind: " + string.Join(", ", MediaAnalysisStates.Kinds) + "."));
        }

        if (request["language"] is JsonValue language && (!language.TryGetValue<string>(out var code) || !IsLanguage(code)))
        {
            return Refused(Invalid("The language must be a short code such as 'en'."));
        }

        List<string> kinds = [];
        foreach (var name in names)
        {
            var text = name is JsonValue value && value.TryGetValue<string>(out var word) ? word : null;
            if (context.RequestServices.GetRequiredService<AnalysisServices>().Reader.ScreeningStartRefusalFor(text) is { } screening)
            {
                return Refused(Refuse(screening));
            }

            if (EditorKind(text) is { } kind)
            {
                if (!kinds.Contains(kind))
                {
                    kinds.Add(kind);
                }

                continue;
            }

            return Refused(text is not null && HostedOnlyKinds.Contains(text.Trim().ToLowerInvariant())
                ? ApiResults.Flat(StatusCodes.Status409Conflict, ApiResults.NotAvailableLocally, $"'{text}' is not available on the local engine.")
                : Invalid(UnknownKindMessage(text)));
        }

        return new ParsedAnalysisRequest(kinds, null);
    }

    public static IResult Refuse(TranscriptionRefusal refusal) =>
        ApiResults.Flat(StatusCodes.Status409Conflict, refusal.Code, refusal.Message);

    public static IResult Refuse(ReelBolt.Shared.Analysis.ScreeningRefusal refusal) =>
        ApiResults.Flat(StatusCodes.Status409Conflict, refusal.Code, refusal.Message);

    private static bool IsLanguage(string? code) =>
        code is { Length: <= MaxLanguageLength } && code.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    private static IResult Invalid(string message) => ApiResults.Flat(StatusCodes.Status400BadRequest, "invalid_request", message);

    private static ParsedAnalysisRequest Refused(IResult refusal) => new([], refusal);
}
