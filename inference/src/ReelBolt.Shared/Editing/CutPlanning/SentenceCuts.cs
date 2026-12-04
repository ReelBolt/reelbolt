using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>What <see cref="SentenceCuts.Apply"/> did, for the step output and its warning.</summary>
/// <param name="Widened">Spans with an edge that moved to a speech-unit boundary within reach.</param>
/// <param name="SpansMerged">Spans folded into an earlier one of the same source because snapping made them touch.</param>
/// <param name="AddedMs">How much longer the program became through snapping, in milliseconds.</param>
/// <param name="Duplicates">Folds into a span that was not the one just before (a listed order that replays a sentence).</param>
/// <param name="Unsnapped">Edges inside a unit with no boundary in reach: left where the editor put them.</param>
public sealed record SentenceCutsReport(int Widened, int SpansMerged, int AddedMs, int Duplicates = 0, int Unsnapped = 0)
{
    /// <summary>Warning code: snapping made two spans of one source cover the same sentence; it plays once, at its first occurrence.</summary>
    public const string DuplicateCode = "sentence_played_once";

    public bool Changed => Widened > 0 || SpansMerged > 0 || Unsnapped > 0;

    /// <summary>The step-output node. <c>dropped</c> stays in it, always 0: the pass never drops a kept span.</summary>
    public JsonObject ToNode()
    {
        JsonObject node = new()
        {
            ["widened"] = Widened,
            ["dropped"] = 0,
            ["spansMerged"] = SpansMerged,
            ["addedMs"] = AddedMs
        };
        if (Duplicates > 0) node["duplicatesMerged"] = Duplicates;
        if (Unsnapped > 0) node["unsnappedEdges"] = Unsnapped;
        return node;
    }
}

/// <summary>
/// Cuts land on sentence or clause boundaries where that costs almost nothing. Runs on the final span list, after every stage
/// that fits the length (TrimEnds, WholeShots, the target fit) and before the speech-safe pass. An edge inside a speech unit
/// moves to the nearest unit boundary within <see cref="SnapToleranceSec"/>, never into footage a neighbouring kept span of the
/// source covers; an edge with no boundary in reach stays and is counted. A kept span is never dropped and the editor's
/// cuts are never undone, so the pass does not look at the target length. Spans with no speech in them, compositions and
/// generated clips are untouched. Pure and deterministic.
/// </summary>
public static class SentenceCuts
{
    /// <summary>An edge moves to a unit boundary only when one is within this many seconds; further out it stays where the editor put it.</summary>
    public const double SnapToleranceSec = 0.30;

    // A deliberate jump cut (a cut that is meant to land mid-thought) comes later with the cut-edge words (plan item I2):
    // it will skip this pass for the span it names. Nothing skips it by default.

    /// <summary>
    /// Snaps each span edge that falls inside a speech unit to the nearest unit boundary within <see cref="SnapToleranceSec"/>.
    /// Never drops a span and never widens into footage another kept span of the source ends or starts in (an edge may only
    /// move up to the neighbouring kept span, so the editor's cut is not undone). An edge with no boundary in reach stays and
    /// is counted in <see cref="SentenceCutsReport.Unsnapped"/>.
    /// </summary>
    public static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, SentenceCutsReport Report) Apply(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations)
    {
        int n = spans.Count;
        var snapped = new (double Start, double End)[n];
        double[] grew = new double[n];
        int unsnapped = 0;
        for (int i = 0; i < n; i++)
        {
            var span = spans[i];
            snapped[i] = (span.Start, span.End);
            if (!unitsBySource.TryGetValue(span.SourceIndex, out IReadOnlyList<SpeechUnit>? units) || units.Count == 0) continue;

            // The reach of each edge: no further than the kept footage next to it.
            double lowest = 0;
            double highest = sourceDurations.TryGetValue(span.SourceIndex, out double duration) && duration > 0 ? duration : double.PositiveInfinity;
            for (int j = 0; j < n; j++)
            {
                if (j == i || spans[j].SourceIndex != span.SourceIndex) continue;
                if (spans[j].End <= span.Start + 1e-9) lowest = Math.Max(lowest, spans[j].End);
                if (spans[j].Start >= span.End - 1e-9) highest = Math.Min(highest, spans[j].Start);
            }

            double start = span.Start, end = span.End;
            foreach (SpeechUnit u in units)
            {
                if (u.StartSec + 0.002 < span.Start && span.Start < u.EndSec - 0.002)
                {
                    double down = span.Start - u.StartSec, up = u.EndSec - span.Start;
                    if (down <= up && down <= SnapToleranceSec && u.StartSec >= lowest - 1e-9) start = u.StartSec;
                    else if (up < down && up <= SnapToleranceSec && u.EndSec < span.End - 0.05) start = u.EndSec;
                    else unsnapped++;
                }

                if (u.StartSec + 0.002 < span.End && span.End < u.EndSec - 0.002)
                {
                    double up = u.EndSec - span.End, down = span.End - u.StartSec;
                    if (up <= down && up <= SnapToleranceSec && u.EndSec <= highest + 1e-9) end = u.EndSec;
                    else if (down < up && down <= SnapToleranceSec && u.StartSec > span.Start + 0.05) end = u.StartSec;
                    else unsnapped++;
                }
            }

            if (end <= start) continue;
            snapped[i] = (start, end);
            grew[i] = (end - start) - (span.End - span.Start);
        }

        var built = Build(spans, snapped, grew);
        // "Widened" is the historical name of the step-output field: it counts every span with a moved edge, outward or inward.
        int movedCount = 0;
        double addedSec = 0;
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(snapped[i].Start - spans[i].Start) < 1e-9 && Math.Abs(snapped[i].End - spans[i].End) < 1e-9) continue;
            movedCount++;
            addedSec += Math.Max(0, grew[i]);
        }

        return (built.Spans, new SentenceCutsReport(movedCount, built.Merged, (int)Math.Round(addedSec * 1000), built.Duplicates, unsnapped));
    }

    /// <summary>
    /// The span list with every snapped span that now overlaps or touches an earlier span of the
    /// same source folded into the FIRST one (so a sentence never plays twice, adjacent in the list or not; in a listed order the
    /// first occurrence keeps its place). <c>Duplicates</c> counts the folds into a span that was not the one just before.
    /// </summary>
    private static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, int Merged, int Duplicates) Build(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        (double Start, double End)[] widened, double[] grew)
    {
        var result = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>(spans.Count);
        var resultGrew = new List<bool>(spans.Count);
        int merged = 0, duplicates = 0;
        for (int i = 0; i < spans.Count; i++)
        {
            var span = spans[i];
            (double start, double end) = widened[i];
            bool grewHere = grew[i] > 1e-9;

            int into = -1;
            for (int j = 0; j < result.Count; j++)
            {
                if (result[j].SourceIndex != span.SourceIndex) continue;
                if (start > result[j].End + 1e-9 || end < result[j].Start - 1e-9) continue;
                // Only widening makes spans meet: spans that already touched before it are not this pass's business.
                if (!grewHere && !resultGrew[j]) continue;
                into = j;
                break;
            }

            if (into < 0)
            {
                result.Add((start, end, span.SourceIndex, span.OriginIds));
                resultGrew.Add(grewHere);
                continue;
            }

            var target = result[into];
            result[into] = (Math.Min(target.Start, start), Math.Max(target.End, end), target.SourceIndex,
                [.. target.OriginIds, .. span.OriginIds.Where(id => !target.OriginIds.Contains(id))]);
            resultGrew[into] = true;
            merged++;
            if (into != result.Count - 1) duplicates++;

            // The union may now reach spans listed after the first one: fold those in too, so nothing plays twice.
            for (int k = result.Count - 1; k > into; k--)
            {
                if (result[k].SourceIndex != result[into].SourceIndex) continue;
                if (result[k].Start > result[into].End + 1e-9 || result[k].End < result[into].Start - 1e-9) continue;
                if (!resultGrew[k] && !resultGrew[into]) continue;
                var u = result[into];
                result[into] = (Math.Min(u.Start, result[k].Start), Math.Max(u.End, result[k].End), u.SourceIndex,
                    [.. u.OriginIds, .. result[k].OriginIds.Where(id => !u.OriginIds.Contains(id))]);
                result.RemoveAt(k);
                resultGrew.RemoveAt(k);
                merged++;
                duplicates++;
            }
        }

        return (result, merged, duplicates);
    }
}
