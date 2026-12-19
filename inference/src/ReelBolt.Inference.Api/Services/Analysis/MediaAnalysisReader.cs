using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Inference.Api.Services.Analysis;

/// <summary>
/// Reads one stored analysis kind of one project media file for the <c>GetMediaAnalysis</c> tool boundary. Every call
/// re-checks project access, resolves the media token inside the project, honours the output gate, and answers with one
/// of the honesty states: notAnalysed (with the analysis to request and its cost), notApplicable (the kind cannot
/// apply to this file, with the plain sentence), degraded (stored but incomplete), ready (analysed; an empty item list
/// here genuinely means the detector found nothing), working or failed. Pages are
/// bounded by rows and characters. No answer carries a storage key. Scenes are not modelled and are not a kind.
/// </summary>
public sealed partial class MediaAnalysisReader
{
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public MediaAnalysisReader(InferenceApiDbContext db, IProjectAccessService projectAccess)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    public async Task<MediaAnalysisAnswer> GetMediaAnalysisAsync(
        Guid projectId, MediaAnalysisQuery query, CancellationToken ct = default)
    {
        if (await ReadScreeningAsync(projectId, query, ct) is { } screened)
            return screened;
        if (!MediaAnalysisKindNames.TryParse(query.Kind, out MediaAnalysisKind kind))
            return Refused(query, $"'{query.Kind}' is not an analysis kind. Use one of: {string.Join(", ", MediaAnalysisKindNames.All)}.");
        if (!AnalysisReaderBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Refused(query, windowRefusal!);
        if (!AnalysisReaderBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Refused(query, limitRefusal!);
        if (!AnalysisReaderBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Refused(query, cursorRefusal!);

        string wireName = MediaAnalysisKindNames.WireName(kind);
        AnalysisReaderAccess.Opening open = await AnalysisReaderAccess.OpenAsync(_db, _projectAccess, projectId, query.MediaRef, ct);
        if (open.Status != "ok")
            return Answer(query, wireName, open.Status, NoteFor(open.Status));
        if (!open.Source!.Analysable)
            return Answer(query, wireName, AnalysisAnswerStatus.Unavailable, MediaAnalysisAccess.NotAnalysableMessage);

        string storedKind = MediaAnalysisKindNames.StoredKind(kind);
        DateTime now = DateTime.UtcNow;
        List<MediaAnalysisRequest> rows = await MediaAnalysisAccess.LoadRowsAsync(_db, projectId, query.MediaRef, ct);
        MediaAnalysisRequest? row = rows.Where(r => r.Kind == storedKind).OrderByDescending(r => r.UpdatedAt).FirstOrDefault();
        if (row is null)
            return Answer(query, wireName, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote(kind), NextStepFor(kind));

        MediaAnalysisKindState state = await MediaAnalysisAccess.ToStateAsync(_db, row, now, ct);
        if (state.State is MediaAnalysisStates.Queued or MediaAnalysisStates.Running)
            return Answer(query, wireName, AnalysisAnswerStatus.Working, WorkingNote(kind), summary: state.Summary);
        if (state.State == MediaAnalysisStates.Failed)
            return Answer(query, wireName, AnalysisAnswerStatus.Failed, state.Reason ?? MediaAnalysisAccess.TimedOutReason, NextStepFor(kind), summary: state.Summary);
        if (state.State == MediaAnalysisStates.NotApplicable)
            return Answer(query, wireName, AnalysisAnswerStatus.NotApplicable, state.Reason ?? NotApplicableNote(kind), summary: state.Summary);
        if (state.State != MediaAnalysisStates.Ready)
            return Answer(query, wireName, AnalysisAnswerStatus.NotAnalysed, NotAnalysedNote(kind), NextStepFor(kind));

        if (!await MediaAnalysisAccess.MayServeAsync(_db, projectId, query.MediaRef, row, ct))
            return Answer(query, wireName, AnalysisAnswerStatus.Unavailable, NoteFor(AnalysisAnswerStatus.Unavailable));
        string? json = await MediaAnalysisAccess.ReadResultJsonAsync(_db, row, ct);
        if (json is null)
            return Answer(query, wireName, AnalysisAnswerStatus.Degraded, UnreadableNote(kind), NextStepFor(kind));

        ParsedResult parsed;
        try
        {
            parsed = Parse(json, kind, from, to);
        }
        catch (JsonException)
        {
            return Answer(query, wireName, AnalysisAnswerStatus.Degraded, UnreadableNote(kind), NextStepFor(kind));
        }

        if (parsed.GapsAbsent)
            return new MediaAnalysisAnswer(
                query.MediaRef, wireName, AnalysisAnswerStatus.Degraded, GapDataAbsentNote, NextStepFor(kind),
                Items: null, Summary: state.Summary);

        if (parsed.GapsOverLimit)
            return new MediaAnalysisAnswer(
                query.MediaRef, wireName, AnalysisAnswerStatus.Degraded, GapLimitNote, NextStepFor(kind),
                Items: null, Summary: state.Summary);

        string status = state.Outdated == true ? AnalysisAnswerStatus.Degraded : parsed.Status;
        string? note = status == AnalysisAnswerStatus.Degraded
            ? DegradedNote(kind, state.Outdated == true, parsed.Degraded, parsed.Truncated)
            : null;
        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(parsed.Items, offset, limit, AnalysisReaderBounds.CharactersOf);
        note ??= overCharacters
            ? OversizedItemNote
            : items.Count == 0
                ? EmptyNote(kind, parsed.StoredCount, from, to)
                : null;

        return new MediaAnalysisAnswer(
            query.MediaRef, wireName, status, note, state.Outdated == true ? NextStepFor(kind) : null,
            items, parsed.Grid, state.Summary, hasMore || overCharacters, nextCursor);
    }

    private sealed record ParsedResult(
        string Status, IReadOnlyList<JsonElement> Items, int StoredCount, bool Truncated, bool Degraded, MediaAnalysisBeatGrid? Grid,
        bool GapsAbsent = false, bool GapsOverLimit = false);

    private static ParsedResult Parse(string json, MediaAnalysisKind kind, double from, double to)
    {
        List<JsonElement> items = [];
        int storedCount = 0;
        bool storedTruncated = false;
        bool degraded = false;
        bool gapsAbsent = false;
        bool gapsOverLimit = false;
        MediaAnalysisBeatGrid? grid = null;
        switch (kind)
        {
            case MediaAnalysisKind.Shots:
                {
                    AnalysisShotsResult? result = JsonSerializer.Deserialize<AnalysisShotsResult>(json, Json);
                    foreach (AnalysisRange shot in result?.Shots ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(shot.StartSec, shot.EndSec)) { degraded = true; continue; }
                        if (AnalysisReaderAccess.IsInWindow(shot.StartSec, shot.EndSec, from, to)) items.Add(Element(shot));
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case MediaAnalysisKind.Silences:
                {
                    AnalysisSilenceResult? result = JsonSerializer.Deserialize<AnalysisSilenceResult>(json, Json);
                    foreach (AnalysisRange range in result?.Ranges ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(range.StartSec, range.EndSec)) { degraded = true; continue; }
                        if (AnalysisReaderAccess.IsInWindow(range.StartSec, range.EndSec, from, to)) items.Add(Element(range));
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case MediaAnalysisKind.Motion:
                {
                    AnalysisMotionResult? result = JsonSerializer.Deserialize<AnalysisMotionResult>(json, Json);
                    foreach (AnalysisMotionWindow window in result?.Windows ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(window.StartSec, window.EndSec, window.Mean)) { degraded = true; continue; }
                        if (AnalysisReaderAccess.IsInWindow(window.StartSec, window.EndSec, from, to)) items.Add(Element(window));
                    }

                    storedTruncated = result?.Truncated == true;
                    break;
                }

            case MediaAnalysisKind.Events:
                {
                    AnalysisEventsResult? result = JsonSerializer.Deserialize<AnalysisEventsResult>(json, Json);
                    foreach (AnalysisEvent stored in result?.Events ?? [])
                    {
                        storedCount++;
                        if (!IsFinite(stored.TimeSec, stored.Strength, stored.Confidence)
                            || (stored.Region is { } region && !IsFinite(region.X, region.Y, region.W, region.H)))
                        {
                            degraded = true;
                            continue;
                        }

                        if (AnalysisReaderAccess.IsInWindow(stored.TimeSec, from, to)) items.Add(Element(stored));
                    }

                    storedTruncated = result?.Truncated == true;
                    degraded = result?.Degraded == true;
                    break;
                }

            case MediaAnalysisKind.Beats:
                {
                    AnalysisBeatsResult? result = JsonSerializer.Deserialize<AnalysisBeatsResult>(json, Json);
                    if (result is not null)
                    {
                        foreach (double beat in result.BeatTimesSec ?? [])
                        {
                            storedCount++;
                            if (!double.IsFinite(beat)) { degraded = true; continue; }
                            if (AnalysisReaderAccess.IsInWindow(beat, from, to)) items.Add(Element(beat));
                        }

                        if (IsFinite(result.Bpm, result.BeatSec, result.Confidence, result.DurationSec, result.AnalysedSec, result.HalfTempoScore, result.DoubleTempoScore)
                            && (result.DropSec is not { } dropSec || double.IsFinite(dropSec))
                            && (result.OutroSec is not { } outroSec || double.IsFinite(outroSec)))
                        {
                            grid = new MediaAnalysisBeatGrid(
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

            case MediaAnalysisKind.Gaps:
                {
                    MediaAnalysisAccess.StoredTranscriptGaps stored = MediaAnalysisAccess.ReadStoredGaps(json);
                    if (stored.Gaps is null)
                    {
                        gapsAbsent = true;
                        break;
                    }

                    if (stored.OverLimit)
                    {
                        gapsOverLimit = true;
                        break;
                    }

                    foreach (AnalysisGap gap in stored.Gaps)
                    {
                        storedCount++;
                        if (AnalysisReaderAccess.IsInWindow(gap.StartSec, gap.EndSec, from, to)) items.Add(Element(gap));
                    }

                    storedTruncated = stored.Truncated;
                    break;
                }
        }

        string status = degraded || storedTruncated || gapsAbsent || gapsOverLimit ? AnalysisAnswerStatus.Degraded : AnalysisAnswerStatus.Ready;
        return new ParsedResult(status, items, storedCount, storedTruncated, degraded, grid, gapsAbsent, gapsOverLimit);
    }

    private static bool IsFinite(params double[] values) => values.All(double.IsFinite);

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static MediaAnalysisAnswer Refused(MediaAnalysisQuery query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisAnswerStatus.Refused, note);

    private static MediaAnalysisAnswer Answer(
        MediaAnalysisQuery query, string kind, string status, string? note,
        MediaAnalysisNextStep? nextStep = null, JsonElement? summary = null) =>
        new(query.MediaRef, kind, status, note, nextStep, Summary: summary);

    private static string NoteFor(string status) => status switch
    {
        AnalysisAnswerStatus.Forbidden => "You do not have access to this project.",
        AnalysisAnswerStatus.NotFound => "No media of this project matches that reference.",
        AnalysisAnswerStatus.Unavailable => "This media cannot be read right now.",
        _ => status
    };

    private static string Label(MediaAnalysisKind kind) => kind switch
    {
        MediaAnalysisKind.Shots => "shot detection",
        MediaAnalysisKind.Silences => "silence detection",
        MediaAnalysisKind.Motion => "motion analysis",
        MediaAnalysisKind.Events => "event detection",
        MediaAnalysisKind.Beats => "beat analysis",
        MediaAnalysisKind.Gaps => "transcript gap analysis",
        _ => "analysis"
    };

    private static string ItemWord(MediaAnalysisKind kind) => kind switch
    {
        MediaAnalysisKind.Shots => "cuts",
        MediaAnalysisKind.Silences => "silent ranges",
        MediaAnalysisKind.Motion => "motion windows",
        MediaAnalysisKind.Events => "events",
        MediaAnalysisKind.Beats => "beats",
        MediaAnalysisKind.Gaps => "gaps",
        _ => "items"
    };

    private static string NotAnalysedNote(MediaAnalysisKind kind) => kind == MediaAnalysisKind.Gaps
        ? "No transcript has been made for this file, so there are no measured gaps to show yet."
        : $"No {Label(kind)} has been run for this file, so there is nothing to show yet.";

    private static string NotApplicableNote(MediaAnalysisKind kind) =>
        $"This file does not carry what {Label(kind)} needs, so it does not apply.";

    private const string GapDataAbsentNote =
        "The stored transcript was made without measured gaps, so the gaps cannot be shown. Ask for the transcript again to get them.";

    private static string GapLimitNote =>
        $"The stored transcript reports more than {SilenceTrimmer.MaxGapsPerSource:N0} measured gaps, so none are shown. Ask for the transcript again to have fewer measured gaps stored.";

    private const string OversizedItemNote =
        "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete.";

    private static string WorkingNote(MediaAnalysisKind kind) =>
        $"The {Label(kind)} is still being made. Read this again shortly.";

    private static string UnreadableNote(MediaAnalysisKind kind) =>
        $"The stored {Label(kind)} result could not be read. Ask for the analysis again.";

    private static string DegradedNote(MediaAnalysisKind kind, bool outdated, bool detectorDegraded, bool truncated) =>
        outdated
            ? "This event list was made by an older detector; ask for the events again to refresh it."
            : detectorDegraded
                ? "Part of the event detection failed, so some events may be missing."
                : truncated
                    ? $"The stored {Label(kind)} result was cut short when it was made, so later items may be missing."
                    : $"The stored {Label(kind)} result is incomplete. Ask for the analysis again.";

    private static string EmptyNote(MediaAnalysisKind kind, int storedCount, double from, double to)
    {
        bool windowed = !double.IsNegativeInfinity(from) || !double.IsPositiveInfinity(to);
        return storedCount > 0 && windowed
            ? $"No {ItemWord(kind)} fall in this time window."
            : $"The {Label(kind)} ran and found no {ItemWord(kind)}.";
    }

    private static MediaAnalysisNextStep NextStepFor(MediaAnalysisKind kind) => kind == MediaAnalysisKind.Gaps
        ? new(
            MediaAnalysisKindNames.StoredKind(kind),
            AnalysisCost.Metered,
            "Transcripts are charged by the audio second. Get an estimate first, then ask for the transcript; its measured gaps are read here.")
        : new(
            MediaAnalysisKindNames.StoredKind(kind),
            AnalysisCost.Free,
            $"{Label(kind)} is free to run. Ask for it, then read this kind again.");
}
