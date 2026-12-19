using System.Text.Json;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Reads the stored <c>cutpoints</c> result of one file with the same items the hosted reader pages. The local indexer does not
/// produce this kind, so a file with no stored result answers <c>notAnalysed</c> with the named code
/// <see cref="CutPointFormat.NotProducedLocally"/>, never an empty success.
/// </summary>
public sealed class CutpointsLocalScreeningKindReader : ILocalScreeningKindReader
{
    private const string Label = "cut-point analysis";

    public string Kind => MediaAnalysisKinds.Cutpoints;

    public AnalysisAnswer Read(LocalScreeningReadContext context)
    {
        AnalysisRequest query = context.Query;
        if (!AnalysisBounds.TryWindow(query.FromSec, query.ToSec, out double from, out double to, out string? windowRefusal))
            return Plain(query, AnalysisStatus.Refused, windowRefusal!);
        if (!AnalysisBounds.TryLimit(query.Limit, out int limit, out string? limitRefusal))
            return Plain(query, AnalysisStatus.Refused, limitRefusal!);
        if (!AnalysisBounds.TryCursor(query.Cursor, out int offset, out string? cursorRefusal))
            return Plain(query, AnalysisStatus.Refused, cursorRefusal!);

        if (!MediaRef.TryParse(query.MediaRef, out Guid fileId)
            || context.Store.ListFiles(context.ProjectId).FirstOrDefault(f => f.Id == fileId) is not { } file)
            return Plain(query, AnalysisStatus.NotFound, "No media of this project matches that reference.");
        if (file.Kind is not (FileKinds.Video or FileKinds.Audio))
            return Plain(query, AnalysisStatus.Unavailable, AnalysisReader.NotAnalysableMessage);

        if (query.MinGrade is not null && !CutPointFormat.IsGrade(query.MinGrade))
            return new(query.MediaRef, Kind, AnalysisStatus.Refused, "minGrade must be clean, usable or risky.", Code: CutPointFormat.MinGradeInvalidCode);

        AnalysisRecord? row = context.Store.GetAnalysis(file.Sha256, MediaAnalysisKinds.Cutpoints, CutPointFormat.Version);
        if (row is null)
            return new AnalysisAnswer(
                query.MediaRef, Kind, AnalysisStatus.NotAnalysed,
                $"The local engine does not make {Label}, so there is nothing to show for this file.",
                Code: CutPointFormat.NotProducedLocally);
        if (row.ErrorCode is not null)
            return Plain(query, AnalysisStatus.Failed, $"The {Label} did not finish for this file.");

        CutPointItems.Shaped shaped;
        try
        {
            shaped = CutPointItems.Shape(row.Json, from, to, query.MinGrade);
        }
        catch (JsonException)
        {
            return Plain(query, AnalysisStatus.Degraded, $"The stored {Label} result could not be read. Ask for the analysis again.", StoredRowShape.Code(Kind));
        }

        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisBounds.Take(shaped.Items, offset, limit, AnalysisBounds.CharactersOf);
        string? note = overCharacters
            ? "One stored item is larger than one page's character cap; it is returned whole, so this page is not complete."
            : items.Count == 0
                ? shaped.StoredCount == 0
                    ? $"The {Label} ran and found nothing to list."
                    : "Nothing in the window you asked for."
                : null;
        return new AnalysisAnswer(query.MediaRef, Kind, AnalysisStatus.Ready, note, null, items, null, hasMore || overCharacters, nextCursor);
    }

    private AnalysisAnswer Plain(AnalysisRequest query, string status, string note, string? code = null) => new(query.MediaRef, Kind, status, note, Code: code);
}
