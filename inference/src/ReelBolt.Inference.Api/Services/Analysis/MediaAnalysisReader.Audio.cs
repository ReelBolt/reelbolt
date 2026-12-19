using System.Text.Json;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// The hosted reader of the <c>audio</c> screening kind: project and media access were opened by the dispatcher and arrive as
/// <see cref="ScreeningReadContext.Opened"/>; it serves the one stored row through the shared <see cref="AudioTimelineReaderView"/>, and answers the same honesty states
/// the other kinds do. The same stored row answers the same JSON as the local reader, because both render through the view.
/// </summary>
public sealed class AudioScreeningReader : IScreeningKindReader
{
    public string Kind => MediaAnalysisKinds.Audio;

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
            return Answer(query, MediaAnalysisAccess.NotAnalysableMessage, AnalysisAnswerStatus.Unavailable);

        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(context.Db, context.ProjectId, query.MediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == MediaAnalysisKinds.Audio).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return Answer(query, NotAnalysedNote, AnalysisAnswerStatus.NotAnalysed, NextStep);

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(context.Db, row, DateTime.UtcNow, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return Answer(query, WorkingNote, AnalysisAnswerStatus.Working, summary: state.Summary);
        if (state.State == MediaAnalysisStates.Failed)
            return Answer(query, state.Reason ?? MediaAnalysisAccess.TimedOutReason, AnalysisAnswerStatus.Failed, NextStep, summary: state.Summary);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return Answer(query, state.Reason ?? NotApplicableNote, AnalysisAnswerStatus.NotApplicable, summary: state.Summary);
        if (state.State != MediaAnalysisStates.Ready)
            return Answer(query, NotAnalysedNote, AnalysisAnswerStatus.NotAnalysed, NextStep);

        if (!await MediaAnalysisAccess.MayServeAsync(context.Db, context.ProjectId, query.MediaRef, row, ct))
            return Answer(query, "This media cannot be read right now.", AnalysisAnswerStatus.Unavailable);
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(context.Db, row, ct);
        AudioTimelineResult? result = json is null ? null : AudioTimelineReaderView.Parse(json);
        if (result is null)
            return Answer(query, UnreadableNote, AnalysisAnswerStatus.Degraded, NextStep, code: StoredRowShape.Code(MediaAnalysisKinds.Audio));

        bool degraded = !AudioTimelineReaderView.IsCurrent(result) || !AudioTimelineReaderView.IsComplete(result) || result.Truncated;
        string? note = degraded
            ? result.Truncated
                ? TruncatedNote
                : !AudioTimelineReaderView.IsCurrent(result)
                    ? OutdatedNote
                    : IncompleteNote
            : null;
        note ??= state.Outdated == true ? OutdatedNote : null;
        degraded |= state.Outdated == true;

        IReadOnlyList<JsonElement> all = AudioTimelineReaderView.Items(result, from, to);
        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(all, offset, limit, AnalysisReaderBounds.CharactersOf);
        note ??= overCharacters
            ? OversizedItemNote
            : items.Count == 0 && AudioTimelineReaderView.StoredCount(result) > 0
                ? "No loudness points, spans or landmarks fall in this time window."
                : null;

        return new MediaAnalysisAnswer(
            query.MediaRef,
            MediaAnalysisKinds.Audio,
            degraded ? AnalysisAnswerStatus.Degraded : AnalysisAnswerStatus.Ready,
            note,
            degraded ? NextStep : null,
            items,
            Summary: state.Summary,
            Code: degraded ? AudioTimelineReaderView.DegradedCode(result, state.Outdated == true) : null,
            Truncated: hasMore || overCharacters,
            NextCursor: nextCursor);
    }

    private static MediaAnalysisAnswer Refused(MediaAnalysisQuery query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisAnswerStatus.Refused, note);

    private static MediaAnalysisAnswer Answer(
        MediaAnalysisQuery query, string? note, string status,
        MediaAnalysisNextStep? nextStep = null, JsonElement? summary = null, string? code = null) =>
        new(query.MediaRef, MediaAnalysisKinds.Audio, status, note, nextStep, Summary: summary, Code: code);

    private const string NotAnalysedNote = "No audio timeline has been made for this file, so there is nothing to show yet.";

    private const string NotApplicableNote = "This file does not carry what audio analysis needs, so it does not apply.";

    private const string WorkingNote = "The audio timeline is still being made. Read this again shortly.";

    private const string UnreadableNote = "The stored audio timeline result could not be read. Ask for the analysis again.";

    private const string TruncatedNote = "The audio timeline was cut short when it was made, so later loudness points and landmarks may be missing.";

    private const string OutdatedNote = "This audio timeline was made by an older detector; ask for the audio timeline again to refresh it.";

    private const string IncompleteNote = "The stored audio timeline result is incomplete. Ask for the analysis again.";

    private const string OversizedItemNote = "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete.";

    private static MediaAnalysisNextStep NextStep => new(
        MediaAnalysisKinds.Audio,
        AnalysisCost.Free,
        "Audio analysis is free to run. Ask for it, then read this kind again.");
}
