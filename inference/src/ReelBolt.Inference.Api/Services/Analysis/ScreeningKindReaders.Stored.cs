using System.Text.Json;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Analysis;

public abstract class StoredScreeningKindReader : IScreeningKindReader
{
    public abstract string Kind { get; }

    protected virtual string Cost => AnalysisCost.Free;

    protected virtual string AskInstruction => $"{ScreeningKindItems.Label(Kind)} is free to run. Ask for it, then read this kind again.";

    public async Task<MediaAnalysisAnswer> ReadAsync(ScreeningReadContext context, CancellationToken ct)
    {
        MediaAnalysisQuery query = context.Query;
        if (ScreeningCloudRead.TryBounds(query, whole: false, out ScreeningCloudRead.Bounds bounds) is { } refusal)
            return refusal;

        ScreeningCloudRead.Opened open = await ScreeningCloudRead.OpenAsync(context, Kind, ct);
        if (open.Early is not null)
            return open.Early;

        ScreeningCloudRead.Loaded loaded = await ScreeningCloudRead.LoadAsync(context, open.Rows, Kind, ct);
        MediaAnalysisNextStep next = new(Kind, Cost, AskInstruction);
        string label = ScreeningKindItems.Label(Kind);
        switch (loaded.Status)
        {
            case AnalysisAnswerStatus.NotAnalysed:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.NotAnalysed, $"No {label} has been run for this file, so there is nothing to show yet.", next);
            case AnalysisAnswerStatus.Working:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.Working, $"The {label} is still being made. Read this again shortly.", summary: loaded.Summary);
            case AnalysisAnswerStatus.Failed:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.Failed, loaded.Note, next, loaded.Summary);
            case AnalysisAnswerStatus.NotApplicable:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.NotApplicable, loaded.Note, summary: loaded.Summary);
            case AnalysisAnswerStatus.Unavailable:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.Unavailable, "This media cannot be read right now.");
            case AnalysisAnswerStatus.Degraded:
                return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.Degraded, $"The stored {label} result could not be read. Ask for the analysis again.", next);
        }

        ScreeningKindPage page;
        try
        {
            page = ScreeningKindItems.Read(Kind, loaded.Json!, bounds.From, bounds.To);
        }
        catch (JsonException)
        {
            return ScreeningCloudRead.Answer(query, Kind, AnalysisAnswerStatus.Degraded, $"The stored {label} result could not be read. Ask for the analysis again.", next);
        }

        bool degraded = page.Truncated || page.Degraded || loaded.Degraded is not null;
        (IReadOnlyList<JsonElement> items, bool hasMore, string? nextCursor, bool overCharacters) =
            AnalysisReaderBounds.Take(page.Items, bounds.Offset, bounds.Limit, AnalysisReaderBounds.CharactersOf);
        string? note = degraded
            ? loaded.Degraded is not null
                ? $"This {label} result was {loaded.Degraded}; ask for the analysis again to refresh it."
                : page.Truncated
                    ? $"The stored {label} result was cut short when it was made, so later items may be missing."
                    : $"Some stored {label} entries were unreadable and skipped."
            : items.Count == 0
                ? EmptyNote(page, bounds, label)
                : null;
        return new MediaAnalysisAnswer(
            query.MediaRef, Kind, degraded ? AnalysisAnswerStatus.Degraded : AnalysisAnswerStatus.Ready, note,
            degraded && loaded.Degraded is not null ? next : null, items, Summary: loaded.Summary, Truncated: hasMore || overCharacters, NextCursor: nextCursor);
    }

    private string EmptyNote(ScreeningKindPage page, ScreeningCloudRead.Bounds bounds, string label)
    {
        bool windowed = !double.IsNegativeInfinity(bounds.From) || !double.IsPositiveInfinity(bounds.To);
        return page.StoredCount > 0 && windowed
            ? $"No {ScreeningKindItems.ItemWord(Kind)} fall in this time window."
            : $"The {label} ran and found no {ScreeningKindItems.ItemWord(Kind)}.";
    }
}

public sealed class ShotCaptionsScreeningKindReader : StoredScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.ShotCaptions;

    protected override string Cost => AnalysisCost.Metered;

    protected override string AskInstruction =>
        "Shot captions call the vision provider and are charged. Get an estimate first, then ask for them with the person's agreement; read this kind again afterwards.";
}

public sealed class ShotLookScreeningKindReader : StoredScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.ShotLook;
}

public sealed class SubtitleTrackScreeningKindReader : StoredScreeningKindReader
{
    public override string Kind => MediaAnalysisKinds.SubtitleTrack;
}
