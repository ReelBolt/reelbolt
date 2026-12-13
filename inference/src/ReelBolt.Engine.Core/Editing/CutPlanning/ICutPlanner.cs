using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>
/// The pure cut-planning stages the compile and the new engine share: span normalisation, whole-shot and target-length
/// fit, sentence-unit building, sentence and speech-safe cuts, the sentence-end snap, and take selection. Every method
/// reads only its arguments: no storage, database or clock, and the same arguments always give the same answer. Stages
/// that need a download or a probe (seam bridges, generated clips, the music beat grid) take their result as data.
/// </summary>
public interface ICutPlanner
{
    /// <summary>Normalises resolved keep spans: order rules, coalescing, padding, minimum length and the segment cap.</summary>
    SpanNormalisationResult NormaliseSpans(SpanNormalisationInput input);

    /// <summary>TargetDurationMode.WholeShots: keeps whole spans that best reach the target, and reports what it dropped.</summary>
    (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject? Report) FitWholeShots(
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, double targetSec);

    /// <summary>The plain target-length fit: how long each span should be, longest first, never below its narration floor.</summary>
    List<double> PlanTargetLength(IReadOnlyList<double> durations, IReadOnlyList<double>? floors, double targetSec);

    /// <summary>The target-length fit at speech-unit boundaries.</summary>
    (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, UnitFitReport Report) FitUnitLength(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyList<double>? floors,
        double targetSec,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)>? keepRanges = null);

    /// <summary>The editor keeps that had footage before the unit fit and have none after it.</summary>
    IReadOnlyList<KeepWithoutFootage> KeepsWithoutFootage(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> beforeSpans,
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> afterSpans,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> keepRanges);

    /// <summary>The lookup the unit fit uses: each editor keep id to the source range it covers.</summary>
    Dictionary<string, (double Start, double End, int SourceIndex)> BuildKeepRanges(
        IEnumerable<VideoEditKeepSpan> keeps, IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes);

    /// <summary>The speech units of each source, from word timings or from transcript segments plus measured pauses.</summary>
    Dictionary<int, IReadOnlyList<SpeechUnit>> BuildSentenceUnits(
        VideoAnalysisArtifact artifact, IEnumerable<int> sourceIndexes, ISet<int> skip, IDictionary<int, (string Source, string? Reason)>? report = null);

    /// <summary>Where each source's speech units came from, or why it has none.</summary>
    JsonObject? SentenceUnitsNode(IDictionary<int, (string Source, string? Reason)> report);

    /// <summary>Moves kept span edges that land inside a sentence or clause onto its boundary when one is near.</summary>
    (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, SentenceCutsReport Report) SnapSentenceCuts(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations);

    /// <summary>Keeps every cut out of a spoken word, moving it to a pause within reach.</summary>
    (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, SpeechSafeCutsReport Report) SnapSpeechSafeCuts(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyList<SpeechToken> tokens,
        IReadOnlyList<SilenceInterval>? silences,
        IReadOnlyDictionary<int, double> sourceDurations,
        ISet<int>? skipSources,
        double minSegmentSec,
        double? targetSec = null);

    /// <summary>Moves the film's last cut onto a sentence or clause boundary.</summary>
    (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject Report) SnapSentenceEnd(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations,
        double? targetSec,
        IReadOnlyList<double>? speeds = null,
        bool allowMove = true);

    /// <summary>The dailies room's take selection, applied to generated clips.</summary>
    TakeSelectionFilter CreateTakeFilter(IEnumerable<string> selectedTakeIds);
}
