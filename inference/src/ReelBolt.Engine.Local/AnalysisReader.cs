using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Engine.Local;

/// <summary>Row and character bounds every analysis page obeys, and the cursor and window parsing they share; the same rules as the hosted reader.</summary>
public static class AnalysisBounds
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxCharacters = 16000;

    public static bool TryWindow(double? fromSec, double? toSec, out double from, out double to, out string? refusal)
    {
        from = fromSec ?? double.NegativeInfinity;
        to = toSec ?? double.PositiveInfinity;
        refusal = null;
        if (fromSec is not null && (double.IsNaN(from) || double.IsInfinity(from)))
        {
            refusal = "fromSec must be a finite number.";
            return false;
        }

        if (toSec is not null && (double.IsNaN(to) || double.IsInfinity(to)))
        {
            refusal = "toSec must be a finite number.";
            return false;
        }

        if (!(to > from))
        {
            refusal = "toSec must be greater than fromSec.";
            return false;
        }

        return true;
    }

    public static bool TryLimit(int? requested, out int limit, out string? refusal)
    {
        refusal = null;
        if (requested is null)
        {
            limit = DefaultLimit;
            return true;
        }

        if (requested < 1)
        {
            limit = DefaultLimit;
            refusal = "limit must be at least 1.";
            return false;
        }

        limit = Math.Min(requested.Value, MaxLimit);
        return true;
    }

    public static bool TryCursor(string? cursor, out int offset, out string? refusal)
    {
        refusal = null;
        offset = 0;
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            offset = 0;
            refusal = "cursor is not a page cursor this reader gave.";
            return false;
        }

        return true;
    }

    public static (IReadOnlyList<T> Items, bool HasMore, string? NextCursor, bool OverCharacters) Take<T>(
        IReadOnlyList<T> items, int offset, int limit, Func<T, int> characters)
    {
        List<T> page = [];
        var used = 0;
        var index = Math.Min(offset, items.Count);
        while (index < items.Count && page.Count < limit)
        {
            var size = characters(items[index]);
            if (page.Count > 0 && used + size > MaxCharacters)
            {
                break;
            }

            page.Add(items[index]);
            used += size;
            index++;
        }

        var overCharacters = used > MaxCharacters;
        var hasMore = index < items.Count;
        return (page, hasMore, hasMore ? index.ToString(CultureInfo.InvariantCulture) : null, overCharacters);
    }

    public static int CharactersOf(JsonElement item) => item.GetRawText().Length;
}

/// <summary>Answer statuses, spelled as the hosted reader spells them.</summary>
public static class AnalysisStatus
{
    public const string Ready = "ready";
    public const string Degraded = "degraded";
    public const string NotAnalysed = "notAnalysed";
    public const string NotApplicable = "notApplicable";
    public const string Working = "working";
    public const string Failed = "failed";
    public const string Refused = "refused";
    public const string NotFound = "notFound";
    public const string Unavailable = "unavailable";
    public const string NotAvailableLocally = "notAvailableLocally";
}

/// <summary>What to do next when an analysis is not ready.</summary>
public sealed record AnalysisNextStep(string Kind, string Cost, string Instruction);

/// <summary>The beat grid summary carried beside beat times.</summary>
public sealed record AnalysisBeatGridView(
    double Bpm,
    double BeatSec,
    int BeatsPerBar,
    double Confidence,
    bool Steady,
    double DurationSec,
    double AnalysedSec,
    double? DropSec,
    double? OutroSec);

/// <summary>One page of a stored analysis, in the hosted answer shape.</summary>
public sealed record AnalysisAnswer(
    string MediaRef,
    string Kind,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AnalysisNextStep? NextStep = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JsonElement>? Items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AnalysisBeatGridView? BeatGrid = null,
    bool Truncated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NextCursor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null);

/// <summary>A request to read one analysis kind of one file.</summary>
public sealed record AnalysisRequest(
    string MediaRef,
    string Kind,
    double? FromSec = null,
    double? ToSec = null,
    string? Cursor = null,
    int? Limit = null,
    string? MinGrade = null);

/// <summary>Parses the <c>file:&lt;guid&gt;</c> media reference.</summary>
public static class MediaRef
{
    public static bool TryParse(string? value, out Guid fileId)
    {
        var raw = value is not null && value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? value[5..] : value;
        return Guid.TryParse(raw, out fileId);
    }

    public static string Of(Guid fileId) => $"file:{fileId:D}";
}

/// <summary>Wire names of the analysis kinds and how they map to stored kinds.</summary>
public static class AnalysisKinds
{
    public static readonly IReadOnlyList<string> All = ["shots", "silences", "motion", "events", "beats", "gaps"];

    public static string? StoredKind(string wire) => wire.Trim().ToLowerInvariant() switch
    {
        "shots" => FootageKinds.Shots,
        "silences" => FootageKinds.Silence,
        "motion" => FootageKinds.Motion,
        "events" => FootageKinds.Events,
        "beats" => FootageKinds.Beats,
        _ => null,
    };

    public static string? WireName(string wire) => All.FirstOrDefault(k => string.Equals(k, wire.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>The editor's state of one analysis kind of one file; <see cref="State"/> is one of none, queued, running, ready, failed, not_applicable.</summary>
public sealed record MediaKindState(string State, string? Reason, DateTimeOffset? UpdatedAt);

/// <summary>Spellings of <see cref="MediaKindState.State"/> and the kinds the editor reads, in the editor's order.</summary>
public static class MediaAnalysisStates
{
    public const string None = "none";
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string NotApplicable = "not_applicable";
    public const string TranscriptKind = FootageKinds.Transcript;

    public static readonly IReadOnlyList<string> Kinds =
        [FootageKinds.Silence, FootageKinds.Shots, FootageKinds.Motion, TranscriptKind, FootageKinds.Beats, FootageKinds.Events];
}

/// <summary>One kind's state and, only when it is ready, its stored result JSON.</summary>
public sealed record StoredAnalysis(MediaKindState State, string? Json);

/// <summary>Reads stored analysis rows into hosted-shaped answers; a port of the hosted reader's pure parts over the local store.</summary>
public sealed partial class AnalysisReader
{
    public const string NotAnalysableMessage = "Only video and audio files can be analysed.";
    public const string NotAvailableLocallyNote = "This analysis needs a transcript, and transcription is not available on the local engine.";

    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;
    private readonly LocalStore _store;
    private readonly Func<string, string> _versionOf;

    /// <summary>True when a background indexer exists to produce the missing kinds; without one nothing is ever queued.</summary>
    public bool IndexerRuns { get; init; }

    /// <summary>True when the engine was started with a transcription provider; without one a transcript that was never made is not applicable.</summary>
    public bool TranscriptionConfigured { get; init; }

    /// <summary>True while the indexer has been asked for a file and has not finished with it, so a kind without a row is queued and not idle.</summary>
    public Func<Guid, bool> IsRequested { get; init; } = static _ => false;

    public AnalysisReader(LocalStore store, Func<string, string> versionOf)
    {
        _store = store;
        _versionOf = versionOf;
    }

    /// <summary>The state of every kind the editor shows for one file, from the stored rows and the indexer state, without parsing any result.</summary>
    public IReadOnlyDictionary<string, MediaKindState> States(FileRecord file)
    {
        var planned = FootageIndexer.PlannedKinds(file);
        var states = new Dictionary<string, MediaKindState>(StringComparer.Ordinal);
        foreach (var kind in MediaAnalysisStates.Kinds)
        {
            states[kind] = StateOf(file, kind, planned);
        }

        return states;
    }

    /// <summary>The state of one kind of a file and, when it is ready, the stored result exactly as the analysis wrote it.</summary>
    public StoredAnalysis Stored(FileRecord file, string kind)
    {
        var state = StateOf(file, kind, FootageIndexer.PlannedKinds(file));
        if (state.State != MediaAnalysisStates.Ready)
        {
            return new StoredAnalysis(state, null);
        }

        var row = _store.GetAnalysis(file.Sha256, kind, _versionOf(kind));
        return row is { ErrorCode: null }
            ? new StoredAnalysis(state, row.Json)
            : new StoredAnalysis(new MediaKindState(MediaAnalysisStates.None, null, null), null);
    }

    /// <summary>The state of one kind with its summary when it is ready; a ready result that cannot be read is reported as failed, never as an empty success.</summary>
    public (MediaKindState State, JsonObject? Summary) StateWithSummary(FileRecord file, string kind)
    {
        var stored = Stored(file, kind);
        if (stored.Json is null)
        {
            return (stored.State, null);
        }

        try
        {
            return (stored.State, AnalysisSummaries.Of(kind, stored.Json));
        }
        catch (JsonException)
        {
            return (new MediaKindState(MediaAnalysisStates.Failed, $"The stored {Label(kind)} result could not be read. Analyse again.", stored.State.UpdatedAt), null);
        }
    }

    /// <summary>Forgets the stored failure of each named kind, so the indexer makes it again; kinds that are not failed are left alone.</summary>
    public void ForgetFailures(FileRecord file, IEnumerable<string> kinds)
    {
        foreach (var kind in kinds)
        {
            if (StateOf(file, kind, FootageIndexer.PlannedKinds(file)).State == MediaAnalysisStates.Failed
                && _store.GetAnalysis(file.Sha256, kind, _versionOf(kind)) is { ErrorCode: not null })
            {
                _store.DeleteAnalysis(file.Sha256, kind, _versionOf(kind));
            }
        }
    }

    private MediaKindState StateOf(FileRecord file, string kind, IReadOnlyList<string> planned)
    {
        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
        {
            return new MediaKindState(MediaAnalysisStates.NotApplicable, NotAnalysableMessage, null);
        }

        if (file.State is FileStates.ProbeFailed or FileStates.ProbeUnavailable)
        {
            return new MediaKindState(MediaAnalysisStates.Failed, "The file could not be probed, so it cannot be analysed.", null);
        }

        var transcript = kind == MediaAnalysisStates.TranscriptKind;
        if (!(transcript ? planned.Contains(FootageKinds.Silence) : planned.Contains(kind)))
        {
            return new MediaKindState(MediaAnalysisStates.NotApplicable, $"This file does not carry what {Label(kind)} needs.", null);
        }

        var row = _store.GetAnalysis(file.Sha256, kind, _versionOf(kind));
        if (row is null)
        {
            if (transcript)
            {
                return !TranscriptionConfigured
                    ? new MediaKindState(MediaAnalysisStates.NotApplicable, TranscriptionAccess.NotConfiguredMessage, null)
                    : IndexerRuns && IsRequested(file.Id)
                        ? new MediaKindState(MediaAnalysisStates.Queued, null, null)
                        : new MediaKindState(MediaAnalysisStates.None, null, null);
            }

            return IndexerRuns && (file.State is FileStates.New or FileStates.Changed || IsRequested(file.Id))
                ? new MediaKindState(MediaAnalysisStates.Queued, null, null)
                : new MediaKindState(MediaAnalysisStates.None, null, null);
        }

        if (row.ErrorCode == FootageErrorCodes.NotApplicable)
        {
            return new MediaKindState(MediaAnalysisStates.NotApplicable, $"This file does not carry what {Label(kind)} needs.", row.CreatedAt);
        }

        return row.ErrorCode is not null
            ? new MediaKindState(MediaAnalysisStates.Failed, $"The {Label(kind)} did not finish for this file.", row.CreatedAt)
            : new MediaKindState(MediaAnalysisStates.Ready, null, row.CreatedAt);
    }

    public AnalysisAnswer Read(Guid projectId, AnalysisRequest query)
    {
        if (ReadScreening(projectId, query) is { } screened)
        {
            return screened;
        }

        var wire = AnalysisKinds.WireName(query.Kind ?? string.Empty);
        if (wire is null)
        {
            return Refused(query, $"'{query.Kind}' is not an analysis kind. Use one of: {string.Join(", ", AnalysisKinds.All)}.");
        }

        if (!AnalysisBounds.TryWindow(query.FromSec, query.ToSec, out var from, out var to, out var windowRefusal))
        {
            return Refused(query, windowRefusal!);
        }

        if (!AnalysisBounds.TryLimit(query.Limit, out var limit, out var limitRefusal))
        {
            return Refused(query, limitRefusal!);
        }

        if (!AnalysisBounds.TryCursor(query.Cursor, out var offset, out var cursorRefusal))
        {
            return Refused(query, cursorRefusal!);
        }

        if (!MediaRef.TryParse(query.MediaRef, out var fileId)
            || _store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return Answer(query, wire, AnalysisStatus.NotFound, "No media of this project matches that reference.");
        }

        if (wire == "gaps")
        {
            return Answer(query, wire, AnalysisStatus.NotAvailableLocally, NotAvailableLocallyNote);
        }

        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
        {
            return Answer(query, wire, AnalysisStatus.Unavailable, NotAnalysableMessage);
        }

        var stored = AnalysisKinds.StoredKind(wire)!;
        var row = _store.GetAnalysis(file.Sha256, stored, _versionOf(stored));
        if (row is null)
        {
            return file.State is FileStates.New or FileStates.Changed
                ? Answer(query, wire, AnalysisStatus.Working, $"The {Label(wire)} is still being made. Read this again shortly.")
                : Answer(query, wire, AnalysisStatus.NotAnalysed, $"No {Label(wire)} has been run for this file, so there is nothing to show yet.", NextStepFor(stored));
        }

        if (row.ErrorCode == FootageErrorCodes.NotApplicable)
        {
            return Answer(query, wire, AnalysisStatus.NotApplicable, $"This file does not carry what {Label(wire)} needs, so it does not apply.");
        }

        if (row.ErrorCode is not null)
        {
            return Answer(query, wire, AnalysisStatus.Failed, $"The {Label(wire)} did not finish for this file.", NextStepFor(stored));
        }

        Parsed parsed;
        try
        {
            parsed = Parse(row.Json, wire, from, to);
        }
        catch (JsonException)
        {
            return Answer(query, wire, AnalysisStatus.Degraded, $"The stored {Label(wire)} result could not be read. Ask for the analysis again.", NextStepFor(stored));
        }

        var status = parsed.Status;
        var note = status == AnalysisStatus.Degraded ? DegradedNote(wire, parsed.Degraded, parsed.Truncated) : null;
        var (items, hasMore, nextCursor, overCharacters) = AnalysisBounds.Take(parsed.Items, offset, limit, AnalysisBounds.CharactersOf);
        note ??= overCharacters
            ? "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete."
            : items.Count == 0 ? EmptyNote(wire, parsed.StoredCount, from, to) : null;

        return new AnalysisAnswer(query.MediaRef, wire, status, note, null, items, parsed.Grid, hasMore || overCharacters, nextCursor);
    }

    /// <summary>One window of the stored transcript, words in time order, paged by the same row and character bounds as every other analysis read.</summary>
    public AnalysisAnswer ReadTranscript(Guid projectId, AnalysisRequest query)
    {
        const string wire = MediaAnalysisStates.TranscriptKind;
        if (!AnalysisBounds.TryWindow(query.FromSec, query.ToSec, out var from, out var to, out var windowRefusal))
        {
            return Refused(query, windowRefusal!);
        }

        if (!AnalysisBounds.TryLimit(query.Limit, out var limit, out var limitRefusal))
        {
            return Refused(query, limitRefusal!);
        }

        if (!AnalysisBounds.TryCursor(query.Cursor, out var offset, out var cursorRefusal))
        {
            return Refused(query, cursorRefusal!);
        }

        if (!MediaRef.TryParse(query.MediaRef, out var fileId)
            || _store.ListFiles(projectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return Answer(query, wire, AnalysisStatus.NotFound, "No media of this project matches that reference.");
        }

        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
        {
            return Answer(query, wire, AnalysisStatus.Unavailable, NotAnalysableMessage);
        }

        var row = _store.GetAnalysis(file.Sha256, wire, _versionOf(wire));
        if (row is null)
        {
            return Answer(query, wire, AnalysisStatus.NotAnalysed, NoTranscriptNote, TranscriptNextStep);
        }

        if (row.ErrorCode == FootageErrorCodes.NotApplicable)
        {
            return Answer(query, wire, AnalysisStatus.NotApplicable, "This file has no audio, so there is no transcript.");
        }

        if (row.ErrorCode is not null)
        {
            return Answer(query, wire, AnalysisStatus.Failed, "The transcription did not finish for this file.", TranscriptNextStep);
        }

        AnalysisTranscriptResult? stored;
        try
        {
            stored = JsonSerializer.Deserialize<AnalysisTranscriptResult>(row.Json, Json);
        }
        catch (JsonException)
        {
            stored = null;
        }

        if (stored?.Words is not { } words || words.Any(w => !double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || (w.Confidence is { } c && !double.IsFinite(c))))
        {
            return Answer(query, wire, AnalysisStatus.Degraded, "The stored transcript could not be read. Ask for the transcript again.", TranscriptNextStep);
        }

        var inWindow = words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .Select(w => w with { Text = w.Text.Trim() })
            .ToList();
        var storedCount = inWindow.Count;
        inWindow = [.. inWindow.Where(w => IsInWindow(w.StartSec, w.EndSec, from, to)).OrderBy(w => w.StartSec)];
        var (items, hasMore, nextCursor, overCharacters) = AnalysisBounds.Take(inWindow, offset, limit, w => Element(w).GetRawText().Length);
        var note = stored.Truncated
            ? "The transcript was cut short when it was made, so later words may be missing."
            : overCharacters
                ? "One stored word is larger than one page's character cap; it is returned whole, so this page is not complete."
                : items.Count == 0
                    ? storedCount > 0 ? "The transcript has no words in this time window." : "The transcript was made and found no speech."
                    : null;
        return new AnalysisAnswer(
            query.MediaRef, wire, stored.Truncated ? AnalysisStatus.Degraded : AnalysisStatus.Ready, note, null,
            [.. items.Select(w => Element(w))], null, hasMore || overCharacters, nextCursor, stored.Language);
    }

    private const string NoTranscriptNote =
        "No transcript has been made for this file, so there are no words to show yet. Transcription needs a key (Settings > AI keys) and this project's consent.";

    private static readonly AnalysisNextStep TranscriptNextStep = new(
        MediaAnalysisStates.TranscriptKind, "own-key", "Ask for the transcript in the editor or through the analysis route once the project allows it, then read the words here.");

    private static Parsed Parse(string json, string wire, double from, double to)
    {
        List<JsonElement> items = [];
        var storedCount = 0;
        var storedTruncated = false;
        var degraded = false;
        AnalysisBeatGridView? grid = null;
        switch (wire)
        {
            case "shots":
                {
                    var result = JsonSerializer.Deserialize<AnalysisShotsResult>(json, Json);
                    foreach (var shot in result?.Shots ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(shot.StartSec, shot.EndSec))
                        {
                            degraded = true;
                            continue;
                        }

                        if (IsInWindow(shot.StartSec, shot.EndSec, from, to))
                        {
                            items.Add(Element(shot));
                        }
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case "silences":
                {
                    var result = JsonSerializer.Deserialize<AnalysisSilenceResult>(json, Json);
                    foreach (var range in result?.Ranges ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(range.StartSec, range.EndSec))
                        {
                            degraded = true;
                            continue;
                        }

                        if (IsInWindow(range.StartSec, range.EndSec, from, to))
                        {
                            items.Add(Element(range));
                        }
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case "motion":
                {
                    var result = JsonSerializer.Deserialize<AnalysisMotionResult>(json, Json);
                    foreach (var window in result?.Windows ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(window.StartSec, window.EndSec, window.Mean))
                        {
                            degraded = true;
                            continue;
                        }

                        if (IsInWindow(window.StartSec, window.EndSec, from, to))
                        {
                            items.Add(Element(window));
                        }
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case "events":
                {
                    var result = JsonSerializer.Deserialize<AnalysisEventsResult>(json, Json);
                    foreach (var stored in result?.Events ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(stored.TimeSec, stored.Strength, stored.Confidence)
                            || (stored.Region is { } region && !IsFinite(region.X, region.Y, region.W, region.H)))
                        {
                            degraded = true;
                            continue;
                        }

                        if (IsInWindow(stored.TimeSec, from, to))
                        {
                            items.Add(Element(stored));
                        }
                    }

                    storedTruncated = result?.Truncated == true;
                    degraded = result?.Degraded == true;
                    break;
                }

            case "beats":
                {
                    var result = JsonSerializer.Deserialize<AnalysisBeatsResult>(json, Json);
                    if (result is not null)
                    {
                        foreach (var beat in result.BeatTimesSec ?? [])
                        {
                            storedCount++;
                            if (!double.IsFinite(beat))
                            {
                                degraded = true;
                                continue;
                            }

                            if (IsInWindow(beat, from, to))
                            {
                                items.Add(Element(beat));
                            }
                        }

                        if (IsFinite(result.Bpm, result.BeatSec, result.Confidence, result.DurationSec, result.AnalysedSec, result.HalfTempoScore, result.DoubleTempoScore)
                            && (result.DropSec is not { } dropSec || double.IsFinite(dropSec))
                            && (result.OutroSec is not { } outroSec || double.IsFinite(outroSec)))
                        {
                            grid = new AnalysisBeatGridView(
                                result.Bpm, result.BeatSec, result.BeatsPerBar, result.Confidence, result.Steady,
                                result.DurationSec, result.AnalysedSec, result.DropSec, result.OutroSec);
                        }
                        else
                        {
                            degraded = true;
                        }
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }
        }

        var status = degraded || storedTruncated ? AnalysisStatus.Degraded : AnalysisStatus.Ready;
        return new Parsed(status, items, storedCount, storedTruncated, degraded, grid);
    }

    private static bool IsFinite(params double[] values) => values.All(double.IsFinite);

    private static bool IsInWindow(double startSec, double endSec, double from, double to) => endSec > from && startSec < to;

    private static bool IsInWindow(double timeSec, double from, double to) => timeSec >= from && timeSec < to;

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static AnalysisAnswer Refused(AnalysisRequest query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisStatus.Refused, note);

    private static AnalysisAnswer Answer(AnalysisRequest query, string kind, string status, string? note, AnalysisNextStep? nextStep = null) =>
        new(query.MediaRef, kind, status, note, nextStep);

    private static AnalysisNextStep NextStepFor(string storedKind) =>
        new(storedKind, "free", "The local engine indexes this file in the background. Read this kind again shortly.");

    private static string Label(string wire) => wire switch
    {
        "shots" => "shot detection",
        "silences" or "silence" => "silence detection",
        "motion" => "motion analysis",
        "events" => "event detection",
        "beats" => "beat analysis",
        "transcript" => "transcription",
        _ => "analysis",
    };

    private static string ItemWord(string wire) => wire switch
    {
        "shots" => "cuts",
        "silences" => "silent ranges",
        "motion" => "motion windows",
        "events" => "events",
        "beats" => "beats",
        _ => "items",
    };

    private static string DegradedNote(string wire, bool detectorDegraded, bool truncated) =>
        detectorDegraded
            ? "Part of the event detection failed, so some events may be missing."
            : truncated
                ? $"The stored {Label(wire)} result was cut short when it was made, so later items may be missing."
                : $"The stored {Label(wire)} result is incomplete. Ask for the analysis again.";

    private static string EmptyNote(string wire, int storedCount, double from, double to)
    {
        var windowed = !double.IsNegativeInfinity(from) || !double.IsPositiveInfinity(to);
        return storedCount > 0 && windowed
            ? $"No {ItemWord(wire)} fall in this time window."
            : $"The {Label(wire)} ran and found no {ItemWord(wire)}.";
    }

    private sealed record Parsed(string Status, IReadOnlyList<JsonElement> Items, int StoredCount, bool Truncated, bool Degraded, AnalysisBeatGridView? Grid);
}
