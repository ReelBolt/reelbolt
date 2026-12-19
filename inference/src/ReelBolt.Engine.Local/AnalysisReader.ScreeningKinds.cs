using System.Text.Json;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local;

internal static class LocalScreeningRead
{
    internal sealed record Bounds(double From, double To, int Limit, int Offset);

    internal sealed record Opened(AnalysisAnswer? Early, FileRecord? File);

    internal sealed record Loaded(string Status, string? Note, string? Json);

    internal static AnalysisAnswer? TryBounds(AnalysisRequest query, bool whole, out Bounds bounds)
    {
        bounds = new Bounds(double.NegativeInfinity, double.PositiveInfinity, AnalysisBounds.DefaultLimit, 0);
        if (!AnalysisBounds.TryWindow(query.FromSec, query.ToSec, out var from, out var to, out var windowRefusal))
        {
            return Refused(query, windowRefusal!);
        }

        var limit = whole && query.Limit is null ? AnalysisBounds.MaxLimit : AnalysisBounds.DefaultLimit;
        if (query.Limit is not null && !AnalysisBounds.TryLimit(query.Limit, out limit, out var limitRefusal))
        {
            return Refused(query, limitRefusal!);
        }

        if (!AnalysisBounds.TryCursor(query.Cursor, out var offset, out var cursorRefusal))
        {
            return Refused(query, cursorRefusal!);
        }

        bounds = new Bounds(from, to, limit, offset);
        return null;
    }

    internal static Opened Open(LocalScreeningReadContext context, string wire)
    {
        var query = context.Query;
        if (!MediaRef.TryParse(query.MediaRef, out var fileId)
            || context.Store.ListFiles(context.ProjectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return new Opened(Answer(query, wire, AnalysisStatus.NotFound, "No media of this project matches that reference."), null);
        }

        return file.Kind is FileKinds.Video or FileKinds.Audio
            ? new Opened(null, file)
            : new Opened(Answer(query, wire, AnalysisStatus.Unavailable, AnalysisReader.NotAnalysableMessage), null);
    }

    internal static Loaded Load(LocalStore store, FileRecord file, string kind)
    {
        var rows = store.AnalysisKeys(file.Sha256)
            .Where(k => k.Kind == kind)
            .Select(k => store.GetAnalysis(file.Sha256, k.Kind, k.Version))
            .OfType<AnalysisRecord>()
            .OrderBy(r => r.ErrorCode is null ? 0 : 1)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();
        if (rows.Count == 0)
        {
            return file.State is FileStates.New or FileStates.Changed
                ? new Loaded(AnalysisStatus.Working, "still being made", null)
                : new Loaded(AnalysisStatus.NotAnalysed, "not stored", null);
        }

        var row = rows[0];
        if (row.ErrorCode == FootageErrorCodes.NotApplicable)
        {
            return new Loaded(AnalysisStatus.NotApplicable, "does not apply to this media", null);
        }

        return row.ErrorCode is not null
            ? new Loaded(AnalysisStatus.Failed, "did not finish for this file", null)
            : new Loaded(AnalysisStatus.Ready, null, row.Json);
    }

    internal static ScreeningStoredKind ToStored(Loaded loaded) => loaded.Status switch
    {
        AnalysisStatus.Ready => ScreeningStoredKind.Ready(loaded.Json!),
        AnalysisStatus.Failed => ScreeningStoredKind.Failed(loaded.Note ?? "did not finish"),
        _ => ScreeningStoredKind.NotMeasured(loaded.Note ?? "not stored")
    };

    internal static AnalysisAnswer Refused(AnalysisRequest query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisStatus.Refused, note);

    internal static AnalysisAnswer Answer(AnalysisRequest query, string kind, string status, string? note, AnalysisNextStep? nextStep = null) =>
        new(query.MediaRef, kind, status, note, nextStep);
}

public abstract class StoredLocalScreeningKindReader : ILocalScreeningKindReader
{
    public abstract string Kind { get; }

    public AnalysisAnswer Read(LocalScreeningReadContext context)
    {
        var query = context.Query;
        if (LocalScreeningRead.TryBounds(query, whole: false, out var bounds) is { } refusal)
        {
            return refusal;
        }

        var open = LocalScreeningRead.Open(context, Kind);
        if (open.Early is not null)
        {
            return open.Early;
        }

        var loaded = LocalScreeningRead.Load(context.Store, open.File!, Kind);
        var label = ScreeningKindItems.Label(Kind);
        switch (loaded.Status)
        {
            case AnalysisStatus.NotAnalysed:
                return LocalScreeningRead.Answer(query, Kind, AnalysisStatus.NotAnalysed, $"No {label} has been run for this file, so there is nothing to show yet.");
            case AnalysisStatus.Working:
                return LocalScreeningRead.Answer(query, Kind, AnalysisStatus.Working, $"The {label} is still being made. Read this again shortly.");
            case AnalysisStatus.Failed:
                return LocalScreeningRead.Answer(query, Kind, AnalysisStatus.Failed, $"The {label} did not finish for this file.");
            case AnalysisStatus.NotApplicable:
                return LocalScreeningRead.Answer(query, Kind, AnalysisStatus.NotApplicable, $"This file does not carry what the {label} needs, so it does not apply.");
        }

        ScreeningKindPage page;
        try
        {
            page = ScreeningKindItems.Read(Kind, loaded.Json!, bounds.From, bounds.To);
        }
        catch (JsonException)
        {
            return LocalScreeningRead.Answer(query, Kind, AnalysisStatus.Degraded, $"The stored {label} result could not be read. Ask for the analysis again.");
        }

        var degraded = page.Truncated || page.Degraded;
        var (items, hasMore, nextCursor, overCharacters) = AnalysisBounds.Take(page.Items, bounds.Offset, bounds.Limit, AnalysisBounds.CharactersOf);
        var windowed = !double.IsNegativeInfinity(bounds.From) || !double.IsPositiveInfinity(bounds.To);
        var note = degraded
            ? page.Truncated
                ? $"The stored {label} result was cut short when it was made, so later items may be missing."
                : $"Some stored {label} entries were unreadable and skipped."
            : items.Count == 0
                ? page.StoredCount > 0 && windowed
                    ? $"No {ScreeningKindItems.ItemWord(Kind)} fall in this time window."
                    : $"The {label} ran and found no {ScreeningKindItems.ItemWord(Kind)}."
                : null;
        return new AnalysisAnswer(
            query.MediaRef, Kind, degraded ? AnalysisStatus.Degraded : AnalysisStatus.Ready, note, null, items,
            Truncated: hasMore || overCharacters, NextCursor: nextCursor);
    }
}

public sealed class ShotCaptionsLocalScreeningKindReader : StoredLocalScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.ShotCaptions;
}

public sealed class ShotLookLocalScreeningKindReader : StoredLocalScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.ShotLook;
}

public sealed class SubtitleTrackLocalScreeningKindReader : StoredLocalScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.SubtitleTrack;
}

public sealed class ScreeningScanLocalKindReader : ILocalScreeningKindReader
{
    public string Kind => MediaAnalysisKinds.ScreeningScan;

    public AnalysisAnswer Read(LocalScreeningReadContext context)
    {
        var query = context.Query;
        if (LocalScreeningRead.TryBounds(query, whole: true, out var bounds) is { } refusal)
        {
            return refusal;
        }

        var open = LocalScreeningRead.Open(context, Kind);
        if (open.Early is not null)
        {
            return open.Early;
        }

        var stored = new Dictionary<string, ScreeningStoredKind>();
        foreach (var kind in ScreeningInputNames.Loaded)
        {
            stored[kind] = LocalScreeningRead.ToStored(LocalScreeningRead.Load(context.Store, open.File!, kind));
        }

        var document = ScreeningJoin.Build(stored, null, bounds.From, bounds.To);
        var page = ScreeningPaging.Page(document, bounds.Offset, bounds.Limit);
        if (document.Blocked)
        {
            var failed = document.BlockedState == ScreeningInputStates.Failed;
            return new AnalysisAnswer(
                query.MediaRef, Kind, failed ? AnalysisStatus.Failed : AnalysisStatus.NotAnalysed,
                $"The screening read joins on shots, and the shots are not available: {document.BlockedReason}.",
                new AnalysisNextStep(MediaAnalysisKinds.Shots, "free", "Shot detection is free to run. Ask for it, then read this kind again."),
                page.Rows);
        }

        return new AnalysisAnswer(
            query.MediaRef, Kind, document.DegradedNote is null ? AnalysisStatus.Ready : AnalysisStatus.Degraded, document.DegradedNote, null, page.Rows,
            Truncated: page.HasMore || page.OverCharacters, NextCursor: page.NextCursor);
    }
}
