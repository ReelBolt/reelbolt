using System.Text.Json;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local;

/// <summary>
/// The local reader of the <c>audio</c> screening kind: the same stored row answers the same JSON as the hosted reader,
/// because both render through the shared <see cref="AudioTimelineReaderView"/>. The local engine does not run the kind
/// itself, so a file without a stored row is answered with the plain notAnalysed state, never a silent empty.
/// </summary>
public sealed class AudioLocalScreeningReader : ILocalScreeningKindReader
{
    public string Kind => MediaAnalysisKinds.Audio;

    public AnalysisAnswer Read(LocalScreeningReadContext context)
    {
        AnalysisRequest query = context.Query;
        if (!AnalysisBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Refused(query, windowRefusal!);
        if (!AnalysisBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Refused(query, limitRefusal!);
        if (!AnalysisBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Refused(query, cursorRefusal!);

        if (!MediaRef.TryParse(query.MediaRef, out Guid fileId)
            || context.Store.ListFiles(context.ProjectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
        {
            return Answer(query, AnalysisStatus.NotFound, "No media of this project matches that reference.");
        }

        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
        {
            return Answer(query, AnalysisStatus.Unavailable, AnalysisReader.NotAnalysableMessage);
        }

        List<string> versions = context.Store.AnalysisKeys(file.Sha256)
            .Where(k => k.Item1 == MediaAnalysisKinds.Audio)
            .Select(k => k.Item2)
            .ToList();
        string? version = versions.Count > 0 ? versions.Max(StringComparer.Ordinal) : null;
        AnalysisRecord? row = version is null ? null : context.Store.GetAnalysis(file.Sha256, MediaAnalysisKinds.Audio, version);
        if (row is null)
        {
            return Answer(query, AnalysisStatus.NotAnalysed,
                "No audio timeline has been made for this file on the local engine, so there is nothing to show yet.",
                NextStep);
        }

        if (row.ErrorCode == FootageErrorCodes.NotApplicable)
        {
            return Answer(query, AnalysisStatus.NotApplicable, "This file does not carry what audio analysis needs, so it does not apply.");
        }

        if (row.ErrorCode is not null)
        {
            return Answer(query, AnalysisStatus.Failed, "The audio timeline did not finish for this file.", NextStep);
        }

        AudioTimelineResult? result = AudioTimelineReaderView.Parse(row.Json);
        if (result is null)
        {
            return Answer(query, AnalysisStatus.Degraded, "The stored audio timeline result could not be read.", NextStep, StoredRowShape.Code(MediaAnalysisKinds.Audio));
        }

        bool degraded = !AudioTimelineReaderView.IsCurrent(result) || !AudioTimelineReaderView.IsComplete(result) || result.Truncated;
        string? note = degraded
            ? result.Truncated
                ? "The audio timeline was cut short when it was made, so later loudness points and landmarks may be missing."
                : !AudioTimelineReaderView.IsCurrent(result)
                    ? "This audio timeline was made by an older detector; make it again to refresh it."
                    : "The stored audio timeline result is incomplete."
            : null;

        IReadOnlyList<JsonElement> all = AudioTimelineReaderView.Items(result, from, to);
        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisBounds.Take(all, offset, limit, AnalysisBounds.CharactersOf);
        note ??= overCharacters
            ? "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete."
            : items.Count == 0 && AudioTimelineReaderView.StoredCount(result) > 0
                ? "No loudness points, spans or landmarks fall in this time window."
                : null;

        return new AnalysisAnswer(
            query.MediaRef,
            MediaAnalysisKinds.Audio,
            degraded ? AnalysisStatus.Degraded : AnalysisStatus.Ready,
            note,
            degraded ? NextStep : null,
            items,
            Code: degraded ? AudioTimelineReaderView.DegradedCode(result, false) : null,
            Truncated: hasMore || overCharacters,
            NextCursor: nextCursor);
    }

    private static AnalysisAnswer Refused(AnalysisRequest query, string note) =>
        new(query.MediaRef, query.Kind ?? string.Empty, AnalysisStatus.Refused, note);

    private static AnalysisAnswer Answer(AnalysisRequest query, string status, string? note, AnalysisNextStep? nextStep = null, string? code = null) =>
        new(query.MediaRef, MediaAnalysisKinds.Audio, status, note, nextStep, Code: code);

    private static AnalysisNextStep NextStep => new(
        MediaAnalysisKinds.Audio,
        "free",
        "Audio analysis is free to run. Ask for it, then read this kind again.");
}
