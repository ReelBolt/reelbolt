using System.Text.Json;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

internal static class ScreeningCloudRead
{
    internal sealed record Bounds(double From, double To, int Limit, int Offset);

    internal sealed record Opened(MediaAnalysisAnswer? Early, IReadOnlyList<MediaAnalysisRequest> Rows);

    internal sealed record Loaded(string Status, string? Note, string? Json, string? Degraded, JsonElement? Summary);

    internal static MediaAnalysisAnswer? TryBounds(MediaAnalysisQuery query, bool whole, out Bounds bounds)
    {
        bounds = new Bounds(double.NegativeInfinity, double.PositiveInfinity, AnalysisReaderBounds.DefaultLimit, 0);
        if (!AnalysisReaderBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Refused(query, windowRefusal!);
        int limit = whole && query.Limit is null ? AnalysisReaderBounds.MaxLimit : AnalysisReaderBounds.DefaultLimit;
        if (query.Limit is not null)
        {
            if (!AnalysisReaderBounds.TryLimit(query.Limit, out limit, out string? limitRefusal))
                return Refused(query, limitRefusal!);
        }

        if (!AnalysisReaderBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Refused(query, cursorRefusal!);
        bounds = new Bounds(from, to, limit, offset);
        return null;
    }

    internal static async Task<Opened> OpenAsync(ScreeningReadContext context, string wireName, CancellationToken ct)
    {
        MediaAnalysisQuery query = context.Query;
        if (!context.Opened.Source.Analysable)
            return new Opened(Answer(query, wireName, AnalysisAnswerStatus.Unavailable, MediaAnalysisAccess.NotAnalysableMessage), []);
        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(context.Db, context.ProjectId, query.MediaRef, ct);
        return new Opened(null, rows);
    }

    internal static async Task<Loaded> LoadAsync(ScreeningReadContext context, IReadOnlyList<MediaAnalysisRequest> rows, string kind, CancellationToken ct)
    {
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == kind).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return new Loaded(AnalysisAnswerStatus.NotAnalysed, "not stored", null, null, null);

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(context.Db, row, DateTime.UtcNow, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return new Loaded(AnalysisAnswerStatus.Working, "still being made", null, null, state.Summary);
        if (state.State == MediaAnalysisStates.Failed)
            return new Loaded(AnalysisAnswerStatus.Failed, state.Reason ?? MediaAnalysisAccess.TimedOutReason, null, null, state.Summary);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return new Loaded(AnalysisAnswerStatus.NotApplicable, state.Reason ?? "does not apply to this media", null, null, state.Summary);
        if (state.State != MediaAnalysisStates.Ready)
            return new Loaded(AnalysisAnswerStatus.NotAnalysed, "not stored", null, null, null);

        if (!await MediaAnalysisAccess.MayServeAsync(context.Db, context.ProjectId, context.Query.MediaRef, row, ct))
            return new Loaded(AnalysisAnswerStatus.Unavailable, "cannot be read right now", null, null, null);
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(context.Db, row, ct);
        if (json is null)
            return new Loaded(AnalysisAnswerStatus.Degraded, "the stored result could not be read", null, null, state.Summary);
        return new Loaded(
            AnalysisAnswerStatus.Ready, null, json,
            state.Outdated == true ? "made by an older detector" : null, state.Summary);
    }

    internal static ScreeningStoredKind ToStored(Loaded loaded) => loaded.Status switch
    {
        AnalysisAnswerStatus.Ready => ScreeningStoredKind.Ready(loaded.Json!) with { Degraded = loaded.Degraded },
        AnalysisAnswerStatus.Failed or AnalysisAnswerStatus.Degraded => ScreeningStoredKind.Failed(loaded.Note ?? "did not finish"),
        _ => ScreeningStoredKind.NotMeasured(loaded.Note ?? "not stored")
    };

    internal static MediaAnalysisAnswer Refused(MediaAnalysisQuery query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisAnswerStatus.Refused, note);

    internal static MediaAnalysisAnswer Answer(
        MediaAnalysisQuery query, string kind, string status, string? note, MediaAnalysisNextStep? nextStep = null, JsonElement? summary = null) =>
        new(query.MediaRef, kind, status, note, nextStep, Summary: summary);
}
