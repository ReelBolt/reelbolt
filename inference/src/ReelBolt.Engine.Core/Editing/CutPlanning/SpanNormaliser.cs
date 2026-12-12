using ReelBolt.Shared.Data.OutputSchemas;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>One resolved keep span: the source range and the editor keep ids it came from.</summary>
public readonly record struct CutSpan(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds);

/// <summary>
/// Everything span normalisation reads: the spans the editor's keeps resolved to, the order rules, the padding and
/// minimum length, the segment cap, and each source's own duration and whether it is a designed composition.
/// </summary>
public sealed record SpanNormalisationInput(
    IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> RawSpans,
    bool KeepOrderAsListed,
    bool ReorderPermitted,
    bool AllowEditorOrder,
    string? DecisionOrder,
    double PrePaddingSec,
    double PostPaddingSec,
    double MinSegmentSec,
    int MaxSegments,
    IReadOnlyDictionary<int, double> SourceDurations,
    IReadOnlySet<int> CompositionSources);

/// <summary>What span normalisation changed, and the spans it produced.</summary>
public sealed record SpanNormalisationResult(
    IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans,
    bool KeepAsListed,
    bool EditorListKeptByPermission,
    int SpansReordered,
    int SpansMerged,
    int OverlapTrimmedSpans,
    int DroppedOverCap,
    string ReorderReason);

/// <summary>
/// Normalises resolved keep spans before any fit: the editor's order (KeepOrder, the decision's own word and the author's
/// permission), sorting within each same-source run, coalescing overlaps and abutments, padding and clamping to each source,
/// dropping spans under the minimum length and capping the segment count. Pure and deterministic.
/// </summary>
public static class SpanNormaliser
{
    private const double AdjacencyEpsilonSec = 1e-6;

    public static SpanNormalisationResult Normalise(SpanNormalisationInput input)
    {
        bool editorAsksForOrder = VideoDecisionOrder.IsAsListed(input.DecisionOrder);
        bool editorOrderDenied = editorAsksForOrder && !input.ReorderPermitted;
        bool editorListKeptByPermission = !editorAsksForOrder
            && !input.KeepOrderAsListed
            && input.AllowEditorOrder
            && string.IsNullOrWhiteSpace(input.DecisionOrder)
            && ListJumpsBackWithinSource(input.RawSpans);
        bool keepAsListed = input.KeepOrderAsListed || (editorAsksForOrder && input.ReorderPermitted) || editorListKeptByPermission;
        string reorderReason = editorOrderDenied
            ? "editor_order_not_allowed"
            : VideoDecisionOrder.IsKnown(input.DecisionOrder) && !string.IsNullOrWhiteSpace(input.DecisionOrder) ? "editor_order_source" : "source_order_default";

        int spansReordered = 0;
        int spansMerged = 0;
        int overlapTrimmedSpans = 0;
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> nonOverlapping = new(input.RawSpans.Count);
        if (keepAsListed)
            (nonOverlapping, overlapTrimmedSpans) = RemoveEarlierCoverage(input.RawSpans);
        for (int runStart = 0; !keepAsListed && runStart < input.RawSpans.Count;)
        {
            int runEnd = runStart + 1;
            while (runEnd < input.RawSpans.Count && input.RawSpans[runEnd].SourceIndex == input.RawSpans[runStart].SourceIndex)
                runEnd++;

            List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> run = input.RawSpans is List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> list
                ? list.GetRange(runStart, runEnd - runStart)
                : [.. input.RawSpans.Skip(runStart).Take(runEnd - runStart)];
            List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> sorted = run.OrderBy(x => x.Start).ToList();
            for (int i = 0; i < run.Count; i++)
            {
                if (!ReferenceEquals(run[i].OriginIds, sorted[i].OriginIds))
                {
                    spansReordered++;
                }
            }

            for (int i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Start < sorted[i - 1].End - AdjacencyEpsilonSec)
                    spansMerged++;
            }

            nonOverlapping.AddRange(sorted);
            runStart = runEnd;
        }

        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> coalesced = keepAsListed
            ? CoalesceInListOrder(nonOverlapping)
            : CoalesceAdjacent(nonOverlapping);

        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> padded = coalesced
            .Select(s =>
            {
                double sourceDurationSec = input.SourceDurations[s.SourceIndex];
                bool isComposition = input.CompositionSources.Contains(s.SourceIndex);
                double pre = isComposition ? 0 : input.PrePaddingSec;
                double post = isComposition ? 0 : input.PostPaddingSec;
                return (
                    Start: Math.Clamp(s.Start - pre, 0, sourceDurationSec),
                    End: Math.Clamp(s.End + post, 0, sourceDurationSec),
                    s.SourceIndex,
                    s.OriginIds);
            })
            .Where(s => s.End > s.Start)
            .ToList();

        padded = keepAsListed
            ? CoalesceInListOrder(RemoveEarlierCoverage(padded).Spans)
            : CoalesceAdjacent(padded);

        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> aboveMinLength =
            padded.Where(s => s.End - s.Start >= input.MinSegmentSec).ToList();

        int droppedOverCap = 0;
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> finalSpans = aboveMinLength;
        int maxSegments = Math.Clamp(input.MaxSegments, 1, 500);
        if (finalSpans.Count > maxSegments)
        {
            droppedOverCap = finalSpans.Count - maxSegments;
            finalSpans = finalSpans.Take(maxSegments).ToList();
        }

        return new SpanNormalisationResult(finalSpans, keepAsListed, editorListKeptByPermission, spansReordered, spansMerged, overlapTrimmedSpans, droppedOverCap, reorderReason);
    }

    /// <summary>
    /// KeepOrder=AsListed: each span minus every part of it an EARLIER span (in list order) of the
    /// same source already covers, in list order. A span split in two by an earlier one becomes two
    /// spans, in source order; one covered entirely disappears. Returns how many spans lost anything.
    /// </summary>
    public static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, int Trimmed) RemoveEarlierCoverage(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        var result = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>(spans.Count);
        var coveredBySource = new Dictionary<int, List<(double Start, double End)>>();
        int trimmed = 0;
        foreach ((double start, double end, int sourceIndex, IReadOnlyList<string> originIds) in spans)
        {
            if (!coveredBySource.TryGetValue(sourceIndex, out List<(double Start, double End)>? covered))
                coveredBySource[sourceIndex] = covered = [];

            List<(double Start, double End)> pieces = [(start, end)];
            foreach ((double cs, double ce) in covered)
            {
                pieces = pieces.SelectMany(p =>
                    p.End <= cs + AdjacencyEpsilonSec || p.Start >= ce - AdjacencyEpsilonSec
                        ? [p]
                        : new[] { (p.Start, Math.Min(p.End, cs)), (Math.Max(p.Start, ce), p.End) }
                            .Where(q => q.Item2 - q.Item1 > AdjacencyEpsilonSec))
                    .ToList();
            }

            if (pieces.Count != 1 || Math.Abs(pieces[0].Start - start) > AdjacencyEpsilonSec || Math.Abs(pieces[0].End - end) > AdjacencyEpsilonSec)
                trimmed++;

            foreach ((double ps, double pe) in pieces.OrderBy(p => p.Start))
                result.Add((ps, pe, sourceIndex, originIds));
            covered.Add((start, end));
        }

        return (result, trimmed);
    }

    /// <summary>
    /// KeepOrder=AsListed's coalescing: merges a span into the one before it only when both come
    /// from the same source and it CONTINUES it forwards (starts where the previous one ends). A
    /// span that jumps back in the clip is a deliberate reorder and stays its own span.
    /// </summary>
    public static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> CoalesceInListOrder(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> result = new();
        foreach ((double start, double end, int sourceIndex, IReadOnlyList<string> originIds) in spans)
        {
            if (result.Count > 0 && result[^1].SourceIndex == sourceIndex &&
                start >= result[^1].End - AdjacencyEpsilonSec && start <= result[^1].End + AdjacencyEpsilonSec)
            {
                (double prevStart, double prevEnd, int prevSource, IReadOnlyList<string> prevOriginIds) = result[^1];
                result[^1] = (prevStart, Math.Max(prevEnd, end), prevSource, prevOriginIds.Concat(originIds).ToList());
            }
            else
            {
                result.Add((start, end, sourceIndex, originIds));
            }
        }

        return result;
    }

    /// <summary>True when, between two consecutive spans of the same clip, the later one ends at or before the earlier one starts: a real reorder.</summary>
    public static bool ListJumpsBackWithinSource(IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        for (int i = 1; i < spans.Count; i++)
        {
            if (spans[i].SourceIndex == spans[i - 1].SourceIndex && spans[i].End <= spans[i - 1].Start)
                return true;
        }

        return false;
    }

    private static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> CoalesceAdjacent(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> result = new();
        foreach ((double start, double end, int sourceIndex, IReadOnlyList<string> originIds) in spans)
        {
            if (result.Count > 0 && result[^1].SourceIndex == sourceIndex && start <= result[^1].End + AdjacencyEpsilonSec)
            {
                (double prevStart, double prevEnd, int prevSource, IReadOnlyList<string> prevOriginIds) = result[^1];
                result[^1] = (prevStart, Math.Max(prevEnd, end), prevSource, prevOriginIds.Concat(originIds).ToList());
            }
            else
            {
                result.Add((start, end, sourceIndex, originIds));
            }
        }

        return result;
    }
}
