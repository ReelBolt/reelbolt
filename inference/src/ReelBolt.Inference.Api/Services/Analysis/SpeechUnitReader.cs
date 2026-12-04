using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// One phrase end of a source: an opaque, stable id and the second the phrase's last word ends. The id never encodes
/// the word text or a second, and the end is derived by <see cref="SentenceBoundaries"/> from the stored transcript,
/// never written by a model.
/// </summary>
public sealed record SpeechUnitEnd(string UnitId, double EndSec);

/// <summary>
/// The phrase ends of one source with the honesty state of the transcript they came from: <c>ready</c>, <c>degraded</c>
/// (the stored transcript was cut short or could not be read) or <c>notAnalysed</c> (there is no stored transcript yet).
/// An answer over <see cref="SpeechUnitReader.MaxUnits"/> ends is refused as <c>tooManyUnits</c>, never truncated.
/// </summary>
public sealed record SpeechUnitAnswer(
    string Status,
    IReadOnlyList<SpeechUnitEnd> Units,
    int? Limit = null,
    string? Note = null);

/// <summary>Why a units read could not answer, before any phrase end is derived.</summary>
public enum SpeechUnitLookup
{
    Ok,
    NotFound,
    Unavailable,
    NotAnalysable
}

/// <summary>The outcome of one units read: an answer, or the reason the source could not be read.</summary>
public sealed record SpeechUnitRead(SpeechUnitLookup Lookup, SpeechUnitAnswer? Answer);

/// <summary>
/// The phrase ends of one project media file, derived by the one first-party rule the cut planner uses
/// (<see cref="SentenceBoundaries"/>) from the stored transcript's words and measured gaps. It reuses
/// <see cref="MediaAnalysisAccess"/>'s project lookup, hold, staleness and store gate, so a caller sees the same
/// source and the same honesty states the transcript reader does. No answer carries a storage key or word text.
/// Project access is the caller's, exactly once, so this stays one read of the access service per request.
/// </summary>
public static class SpeechUnitReader
{
    public const string StatusReady = "ready";
    public const string StatusDegraded = "degraded";
    public const string StatusNotAnalysed = "notAnalysed";
    public const string StatusTooMany = "tooManyUnits";

    /// <summary>The most phrase ends one answer carries. More than this is refused by name, never truncated silently.</summary>
    public const int MaxUnits = 20_000;

    private const string UnitIdPrefix = "su-";

    private const string NoTranscriptNote =
        "No transcript has been made for this file, so there are no phrase ends to show yet.";

    private const string UnreadableNote =
        "The stored transcript could not be read, so its phrase ends cannot be shown.";

    private const string NoWordsNote =
        "The stored transcript carries no words list, so its phrase ends cannot be shown.";

    private const string TooManyGapsNote =
        "The transcript has more than 20,000 measured pauses, so its phrase ends cannot be shown. Phrase ends are only listed when the pauses are within the planner's cap.";

    private const string TruncatedNote =
        "The transcript was cut short when it was made, so later phrase ends may be missing.";

    public static async Task<SpeechUnitRead> ReadAsync(
        InferenceApiDbContext db, Guid projectId, string mediaRef, CancellationToken ct)
    {
        if (await MediaAnalysisAccess.IsHeldAsync(db, projectId, mediaRef, ct))
            return new(SpeechUnitLookup.Unavailable, null);
        MediaAnalysisAccess.SourceLookup lookup = await MediaAnalysisAccess.FindSourceAsync(db, projectId, mediaRef, ct);
        if (lookup.Status == MediaAnalysisAccess.SourceStatus.Quarantined)
            return new(SpeechUnitLookup.Unavailable, null);
        if (lookup.Source is not { } source)
            return new(SpeechUnitLookup.NotFound, null);
        if (!source.Analysable)
            return new(SpeechUnitLookup.NotAnalysable, null);

        DateTime now = DateTime.UtcNow;
        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(db, projectId, mediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == MediaAnalysisKinds.Transcript)
            .OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return new(SpeechUnitLookup.Ok, NotAnalysed());

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(db, row, now, ct);
        if (state.State != MediaAnalysisStates.Ready)
            return new(SpeechUnitLookup.Ok, NotAnalysed());

        if (!await MediaAnalysisAccess.MayServeAsync(db, projectId, mediaRef, row, ct))
            return new(SpeechUnitLookup.Unavailable, null);
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(db, row, ct);
        if (json is null)
            return new(SpeechUnitLookup.Ok, Degraded(UnreadableNote));

        StoredTranscript? stored;
        MediaAnalysisAccess.StoredTranscriptGaps gaps;
        try
        {
            stored = JsonSerializer.Deserialize<StoredTranscript>(json, MediaAnalysisJson.Options);
            gaps = MediaAnalysisAccess.ReadStoredGaps(json);
        }
        catch (JsonException)
        {
            return new(SpeechUnitLookup.Ok, Degraded(UnreadableNote));
        }

        if (stored is null)
            return new(SpeechUnitLookup.Ok, Degraded(UnreadableNote));
        if (stored.Words is null)
            return new(SpeechUnitLookup.Ok, Degraded(NoWordsNote));
        if (stored.Words.Any(w => w is null || w.Text is null
            || !double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec)))
            return new(SpeechUnitLookup.Ok, Degraded(UnreadableNote));
        if (gaps.OverLimit)
            return new(SpeechUnitLookup.Ok, Degraded(TooManyGapsNote));

        List<SentenceWord> words = [.. stored.Words.Select(w => new SentenceWord(w.StartSec, w.EndSec, w.Text))];
        List<SentenceSilence> silences = [.. (gaps.Gaps ?? []).Select(g => new SentenceSilence(g.StartSec, g.EndSec))];
        IReadOnlyList<SpeechUnit> units = SentenceBoundaries.Resolve(words, silences, source.DurationSec ?? 0);

        if (units.Count > MaxUnits)
        {
            return new(SpeechUnitLookup.Ok, new SpeechUnitAnswer(
                StatusTooMany,
                [],
                MaxUnits,
                $"This file has more than {MaxUnits:N0} phrase ends, so none are shown. Phrase ends are only listed for a file with {MaxUnits:N0} or fewer."));
        }

        IReadOnlyList<SpeechUnitEnd> ends = [.. units.Select(u => new SpeechUnitEnd(UnitId(u), Math.Round(u.EndSec, 3)))];
        return new(SpeechUnitLookup.Ok, new SpeechUnitAnswer(
            stored.Truncated ? StatusDegraded : StatusReady,
            ends,
            Note: stored.Truncated ? TruncatedNote : null));
    }

    private static SpeechUnitAnswer NotAnalysed() => new(StatusNotAnalysed, [], Note: NoTranscriptNote);

    private static SpeechUnitAnswer Degraded(string note) => new(StatusDegraded, [], Note: note);

    /// <summary>
    /// An opaque, stable id for one unit: a SHA-256 of its start, end and kind. The same stored transcript yields the
    /// same ids on every call, and a re-analysis whose word timings move yields new ones. The text is never hashed.
    /// </summary>
    private static string UnitId(SpeechUnit unit)
    {
        string canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{unit.StartSec:0.000}|{unit.EndSec:0.000}|{(int)unit.EndKind}");
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return UnitIdPrefix + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }
}
