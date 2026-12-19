using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

public sealed class ScreeningScanKindReader : IScreeningKindReader
{
    public string Kind => MediaAnalysisKinds.ScreeningScan;

    public async Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct)
    {
        MediaAnalysisQuery query = context.Query;
        if (ScreeningCloudRead.TryBounds(query, whole: true, out ScreeningCloudRead.Bounds bounds) is { } refusal)
            return refusal;

        ScreeningCloudRead.Opened open = await ScreeningCloudRead.OpenAsync(context, Kind, ct);
        if (open.Early is not null)
            return open.Early;

        Dictionary<string, ScreeningStoredKind> stored = [];
        foreach (string kind in ScreeningInputNames.Loaded)
            stored[kind] = ScreeningCloudRead.ToStored(await ScreeningCloudRead.LoadAsync(context, open.Rows, kind, ct));

        ScreeningDocument document = ScreeningJoin.Build(stored, null, bounds.From, bounds.To);
        ScreeningPage page = ScreeningPaging.Page(document, bounds.Offset, bounds.Limit);
        if (document.Blocked)
        {
            bool failed = document.BlockedState == ScreeningInputStates.Failed;
            return new MediaAnalysisAnswer(
                query.MediaRef, Kind, failed ? AnalysisAnswerStatus.Failed : AnalysisAnswerStatus.NotAnalysed,
                $"The screening read joins on shots, and the shots are not available: {document.BlockedReason}.",
                new MediaAnalysisNextStep(MediaAnalysisKinds.Shots, AnalysisCost.Free, "Shot detection is free to run. Ask for it, then read this kind again."),
                page.Rows);
        }

        return new MediaAnalysisAnswer(
            query.MediaRef, Kind, document.DegradedNote is null ? AnalysisAnswerStatus.Ready : AnalysisAnswerStatus.Degraded, document.DegradedNote,
            Items: page.Rows, Truncated: page.HasMore || page.OverCharacters, NextCursor: page.NextCursor);
    }
}
