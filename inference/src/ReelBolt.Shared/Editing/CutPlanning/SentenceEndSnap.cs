using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>
/// The film ends on a sentence or clause boundary. Runs on the final span list after every stage that can move the last
/// cut (length fit, speech-safe cuts, dynamics). The end counts as ON a boundary when it is not strictly inside any speech
/// unit (so a cut in the pause after a unit, or on its speech-safe tail, is left alone). An end inside a unit moves to that
/// unit's end plus the speech-safe tail (only within <see cref="MaxForwardSec"/>, never into footage another kept span of the
/// same source covers, never past the source end), or back to the end of the previous unit (plus its tail) when that is at most
/// <see cref="MaxBackSec"/> away (an end with no boundary within reach is left as the editor made it and reported as unsnapped); whichever keeps the program within <see cref="TargetTolerance"/> of the target wins, else the
/// nearest, with the overrun reported. No span is ever dropped, and a pause or other non-speech tail is never trimmed.
/// Pure and deterministic.
/// </summary>
public static class SentenceEndSnap
{
    /// <summary>The program may pass the target by this fraction before a boundary is called out of bound.</summary>
    public const double TargetTolerance = 0.10;

    /// <summary>The speech-safe tail kept after a unit's last word (same as the speech-safe cuts pass).</summary>
    public const double TailSec = 0.15;

    /// <summary>The most the end may move forward, in seconds: the same reach as the sentence pass (<see cref="SentenceCuts.SnapToleranceSec"/>).</summary>
    public const double MaxForwardSec = SentenceCuts.SnapToleranceSec;

    /// <summary>The most the end may move back, in seconds: the same reach as forward, so chosen footage is never dropped (an end further from a boundary is left and reported).</summary>
    public const double MaxBackSec = SentenceCuts.SnapToleranceSec;

    private const double OnBoundarySec = 0.05;
    private const double MinSpanSec = 0.3;

    /// <param name="speeds">Optional playback speed of each span (a dynamics ramp), so the length check is on the retimed program.</param>
    /// <param name="allowMove">False only measures: the end is never moved (a beat-synced program keeps its bar-locked cut).</param>
    public static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, JsonObject Report) Apply(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyDictionary<int, double> sourceDurations,
        double? targetSec,
        IReadOnlyList<double>? speeds = null,
        bool allowMove = true)
    {
        var result = spans.ToList();
        if (result.Count == 0) return (result, Node("not_applicable", "no_spans"));

        var last = result[^1];
        if (!unitsBySource.TryGetValue(last.SourceIndex, out IReadOnlyList<SpeechUnit>? units) || units.Count == 0)
            return (result, Node("not_applicable", "no_speech_units"));

        SpeechUnit? inside = units.Cast<SpeechUnit?>()
            .FirstOrDefault(u => u!.Value.StartSec < last.End - OnBoundarySec && last.End < u.Value.EndSec - OnBoundarySec);
        if (inside is null) return (result, OnBoundary(Node("on_boundary", null)));
        if (!allowMove) return (result, Mid(Node("not_applicable", "beat_synced")));

        double duration = sourceDurations.TryGetValue(last.SourceIndex, out double d) && d > 0 ? d : double.PositiveInfinity;
        double Speed(int i) => speeds is not null && i < speeds.Count && speeds[i] > 0 ? speeds[i] : 1.0;
        int lastIdx = result.Count - 1;
        double others = result.Take(lastIdx).Select((s, i) => (s.End - s.Start) / Speed(i)).Sum();
        double lastSpeed = Speed(lastIdx);

        double WithTail(SpeechUnit u)
        {
            double next = units.Where(x => x.StartSec > u.EndSec + 1e-9).Select(x => x.StartSec).DefaultIfEmpty(double.PositiveInfinity).Min();
            return Math.Min(u.EndSec + Math.Min(TailSec, Math.Max(0, next - u.EndSec) / 2), duration);
        }

        // Bound: forward to the end of the unit the cut is in; back to the previous unit's end, never more than MaxBackSec
        // and never leaving the span shorter than MinSpanSec.
        var candidates = new List<double>();
        double forward = WithTail(inside.Value);
        bool coveredByOther = result.Take(lastIdx).Any(o => o.SourceIndex == last.SourceIndex && o.Start < forward - 1e-9 && o.End > last.End + 1e-9);
        if (forward - last.End <= MaxForwardSec + 1e-9 && forward <= duration + 1e-9 && !coveredByOther) candidates.Add(forward);
        SpeechUnit? previous = units.Cast<SpeechUnit?>().Where(u => u!.Value.EndSec <= inside.Value.StartSec + 1e-9)
            .OrderByDescending(u => u!.Value.EndSec).FirstOrDefault();
        if (previous is { } prev)
        {
            double back = WithTail(prev);
            if (back <= last.End && last.End - back <= MaxBackSec && back - last.Start >= MinSpanSec) candidates.Add(back);
        }

        if (candidates.Count == 0)
        {
            // The unit's end is out of reach (or the footage after the cut is another span's): leave the end and say why.
            JsonObject unsnapped = Mid(Node("unsnapped", coveredByOther ? "unit_end_in_footage_of_another_span" : "unit_end_out_of_reach"));
            unsnapped["endSec"] = Math.Round(last.End, 3);
            unsnapped["unitEndSec"] = Math.Round(forward, 3);
            return (result, unsnapped);
        }

        candidates = [.. candidates.OrderBy(e => Math.Abs(e - last.End))];

        bool Fits(double e) => targetSec is not > 0 || others + (e - last.Start) / lastSpeed <= targetSec.Value * (1 + TargetTolerance) + 1e-9;
        double chosen = candidates.FirstOrDefault(Fits);
        bool inBound = candidates.Any(Fits);
        if (!inBound) chosen = candidates[0];

        result[^1] = (last.Start, chosen, last.SourceIndex, last.OriginIds);
        JsonObject report = OnBoundary(Node("snapped", null));
        report["fromSec"] = Math.Round(last.End, 3);
        report["toSec"] = Math.Round(chosen, 3);
        if (!inBound && targetSec is > 0)
        {
            report["lengthOverrunSec"] = Math.Round(others + (chosen - last.Start) / lastSpeed - targetSec.Value, 3);
            report["reason"] = "no_boundary_within_target_tolerance";
        }

        return (result, report);
    }

    private static JsonObject OnBoundary(JsonObject n) { n["onBoundary"] = true; return n; }

    private static JsonObject Mid(JsonObject n) { n["onBoundary"] = false; return n; }

    public static JsonObject NotApplicable(string reason) => Node("not_applicable", reason);

    private static JsonObject Node(string status, string? reason)
    {
        var n = new JsonObject { ["status"] = status };
        if (reason is not null) n["reason"] = reason;
        return n;
    }
}
