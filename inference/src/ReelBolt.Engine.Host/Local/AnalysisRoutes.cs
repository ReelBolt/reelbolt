using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal sealed record AnalysisServices(AnalysisReader Reader, FootageViews Views, FootageIndexer? Indexer, TranscriptionAccess Transcription);

internal sealed record WindowRequest(string? FromEventId, string? ToEventId, Guid? ExecutionId);

internal sealed record RequestAnalysis(IReadOnlyList<string>? Kinds);

internal static class AnalysisRoutes
{
    private const string Base = "/api/public/v1/projects/{projectId:guid}/media";

    public static void Map(WebApplication app)
    {
        app.MapGet(Base + "/{mediaRef}/analysis/{kind}", GetAnalysis);
        app.MapGet(Base + "/{mediaRef}/analysis", GetStates);
        app.MapPost(Base + "/{mediaRef}/analysis", RequestKinds);
        app.MapGet(Base + "/{mediaRef}/beats", GetBeats);
        app.MapGet(Base + "/video-events", ListEvents);
        app.MapPost(Base + "/video-events/window", DescribeWindow);
    }

    private static IResult GetAnalysis(
        LocalStore store, AnalysisServices services, Guid projectId, string mediaRef, string kind, double? fromSec, double? toSec, string? cursor, int? limit)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        return Map(services.Reader.Read(projectId, new AnalysisRequest(mediaRef, kind, fromSec, toSec, cursor, limit)));
    }

    private static IResult GetStates(LocalStore store, AnalysisServices services, Guid projectId, string mediaRef)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (!MediaRef.TryParse(mediaRef, out _))
        {
            return InvalidMediaRef();
        }

        var states = AnalysisKinds.All.Select(kind =>
        {
            var answer = services.Reader.Read(projectId, new AnalysisRequest(mediaRef, kind, Limit: 1));
            return new { kind, state = answer.Status, note = answer.Note };
        }).ToList();
        return states.All(s => s.state == AnalysisStatus.NotFound)
            ? ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "No media of this project matches that reference.")
            : Results.Json(new { mediaRef, kinds = states });
    }

    private static IResult RequestKinds(LocalStore store, AnalysisServices services, Guid projectId, string mediaRef, RequestAnalysis? body)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (!MediaRef.TryParse(mediaRef, out var fileId))
        {
            return InvalidMediaRef();
        }

        if (store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "No media of this project matches that reference.");
        }

        var kinds = body?.Kinds is { Count: > 0 } requested ? requested : AnalysisKinds.All.Where(k => k != "gaps").ToList();
        var transcript = kinds.Any(k => string.Equals(k, MediaAnalysisStates.TranscriptKind, StringComparison.OrdinalIgnoreCase));
        if (transcript && services.Transcription.Refusal(projectId) is { } refusal)
        {
            return ApiResults.Error(StatusCodes.Status409Conflict, refusal.Code, refusal.Message);
        }

        foreach (var kind in kinds.Where(k => !string.Equals(k, MediaAnalysisStates.TranscriptKind, StringComparison.OrdinalIgnoreCase)))
        {
            if (services.Reader.ScreeningStartRefusalFor(kind) is { } screening)
            {
                return ApiResults.Error(StatusCodes.Status409Conflict, screening.Code, screening.Message);
            }

            var wire = AnalysisKinds.WireName(kind);
            if (wire is null)
            {
                return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", $"'{kind}' is not an analysis kind. Use one of: {string.Join(", ", AnalysisKinds.All)}.");
            }

            if (wire == "gaps")
            {
                return ApiResults.Error(StatusCodes.Status409Conflict, ApiResults.NotAvailableLocally, AnalysisReader.NotAvailableLocallyNote);
            }
        }

        if (transcript)
        {
            services.Reader.ForgetFailures(file, [MediaAnalysisStates.TranscriptKind]);
        }

        services.Indexer?.Prioritise(fileId, transcript);
        return Results.Json(new { mediaRef = MediaRef.Of(fileId), kinds, state = "queued" }, statusCode: StatusCodes.Status202Accepted);
    }

    private static IResult GetBeats(LocalStore store, AnalysisServices services, Guid projectId, string mediaRef)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (!MediaRef.TryParse(mediaRef, out var fileId))
        {
            return InvalidMediaRef();
        }

        var answer = services.Reader.Read(projectId, new AnalysisRequest(MediaRef.Of(fileId), "beats", Limit: 1));
        if (answer.Status is not (AnalysisStatus.Ready or AnalysisStatus.Degraded))
        {
            return Map(answer);
        }

        var file = store.ListFiles(projectId).First(f => f.Id == fileId);
        return services.Views.Beats(file) is { } view
            ? Results.Json(view)
            : ApiResults.Error(StatusCodes.Status409Conflict, "analysis_not_ready", "The beat grid is not ready yet.");
    }

    private static IResult ListEvents(
        LocalStore store, AnalysisServices services, Guid projectId, string? section, string? types, int? limit, int? source, Guid? executionId)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        var typeWords = string.IsNullOrWhiteSpace(types) ? null : types.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        return EventsResult(store, projectId, services.Views.ListEvents(projectId, source, section, typeWords, limit));
    }

    private static IResult DescribeWindow(LocalStore store, AnalysisServices services, Guid projectId, WindowRequest? body)
    {
        if (!ProjectExists(store, projectId))
        {
            return ProjectNotFound();
        }

        if (string.IsNullOrWhiteSpace(body?.FromEventId) || string.IsNullOrWhiteSpace(body.ToEventId))
        {
            return ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", "fromEventId and toEventId are required.");
        }

        return EventsResult(store, projectId, services.Views.DescribeWindow(projectId, body.FromEventId, body.ToEventId));
    }

    private static IResult EventsResult(LocalStore store, Guid projectId, JsonObject? result)
    {
        if (result is null)
        {
            return store.ListFiles(projectId).Any(f => f.State is FileStates.New or FileStates.Changed)
                ? ApiResults.Error(StatusCodes.Status409Conflict, "analysis_not_ready", "The event analysis is not ready yet. Read this again shortly.")
                : ApiResults.Error(StatusCodes.Status404NotFound, "not_found", FootageViews.NoEventsMessage);
        }

        if (result["error"]?.GetValue<string>() is { } error)
        {
            return error.StartsWith("event not found", StringComparison.Ordinal)
                ? ApiResults.Error(StatusCodes.Status404NotFound, "not_found", error)
                : ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", error);
        }

        return Results.Json(result);
    }

    private static IResult Map(AnalysisAnswer answer) => answer.Status switch
    {
        AnalysisStatus.Ready or AnalysisStatus.Degraded => Results.Json(answer),
        AnalysisStatus.NotApplicable => Results.Json(new { state = answer.Status, reason = answer.Note }),
        AnalysisStatus.NotFound => ApiResults.Error(StatusCodes.Status404NotFound, "not_found", answer.Note ?? "No media of this project matches that reference."),
        AnalysisStatus.Refused when answer.Code is { } code => ApiResults.Error(StatusCodes.Status409Conflict, code, answer.Note ?? code),
        AnalysisStatus.Refused => ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", answer.Note ?? "The analysis query is not valid."),
        AnalysisStatus.NotAvailableLocally => ApiResults.Error(StatusCodes.Status409Conflict, ApiResults.NotAvailableLocally, answer.Note ?? AnalysisReader.NotAvailableLocallyNote),
        _ => ApiResults.Error(
            StatusCodes.Status409Conflict, "analysis_not_ready", answer.Note ?? "This analysis is not ready yet.", new { state = answer.Status, nextStep = answer.NextStep }),
    };

    private static bool ProjectExists(LocalStore store, Guid projectId) => store.ListProjects().Any(p => p.Id == projectId);

    private static IResult ProjectNotFound() =>
        ApiResults.Error(StatusCodes.Status404NotFound, "not_found", "The project was not found.");

    private static IResult InvalidMediaRef() =>
        ApiResults.Error(StatusCodes.Status400BadRequest, "invalid_request", "mediaRef must be a file id or file:{id}.");
}
