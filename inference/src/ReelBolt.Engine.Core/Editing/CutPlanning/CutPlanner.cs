using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>The one implementation of <see cref="ICutPlanner"/>: it holds no state, so <see cref="Default"/> is the single instance every caller shares.</summary>
public sealed class CutPlanner : ICutPlanner
{
    public static readonly CutPlanner Default = new();

    private CutPlanner()
    {
    }

    public SpanNormalisationResult NormaliseSpans(SpanNormalisationInput input) => SpanNormaliser.Normalise(input);

    public (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject? Report) FitWholeShots(
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, double targetSec) =>
        WholeShotFit.Apply(spans, targetSec);

    public List<double> PlanTargetLength(IReadOnlyList<double> durations, IReadOnlyList<double>? floors, double targetSec) =>
        TargetLengthPlanner.Plan(durations, floors, targetSec);

    public (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, UnitFitReport Report) FitUnitLength(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyList<double>? floors,
        double targetSec,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)>? keepRanges = null) =>
        UnitLengthFit.Plan(spans, unitsBySource, floors, targetSec, keepRanges);

    public IReadOnlyList<KeepWithoutFootage> KeepsWithoutFootage(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> beforeSpans,
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> afterSpans,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> keepRanges) =>
        UnitLengthFit.KeepsWithoutFootage(beforeSpans, afterSpans, keepRanges);

    public Dictionary<string, (double Start, double End, int SourceIndex)> BuildKeepRanges(
        IEnumerable<VideoEditKeepSpan> keeps, IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes)
    {
        var ranges = new Dictionary<string, (double Start, double End, int SourceIndex)>(StringComparer.Ordinal);
        foreach (VideoEditKeepSpan keep in keeps)
        {
            if (!idTimes.TryGetValue(keep.FromId, out var from) || !idTimes.TryGetValue(keep.ToId, out var to) || from.SourceIndex != to.SourceIndex)
                continue;
            ranges.TryAdd(keep.FromId, (Math.Min(from.Start, to.Start), Math.Max(from.End, to.End), from.SourceIndex));
        }

        return ranges;
    }

    public Dictionary<int, IReadOnlyList<SpeechUnit>> BuildSentenceUnits(
        VideoAnalysisArtifact artifact, IEnumerable<int> sourceIndexes, ISet<int> skip, IDictionary<int, (string Source, string? Reason)>? report = null) =>
        SentenceUnitBuilder.Build(artifact, sourceIndexes, skip, report);

    public JsonObject? SentenceUnitsNode(IDictionary<int, (string Source, string? Reason)> report) => SentenceUnitBuilder.ToNode(report);

    public (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, SentenceCutsReport Report) SnapSentenceCuts(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations) =>
        SentenceCuts.Apply(spans, unitsBySource, sourceDurations);

    public (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, SpeechSafeCutsReport Report) SnapSpeechSafeCuts(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyList<SpeechToken> tokens,
        IReadOnlyList<SilenceInterval>? silences,
        IReadOnlyDictionary<int, double> sourceDurations,
        ISet<int>? skipSources,
        double minSegmentSec,
        double? targetSec = null) =>
        SpeechSafeCuts.Apply(spans, tokens, silences, sourceDurations, skipSources, minSegmentSec, targetSec);

    public (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject Report) SnapSentenceEnd(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations,
        double? targetSec,
        IReadOnlyList<double>? speeds = null,
        bool allowMove = true) =>
        SentenceEndSnap.Apply(spans, unitsBySource, sourceDurations, targetSec, speeds, allowMove);

    public TakeSelectionFilter CreateTakeFilter(IEnumerable<string> selectedTakeIds) => new(selectedTakeIds);
}
