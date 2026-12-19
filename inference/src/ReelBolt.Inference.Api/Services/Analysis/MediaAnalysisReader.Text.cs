using System.Text.Json;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// Reads the stored <c>text</c> kind: the words burned into the picture, in time order, each with its frames and region. The words
/// come from a model reading the picture, so every one is returned fenced as untrusted data, the way transcript words are.
/// </summary>
public sealed class TextScreeningKindReader : IScreeningKindReader
{
    private const string Label = "on-screen text pass";

    public string Kind => MediaAnalysisKinds.Text;

    public async Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct)
    {
        MediaAnalysisQuery query = context.Query;
        if (!AnalysisReaderBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Refused(query, windowRefusal!);
        if (!AnalysisReaderBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Refused(query, limitRefusal!);
        if (!AnalysisReaderBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Refused(query, cursorRefusal!);

        if (!context.Opened.Source.Analysable)
            return Answer(query, AnalysisAnswerStatus.Unavailable, MediaAnalysisAccess.NotAnalysableMessage);

        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(context.Db, context.ProjectId, query.MediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == MediaAnalysisKinds.Text).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return Answer(query, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote, NextStep);

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(context.Db, row, DateTime.UtcNow, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return Answer(query, AnalysisAnswerStatus.Working, $"The {Label} is still being made. Read this again shortly.", summary: state.Summary);
        if (state.State == MediaAnalysisStates.Failed)
            return Answer(query, AnalysisAnswerStatus.Failed, state.Reason ?? MediaAnalysisAccess.TimedOutReason, NextStep, state.Summary);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return Answer(query, AnalysisAnswerStatus.NotApplicable, state.Reason ?? "This file has no picture, so there is no on-screen text.", summary: state.Summary);
        if (state.State != MediaAnalysisStates.Ready)
            return Answer(query, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote, NextStep);

        if (!await MediaAnalysisAccess.MayServeAsync(context.Db, context.ProjectId, query.MediaRef, row, ct))
            return Answer(query, AnalysisAnswerStatus.Unavailable, "This media cannot be read right now.");
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(context.Db, row, ct);
        if (json is null)
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep);

        OnScreenTextView.Shaped shaped;
        try
        {
            shaped = OnScreenTextView.Shape(json, from, to);
        }
        catch (JsonException)
        {
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep, code: StoredRowShape.Code(MediaAnalysisKinds.Text));
        }

        string status = shaped.Degraded ? AnalysisAnswerStatus.Degraded : AnalysisAnswerStatus.Ready;
        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(shaped.Items, offset, limit, AnalysisReaderBounds.CharactersOf);
        string? note = status == AnalysisAnswerStatus.Degraded
            ? $"The stored {Label} result is incomplete. Ask for the analysis again."
            : overCharacters ? "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete."
            : items.Count == 0 ? EmptyNote(shaped.StoredCount, from, to)
            : null;
        return new MediaAnalysisAnswer(
            query.MediaRef, Kind, status, note, null, items, Summary: shaped.Summary, Truncated: hasMore || overCharacters, NextCursor: nextCursor);
    }

    private static string NotAnalysedNote => $"No {Label} has been run for this file, so there is nothing to show yet.";

    private static string UnreadableNote => $"The stored {Label} result could not be read. Ask for the analysis again.";

    private static MediaAnalysisNextStep NextStep { get; } = new(
        MediaAnalysisKinds.Text,
        AnalysisCost.Metered,
        "On-screen text is read by a Vision model and is charged. Get an estimate first, then ask for it; its segments are found without a model and read from numbered crops.");

    private static string EmptyNote(int storedCount, double from, double to)
    {
        bool windowed = !double.IsNegativeInfinity(from) || !double.IsPositiveInfinity(to);
        return storedCount > 0 && windowed
            ? "No on-screen text falls in this time window."
            : "The on-screen text pass ran and measured no text in this file.";
    }

    private static MediaAnalysisAnswer Refused(MediaAnalysisQuery query, string note) =>
        new(query.MediaRef, Kind: MediaAnalysisKinds.Text, Status: AnalysisAnswerStatus.Refused, Note: note);

    private static MediaAnalysisAnswer Answer(
        MediaAnalysisQuery query, string status, string? note, MediaAnalysisNextStep? nextStep = null, JsonElement? summary = null, string? code = null) =>
        new(query.MediaRef, MediaAnalysisKinds.Text, status, note, nextStep, Summary: summary, Code: code);
}
