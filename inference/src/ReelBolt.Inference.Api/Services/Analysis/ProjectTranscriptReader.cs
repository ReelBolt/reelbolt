using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// Reads the stored transcript of one project media file inside a required time window for the
/// <c>ReadProjectTranscript</c> tool boundary. Every call re-checks project access, resolves the media token inside the
/// project, honours the output gate, and answers with one of the honesty states: notAnalysed (the transcript is metered
/// and has to be priced before it is requested), notApplicable (the file has no audio, with the plain sentence),
/// degraded (the stored transcript was cut short or cannot be read),
/// ready (words, possibly genuinely none in the window), working or failed. Words carry their own start and end and
/// whether the timing was estimated. Pages are bounded by rows and characters. No answer carries a storage key.
/// </summary>
public sealed class ProjectTranscriptReader
{
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public ProjectTranscriptReader(InferenceApiDbContext db, IProjectAccessService projectAccess)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    public async Task<TranscriptAnswer> ReadProjectTranscriptAsync(
        Guid projectId, TranscriptQuery query, CancellationToken ct = default)
    {
        if (!AnalysisReaderBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Refused(query, windowRefusal!);
        if (!AnalysisReaderBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Refused(query, limitRefusal!);
        if (!AnalysisReaderBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Refused(query, cursorRefusal!);

        AnalysisReaderAccess.Opening open = await AnalysisReaderAccess.OpenAsync(_db, _projectAccess, projectId, query.MediaRef, ct);
        if (open.Status != "ok")
            return Answer(query, open.Status, NoteFor(open.Status));
        if (!open.Source!.Analysable)
            return Answer(query, AnalysisAnswerStatus.Unavailable, MediaAnalysisAccess.NotAnalysableMessage);

        DateTime now = DateTime.UtcNow;
        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(_db, projectId, query.MediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == MediaAnalysisKinds.Transcript).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return Answer(query, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote, NextStep);

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(_db, row, now, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return Answer(query, AnalysisAnswerStatus.Working, "The transcript is still being made. Read this again shortly.");
        if (state.State == MediaAnalysisStates.Failed)
            return Answer(query, AnalysisAnswerStatus.Failed, state.Reason ?? MediaAnalysisAccess.TimedOutReason, NextStep);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return Answer(query, AnalysisAnswerStatus.NotApplicable, state.Reason ?? MediaAnalysisMessages.NoAudio);
        if (state.State != MediaAnalysisStates.Ready)
            return Answer(query, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote, NextStep);

        if (!await MediaAnalysisAccess.MayServeAsync(_db, projectId, query.MediaRef, row, ct))
            return Answer(query, AnalysisAnswerStatus.Unavailable, NoteFor(AnalysisAnswerStatus.Unavailable));
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(_db, row, ct);
        if (json is null)
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep);

        StoredTranscript? stored;
        try
        {
            stored = JsonSerializer.Deserialize<StoredTranscript>(json, Json);
        }
        catch (JsonException)
        {
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep);
        }

        if (stored is null)
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep);

        if (stored.Words is null)
            return Answer(query, AnalysisAnswerStatus.Degraded, NoWordsNote, NextStep);

        if (stored.Words.Any(word => !double.IsFinite(word.StartSec) || !double.IsFinite(word.EndSec)
            || (word.Confidence is { } confidence && !double.IsFinite(confidence))))
            return Answer(query, AnalysisAnswerStatus.Degraded, UnreadableNote, NextStep);

        List<TranscriptWord> inWindow = [];
        int storedCount = 0;
        foreach (StoredWord word in stored.Words)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            storedCount++;
            if (AnalysisReaderAccess.IsInWindow(word.StartSec, word.EndSec, from, to))
                inWindow.Add(new TranscriptWord(word.Text.Trim(), word.StartSec, word.EndSec, word.Estimated, word.Confidence));
        }

        inWindow.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        string status = stored.Truncated ? AnalysisAnswerStatus.Degraded : AnalysisAnswerStatus.Ready;
        (IReadOnlyList<TranscriptWord> words, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(inWindow, offset, limit, CharactersOf);

        string? note = stored.Truncated
            ? "The transcript was cut short when it was made, so later words may be missing."
            : overCharacters
                ? OversizedWordNote
                : words.Count == 0
                    ? storedCount > 0
                        ? "The transcript has no words in this time window."
                        : "The transcript was made and found no speech."
                    : null;

        return new TranscriptAnswer(
            query.MediaRef, status, query.FromSec, query.ToSec, stored.Language, words, note, null, hasMore || overCharacters, nextCursor);
    }

    private const string NotAnalysedNote =
        "No transcript has been made for this file, so there are no words to show yet.";

    private const string UnreadableNote =
        "The stored transcript could not be read. Ask for the transcript again.";

    private const string NoWordsNote =
        "The stored transcript carries no words list, so it cannot say whether speech was found. Ask for the transcript again.";

    private const string OversizedWordNote =
        "One stored word is larger than one page's character cap; it is returned whole, so this page is not complete.";

    private static readonly MediaAnalysisNextStep NextStep = new(
        MediaAnalysisKinds.Transcript,
        AnalysisCost.Metered,
        "Transcription is charged by the audio second. Get an estimate first, then ask for the transcript, and read the words here.");

    private static int CharactersOf(TranscriptWord word) =>
        JsonSerializer.SerializeToElement(word, Json).GetRawText().Length;

    private static TranscriptAnswer Refused(TranscriptQuery query, string note) =>
        new(query.MediaRef, AnalysisAnswerStatus.Refused, query.FromSec, query.ToSec, Note: note);

    private static TranscriptAnswer Answer(
        TranscriptQuery query, string status, string? note, MediaAnalysisNextStep? nextStep = null) =>
        new(query.MediaRef, status, query.FromSec, query.ToSec, Note: note, NextStep: nextStep);

    private static string NoteFor(string status) => status switch
    {
        AnalysisAnswerStatus.Forbidden => "You do not have access to this project.",
        AnalysisAnswerStatus.NotFound => "No media of this project matches that reference.",
        AnalysisAnswerStatus.Unavailable => "This media cannot be read right now.",
        _ => status
    };
}

internal sealed record StoredTranscript(string? Language, IReadOnlyList<StoredWord>? Words, bool Truncated);

internal sealed record StoredWord(string Text, double StartSec, double EndSec, bool Estimated, double? Confidence = null);
