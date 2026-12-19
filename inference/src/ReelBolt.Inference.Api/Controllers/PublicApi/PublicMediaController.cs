using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/media</c>: the stored media reads an <c>rbk_</c> key makes through the same
/// bounded readers the assistant uses. Every read re-checks project access, resolves the media token inside this
/// project, honours the output gate and never names a storage key. A kind that is not ready is a <c>409</c> with its
/// state, never a partial guess; an unknown token is a <c>404</c>.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/media")]
public sealed class PublicMediaController : PublicResourceControllerBase
{
    public const int MaxBarTimes = 64;

    private readonly IProjectAccessService _projectAccess;
    private readonly MediaAnalysisReader _reader;
    private readonly ProjectTranscriptReader _transcripts;
    private readonly IPublicToolInvoker _tools;

    public PublicMediaController(
        IProjectAccessService projectAccess,
        MediaAnalysisReader reader,
        ProjectTranscriptReader transcripts,
        IPublicToolInvoker tools)
    {
        _projectAccess = projectAccess;
        _reader = reader;
        _transcripts = transcripts;
        _tools = tools;
    }

    [PublicOperationId("media.analysis.get")]
    [PublicApiExample(200, """{"mediaRef":"example","kind":"example","status":"ok","note":"Example text","nextStep":{"kind":"example","cost":"example","instruction":"example"},"items":[{}],"beatGrid":{"bpm":1.5,"beatSec":1.5,"beatsPerBar":1,"confidence":1.5,"steady":true,"durationSec":1.5,"analysedSec":1.5,"dropSec":1.5,"outroSec":1.5},"summary":{},"truncated":true,"nextCursor":"eyJ2IjoxfQ"}""")]
    [RequireScope(ApiScopes.FilesRead)]
    [HttpGet("{mediaRef}/analysis/{kind}")]
    [ProducesResponseType(typeof(MediaAnalysisAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> GetAnalysis(
        Guid projectId,
        string mediaRef,
        string kind,
        [FromQuery] double? fromSec,
        [FromQuery] double? toSec,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        MediaAnalysisAnswer answer = await _reader.GetMediaAnalysisAsync(
            projectId, new MediaAnalysisQuery(mediaRef, kind, fromSec, toSec, cursor, limit), ct);
        return Map(answer);
    }

    [PublicOperationId("media.transcript.get")]
    [PublicApiExample(200, """{"mediaRef":"example","status":"ok","fromSec":1.5,"toSec":1.5,"language":"example","words":[{"text":"example","startSec":1.5,"endSec":1.5,"estimated":true,"confidence":1.5}],"note":"Example text","nextStep":{"kind":"example","cost":"example","instruction":"example"},"truncated":true,"nextCursor":"eyJ2IjoxfQ"}""")]
    [RequireScope(ApiScopes.FilesRead)]
    [HttpGet("{mediaRef}/transcript")]
    [ProducesResponseType(typeof(TranscriptAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> GetTranscript(
        Guid projectId,
        string mediaRef,
        [FromQuery] double? from,
        [FromQuery] double? to,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (from is null || to is null)
            return InvalidRequest("from and to are required: the transcript is read one window at a time.");

        TranscriptAnswer answer = await _transcripts.ReadProjectTranscriptAsync(
            projectId, new TranscriptQuery(mediaRef, from.Value, to.Value, cursor, limit), ct);
        return MapTranscript(answer);
    }

    [PublicOperationId("media.beats")]
    [PublicApiExample(200, """{"status":"ready","fileName":"example","bpm":1.5,"tempoWord":"example","confidence":1.5,"steady":true,"beatsPerBar":1,"durationSec":1.5,"analysedSec":1.5,"dropSec":1.5,"outroSec":1.5,"barCount":1,"barTimesSec":[1.5],"truncated":true,"message":"Example text"}""")]
    [RequireScope(ApiScopes.FilesRead)]
    [HttpGet("{mediaRef}/beats")]
    [ProducesResponseType(typeof(PublicBeatsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> GetBeats(Guid projectId, string mediaRef, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        string raw = mediaRef.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? mediaRef[5..] : mediaRef;
        if (!Guid.TryParse(raw, out Guid fileId))
            return InvalidRequest("mediaRef must be a file id or file:{id}.");

        MediaAnalysisAnswer stored = await _reader.GetMediaAnalysisAsync(
            projectId, new MediaAnalysisQuery($"file:{fileId:D}", MediaAnalysisKinds.Beats), ct);
        if (stored.Status is not (AnalysisAnswerStatus.Ready or AnalysisAnswerStatus.Degraded))
            return Map(stored);

        return stored.BeatGrid is null
            ? PublicError(StatusCodes.Status409Conflict, "analysis_not_ready", "The beat grid is not ready yet.")
            : Ok(BeatsFromStoredGrid(stored));
    }

    [PublicOperationId("media.events.list")]
    [PublicApiExample(200, """{"total":1,"shown":1,"truncated":true,"events":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","strength":"example","region":"example","what":"A short description","seen":"example","kind":"example","speech":"example","shot":"example"}]}""")]
    [RequireScope(ApiScopes.FilesRead)]
    [HttpGet("video-events")]
    [ProducesResponseType(typeof(PublicVideoEventsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ListVideoEvents(
        Guid projectId,
        [FromQuery] string? section,
        [FromQuery] string? types,
        [FromQuery] int? limit,
        [FromQuery] int? source,
        [FromQuery] Guid? executionId,
        CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunToolAsync("ListVideoEvents", projectId, PublicToolViews.As<PublicVideoEventsView>, ct,
            ("section", section), ("types", types), ("limit", limit), ("source", source),
            ("executionId", executionId?.ToString("D")));
    }

    [PublicOperationId("media.events.window")]
    [PublicApiExample(200, """{"from":"example","to":"example","eventCount":1,"motion":["example"],"events":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","strength":"example","region":"example","what":"A short description","seen":"example","kind":"example","speech":"example","shot":"example"}],"suppressed":1,"speech":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","text":"example"}]}""", Request = """{"fromEventId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","toEventId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [RequireScope(ApiScopes.FilesRead)]
    [HttpPost("video-events/window")]
    [ProducesResponseType(typeof(PublicVideoWindowView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DescribeVideoWindow(
        Guid projectId, [FromBody] PublicVideoEventsWindowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (string.IsNullOrWhiteSpace(request?.FromEventId) || string.IsNullOrWhiteSpace(request.ToEventId))
            return InvalidRequest("fromEventId and toEventId are required.");
        return await RunToolAsync("DescribeVideoWindow", projectId, PublicToolViews.As<PublicVideoWindowView>, ct,
            ("fromEventId", request.FromEventId), ("toEventId", request.ToEventId),
            ("executionId", request.ExecutionId?.ToString("D")));
    }

    private async Task<ActionResult> RunToolAsync(
        string tool, Guid projectId, Func<JsonObject, object?> shape, CancellationToken ct, params (string Name, object? Value)[] arguments)
    {
        JsonObject answer = await _tools.InvokeAsync(
            tool, projectId, null, arguments.ToDictionary(a => a.Name, a => a.Value), ct);
        if (PublicToolAnswer.IsOk(answer))
            return Ok(shape(answer));

        PublicToolAnswer.Refusal refusal = PublicToolAnswer.ToRefusal(answer);
        return PublicError(refusal.Status, refusal.Code, refusal.Message, refusal.Extras);
    }

    private static PublicBeatsView BeatsFromStoredGrid(MediaAnalysisAnswer stored)
    {
        MediaAnalysisBeatGrid grid = stored.BeatGrid!;
        double[] beats = [.. (stored.Items ?? []).Where(item => item.ValueKind == System.Text.Json.JsonValueKind.Number).Select(item => item.GetDouble())];
        double[] allBars = grid.BeatsPerBar > 0
            ? [.. beats.Where((_, index) => index % grid.BeatsPerBar == 0).Select(time => Math.Round(time, 2))]
            : [];
        double[] bars = [.. allBars.Take(MaxBarTimes)];
        return new PublicBeatsView(
            "ready", null, Math.Round(grid.Bpm, 1), null, Math.Round(grid.Confidence, 2), grid.Steady, grid.BeatsPerBar,
            Math.Round(grid.DurationSec, 2), Math.Round(grid.AnalysedSec, 2),
            grid.DropSec is { } drop ? Math.Round(drop, 2) : null, grid.OutroSec is { } outro ? Math.Round(outro, 2) : null,
            allBars.Length, bars, stored.Truncated || allBars.Length > MaxBarTimes, stored.Note);
    }

    private ActionResult Map(MediaAnalysisAnswer answer) => answer.Status switch
    {
        AnalysisAnswerStatus.Ready or AnalysisAnswerStatus.Degraded => Ok(answer),
        AnalysisAnswerStatus.NotApplicable => Ok(new { state = answer.Status, reason = answer.Note }),
        AnalysisAnswerStatus.NotFound => NotFoundError(answer.Note ?? "No media of this project matches that reference."),
        AnalysisAnswerStatus.Forbidden => PublicError(
            StatusCodes.Status403Forbidden, PublicApiErrorCodes.Forbidden, answer.Note ?? PublicApiErrorCodes.MessageForStatus(403)),
        AnalysisAnswerStatus.Refused when answer.Code is { } code => PublicError(StatusCodes.Status409Conflict, code, answer.Note ?? code),
        AnalysisAnswerStatus.Refused => InvalidRequest(answer.Note ?? "The analysis query is not valid."),
        _ => PublicError(StatusCodes.Status409Conflict, "analysis_not_ready",
            answer.Note ?? "This analysis is not ready yet.", new { state = answer.Status, nextStep = answer.NextStep })
    };

    private ActionResult MapTranscript(TranscriptAnswer answer) => answer.Status switch
    {
        AnalysisAnswerStatus.Ready or AnalysisAnswerStatus.Degraded => Ok(answer),
        AnalysisAnswerStatus.NotFound => NotFoundError(answer.Note ?? "No media of this project matches that reference."),
        AnalysisAnswerStatus.Forbidden => PublicError(
            StatusCodes.Status403Forbidden, PublicApiErrorCodes.Forbidden, answer.Note ?? PublicApiErrorCodes.MessageForStatus(403)),
        AnalysisAnswerStatus.Refused => InvalidRequest(answer.Note ?? "The transcript query is not valid."),
        _ => PublicError(StatusCodes.Status409Conflict, "analysis_not_ready",
            answer.Note ?? "This transcript is not ready yet.", new { state = answer.Status, nextStep = answer.NextStep })
    };
}
