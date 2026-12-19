using System.Text.Json;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// Reads the stored <c>transitions</c> result of one file: its typed boundaries and its shot list, in frames and seconds, paged
/// by time like every other kind. Project and media access were opened by <see cref="MediaAnalysisReader"/> before this runs and arrive as <see cref="ScreeningReadContext.Opened"/>.
/// </summary>
public sealed class TransitionsScreeningKindReader : IScreeningKindReader
{
    private const string Label = "transition detection";

    public string Kind => MediaAnalysisKinds.Transitions;

    public async Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct)
    {
        MediaAnalysisQuery query = context.Query;
        if (!AnalysisReaderBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Plain(query, AnalysisAnswerStatus.Refused, windowRefusal!);
        if (!AnalysisReaderBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Plain(query, AnalysisAnswerStatus.Refused, limitRefusal!);
        if (!AnalysisReaderBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Plain(query, AnalysisAnswerStatus.Refused, cursorRefusal!);

        if (!context.Opened.Source.Analysable)
            return Plain(query, AnalysisAnswerStatus.Unavailable, MediaAnalysisAccess.NotAnalysableMessage);

        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(context.Db, context.ProjectId, query.MediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == MediaAnalysisKinds.Transitions).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return Plain(query, AnalysisAnswerStatus.NotAnalysed, $"No {Label} has been run for this file, so there is nothing to show yet.");

        Controllers.Dto.MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(context.Db, row, DateTime.UtcNow, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return Plain(query, AnalysisAnswerStatus.Working, $"The {Label} is still being made. Read this again shortly.", state.Summary);
        if (state.State == MediaAnalysisStates.Failed)
            return Plain(query, AnalysisAnswerStatus.Failed, state.Reason ?? MediaAnalysisAccess.TimedOutReason, state.Summary);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return Plain(query, AnalysisAnswerStatus.NotApplicable, state.Reason ?? $"This file does not carry what {Label} needs, so it does not apply.", state.Summary);
        if (state.State != MediaAnalysisStates.Ready)
            return Plain(query, AnalysisAnswerStatus.NotAnalysed, $"No {Label} has been run for this file, so there is nothing to show yet.");

        if (!await MediaAnalysisAccess.MayServeAsync(context.Db, context.ProjectId, query.MediaRef, row, ct))
            return Plain(query, AnalysisAnswerStatus.Unavailable, "This media cannot be read right now.");
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(context.Db, row, ct);
        if (json is null)
            return Plain(query, AnalysisAnswerStatus.Degraded, $"The stored {Label} result could not be read. Ask for the analysis again.", state.Summary);

        TransitionsItems.Shaped shaped;
        try
        {
            shaped = TransitionsItems.Shape(json, from, to);
        }
        catch (JsonException)
        {
            return Plain(query, AnalysisAnswerStatus.Degraded, $"The stored {Label} result could not be read. Ask for the analysis again.", state.Summary, TransitionsFormat.ResultUnreadable);
        }

        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(shaped.Items, offset, limit, AnalysisReaderBounds.CharactersOf);
        string? note = overCharacters
            ? "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete."
            : items.Count == 0
                ? shaped.StoredCount == 0
                    ? $"The {Label} ran and found nothing to list."
                    : "Nothing in the window you asked for."
                : null;
        return new MediaAnalysisAnswer(
            query.MediaRef, Kind, AnalysisAnswerStatus.Ready, note, null, items, null, state.Summary, hasMore || overCharacters, nextCursor);
    }

    private MediaAnalysisAnswer Plain(MediaAnalysisQuery query, string status, string note, JsonElement? summary = null, string? code = null) =>
        new(query.MediaRef, Kind, status, note, Summary: summary, Code: code);
}
