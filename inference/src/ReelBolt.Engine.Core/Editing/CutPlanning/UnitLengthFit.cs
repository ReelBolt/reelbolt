using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>One span the length fit changed (or could not change), with the reason.</summary>
public sealed record UnitFitSpan(int Index, IReadOnlyList<string> OriginIds, double EditedSec, double FittedSec, string Reason);

/// <summary>An editor keep (by origin id) whose footage the length fit removed entirely.</summary>
public sealed record KeepWithoutFootage(string OriginId, string Reason);

/// <summary>What <see cref="UnitLengthFit"/> did: every shortened span and every span it could not shorten, and the overrun.</summary>
public sealed record UnitFitReport(double EditedSec, double FittedSec, double OverrunSec, IReadOnlyList<UnitFitSpan> Spans)
{
    /// <summary>The overrun the rule allowed for this target (<see cref="UnitLengthFit.OverrunCapSec"/>).</summary>
    public double OverrunCapSec { get; init; }

    /// <summary>How far the program ends short of the target (0 when it reaches it): the fit could not use a unit boundary closer to it.</summary>
    public double UnderrunSec { get; init; }

    /// <summary>Editor keeps that had footage before the fit and have none after, each with the reason.</summary>
    public IReadOnlyList<KeepWithoutFootage> KeepsWithoutFootage { get; init; } = [];

    /// <summary>The footage the editor gave each OUTPUT span (a merged span split at its keeps has one entry per keep).</summary>
    public IReadOnlyList<double> FootageBeforeSec { get; init; } = [];

    public JsonObject ToNode()
    {
        var spans = new JsonArray();
        foreach (UnitFitSpan s in Spans)
            spans.Add(new JsonObject
            {
                ["index"] = s.Index,
                ["originIds"] = new JsonArray(s.OriginIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
                ["editedSec"] = Math.Round(s.EditedSec, 3),
                ["fittedSec"] = Math.Round(s.FittedSec, 3),
                ["reason"] = s.Reason
            });
        return new JsonObject
        {
            ["editedSec"] = Math.Round(EditedSec, 3),
            ["fittedSec"] = Math.Round(FittedSec, 3),
            ["overrunSec"] = Math.Round(OverrunSec, 3),
            ["overrunCapSec"] = Math.Round(OverrunCapSec, 3),
            ["underrunSec"] = Math.Round(UnderrunSec, 3),
            ["keepsWithoutFootage"] = new JsonArray(KeepsWithoutFootage
                .Select(k => (JsonNode?)new JsonObject { ["originId"] = k.OriginId, ["reason"] = k.Reason }).ToArray()),
            ["spans"] = spans
        };
    }
}

/// <summary>
/// The target-length fit at speech-unit boundaries. <see cref="TargetLengthPlanner"/> decides how long each span should be;
/// this moves each shortened end onto the NEARER unit boundary, before or after the planned end. A planned end that falls
/// in silence stays; a source with no units keeps the plain fit (<see cref="NoUnits"/>). The step back never goes under the
/// span's narration floor or <see cref="TargetLengthPlanner.MinSpanSec"/>, and never past the editor's own end going forward.
/// <para>The overrun rule: the whole program may pass the target by at most <see cref="OverrunCapSec"/>. Over it, spans that
/// ran forward go back to their previous boundary (<see cref="MovedBackOverrunCap"/>), least footage lost first; a span that
/// has no earlier allowed boundary keeps its end and is named: <see cref="OverCapFloor"/> (a floor or the minimum span rules
/// out the earlier boundaries) or <see cref="OverCapSingleUnit"/> (the span is one unit, nothing earlier exists). Under the
/// target, spans that stepped back are extended to their next boundary, least extra first, while the cap holds, so the
/// length need is spread over spans before one is over-trimmed; what is left is reported as <c>underrunSec</c>.
/// An over-cap merged span is split at its keeps and trimmed longest keep first by sentence ends, falling back to clause ends
/// when sentence ends cannot meet the cap; the closing keep keeps its end and loses only whole sentences from its start, never below the span's narration floor.
/// Nothing is dropped here. Pure and deterministic.</para>
/// </summary>
public static class UnitLengthFit
{
    public const string TrimmedAtUnit = "trimmed_at_unit_end";
    public const string ExtendedToUnit = "extended_to_unit_end_over_target";
    public const string KeptNoBoundary = "kept_whole_no_unit_boundary";
    public const string TrimmedInSilence = "trimmed_in_silence";
    public const string NoUnits = "no_units";
    public const string MovedBackOverrunCap = "moved_back_overrun_cap";
    public const string OverCapFloor = "over_cap_floor";
    public const string OverCapSingleUnit = "over_cap_single_unit";
    public const string TrimmedByFit = "trimmed_by_fit";
    public const string OverCapKeepBoundary = "over_cap_keep_boundary";
    public const string OverCapNearerThanStepBack = "over_cap_nearer_than_step_back";
    public const string KeptKeepBoundary = "kept_keep_boundary";
    public const string TrimmedInsideMergedSpan = "trimmed_inside_merged_span";
    public const string OverCapKeepMinimum = "over_cap_keep_minimum";
    public const string FilledToTarget = "extended_to_unit_end_fill_target";
    public const string EndedOnUnit = "ended_on_unit_end";

    /// <summary>The overrun rule: the whole program may pass the target by at most this many seconds...</summary>
    public const double MaxOverrunSec = 2.0;

    /// <summary>...or by this fraction of the target, whichever is smaller.</summary>
    public const double MaxOverrunFraction = 0.10;

    /// <summary>How far past <paramref name="targetSec"/> the fit may run to finish a unit.</summary>
    public static double OverrunCapSec(double targetSec) => Math.Min(MaxOverrunSec, MaxOverrunFraction * Math.Max(0, targetSec));

    private sealed class Pick
    {
        public double End;
        public double Planned;
        public string Reason = string.Empty;
        public double? Back;
        public double? Fwd;
        public bool AnyEarlier;
        public bool Changed;
        public bool KeepBound;
    }

    public static (List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Spans, UnitFitReport Report) Plan(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource,
        IReadOnlyList<double>? floors,
        double targetSec,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)>? keepRanges = null)
    {
        const double eps = 1e-3;
        List<double> before = spans.Select(sp => sp.End - sp.Start).ToList();
        List<double> fitted = TargetLengthPlanner.Plan(before, floors, targetSec);
        double cap = OverrunCapSec(targetSec);
        double hi = targetSec + cap;
        var picks = new Pick[spans.Count];
        for (int i = 0; i < spans.Count; i++)
        {
            var sp = spans[i];
            double planned = sp.Start + fitted[i];
            var pick = new Pick { End = planned, Planned = planned };
            picks[i] = pick;
            if (before[i] - fitted[i] <= eps)
            {
                pick.End = sp.End;
                pick.Planned = sp.End;
                continue;
            }

            pick.Changed = true;

            // An editor keep must never end with no footage because of the fit: the end stays at least MinSpanSec
            // (or the keep's own length, if shorter) past the start of the span's last keep.
            double keepMinEnd = 0;
            if (keepRanges is not null)
                foreach (string id in sp.OriginIds)
                    if (keepRanges.TryGetValue(id, out var kr) && kr.SourceIndex == sp.SourceIndex)
                        keepMinEnd = Math.Max(keepMinEnd, Math.Min(kr.Start + TargetLengthPlanner.MinSpanSec, kr.End));
            keepMinEnd = Math.Min(keepMinEnd, sp.End);
            if (keepMinEnd > planned + eps)
            {
                planned = keepMinEnd;
                pick.End = planned;
                pick.Planned = planned;
                pick.KeepBound = true;
                pick.Reason = KeptKeepBoundary;
            }

            if (!unitsBySource.TryGetValue(sp.SourceIndex, out IReadOnlyList<SpeechUnit>? units) || units.Count == 0)
            {
                if (!pick.KeepBound) pick.Reason = NoUnits;
                continue;
            }

            SpeechUnit? inside = null;
            foreach (SpeechUnit u in units)
                if (u.StartSec + eps < planned && planned < u.EndSec - eps) { inside = u; break; }
            if (inside is not { } hit)
            {
                if (!pick.KeepBound) pick.Reason = TrimmedInSilence;
                continue;
            }

            double floor = floors is not null && i < floors.Count ? Math.Max(0, floors[i]) : 0;
            double minLen = Math.Min(before[i], Math.Max(Math.Max(floor, TargetLengthPlanner.MinSpanSec), keepMinEnd - sp.Start));
            double? back = null;
            foreach (SpeechUnit u in units)
            {
                if (u.EndSec <= planned + eps && u.EndSec > sp.Start + eps)
                {
                    pick.AnyEarlier = true;
                    if (u.EndSec - sp.Start >= minLen - eps) back = u.EndSec;
                }
            }

            pick.Back = back;
            pick.Fwd = hit.EndSec <= sp.End + eps ? hit.EndSec : null;
            if (back is double b && pick.Fwd is double f)
            {
                bool nearerBack = planned - b <= f - planned + 1e-9;
                pick.End = nearerBack ? b : f;
                pick.Reason = nearerBack ? TrimmedAtUnit : ExtendedToUnit;
            }
            else if (back is double onlyBack)
            {
                pick.End = onlyBack;
                pick.Reason = TrimmedAtUnit;
            }
            else if (pick.Fwd is double onlyFwd)
            {
                pick.End = onlyFwd;
                pick.Reason = ExtendedToUnit;
            }
            else
            {
                pick.End = sp.End;
                pick.Reason = KeptNoBoundary;
            }
        }

        double Total() => picks.Select((p, i) => p.End - spans[i].Start).Sum();

        // Over the cap: spans that ran forward (or stayed whole) go back to their earlier boundary, the least footage lost first.
        while (targetSec > 0 && Total() > hi + eps)
        {
            int best = -1;
            double now = Total();
            for (int i = 0; i < picks.Length; i++)
                // A step back must bring the program closer to the target: never trade a small overrun for a bigger underrun.
                if (picks[i].Changed && picks[i].Back is double b && picks[i].End > b + eps
                    && Math.Abs(now - (picks[i].End - b) - targetSec) < Math.Abs(now - targetSec) - eps
                    && (best < 0 || picks[i].Planned - b < picks[best].Planned - picks[best].Back!.Value))
                    best = i;
            if (best < 0) break;
            picks[best].End = picks[best].Back!.Value;
            picks[best].Reason = MovedBackOverrunCap;
        }

        // Under the target: spans that stepped back are extended to their next boundary, the least extra first, while the cap holds.
        while (targetSec > 0 && Total() < targetSec - eps)
        {
            int best = -1;
            double bestExtra = double.MaxValue;
            double total = Total();
            for (int i = 0; i < picks.Length; i++)
            {
                if (!picks[i].Changed || picks[i].Fwd is not double f || f <= picks[i].End + eps) continue;
                double extra = f - picks[i].End;
                if (total + extra <= hi + eps && extra < bestExtra) { best = i; bestExtra = extra; }
            }

            if (best < 0) break;
            picks[best].End = picks[best].Fwd!.Value;
            picks[best].Reason = ExtendedToUnit;
        }

        FillToTarget(spans, picks, unitsBySource, targetSec, hi, eps, spans.Count);

        if (CompleteLastEnd(spans, picks, unitsBySource, floors, before, targetSec, hi, eps, keepRanges))
            FillToTarget(spans, picks, unitsBySource, targetSec, hi, eps, spans.Count - 1);

        PromoteToSentenceEnds(spans, picks, unitsBySource, targetSec, hi, eps);

        // Still over the cap because a merged span's last keep blocks the step back: split the span at its keep boundaries and
        // trim each keep's own tail to an earlier unit end, last keep first, until the cap holds. A keep keeps at least
        // MinSpanSec (and the span keeps its narration floor); a keep is never dropped or reordered.
        double cur = Total();
        var pieces = new List<(double Start, double End, double Footage, IReadOnlyList<string> Ids)>?[spans.Count];
        var keepTrimmed = new List<(int Span, IReadOnlyList<string> Ids, double Footage, double Length)>();
        var keepMinimum = new HashSet<int>();
        var built = new Dictionary<int, (List<(double Start, double End, double Footage, IReadOnlyList<string> Ids)> List, IReadOnlyList<SpeechUnit> Units, double Floor)>();
        if (keepRanges is not null && targetSec > 0 && cur > hi + eps)
        {
            for (int i = spans.Count - 1; i >= 0; i--)
            {
                var sp = spans[i];
                Pick p = picks[i];
                if (!unitsBySource.TryGetValue(sp.SourceIndex, out IReadOnlyList<SpeechUnit>? units)) continue;
                var keeps = sp.OriginIds.Distinct(StringComparer.Ordinal)
                    .Where(id => keepRanges.TryGetValue(id, out var kr) && kr.SourceIndex == sp.SourceIndex)
                    .Select(id => (Id: id, Start: Math.Max(keepRanges![id].Start, sp.Start)))
                    .Where(k => k.Start < p.End - eps).OrderBy(k => k.Start).ToList();
                // A keep that starts less than MinSpanSec after the previous one (overlapping keeps coalesced into this span, or two
                // starting together) would make a piece under the minimum, or a zero-length one: it shares the previous keep's piece.
                var owners = new List<(string Id, double Start)>();
                foreach (var k in keeps)
                    if (owners.Count == 0 || k.Start - owners[^1].Start >= TargetLengthPlanner.MinSpanSec - eps) owners.Add(k);
                if (owners.Count < 2) continue;

                double floor = floors is not null && i < floors.Count ? Math.Max(0, floors[i]) : 0;
                // Every origin id of the span goes to a piece, in list order: an owner to its own piece, any other (a folded keep, or one
                // with no range on this source) to the piece that contains its start, else the first piece. The manifest then keeps every
                // keep's rationale and the first piece's first id stays the span's first id.
                var idsOf = new List<string>[owners.Count];
                for (int j = 0; j < owners.Count; j++) idsOf[j] = [];
                foreach (string id in sp.OriginIds)
                {
                    int target = owners.FindIndex(o => o.Id == id);
                    if (target < 0)
                    {
                        target = 0;
                        if (keepRanges.TryGetValue(id, out var kr) && kr.SourceIndex == sp.SourceIndex)
                            for (int j = owners.Count - 1; j >= 0; j--)
                                if (kr.Start >= owners[j].Start - eps) { target = j; break; }
                    }

                    idsOf[target].Add(id);
                }

                var list = new List<(double Start, double End, double Footage, IReadOnlyList<string> Ids)>();
                for (int j = 0; j < owners.Count; j++)
                {
                    double ps = j == 0 ? sp.Start : owners[j].Start;
                    double pe = Math.Min(j == owners.Count - 1 ? p.End : owners[j + 1].Start, sp.End);
                    double footage = (j == owners.Count - 1 ? sp.End : owners[j + 1].Start) - ps;
                    list.Add((ps, pe, footage, idsOf[j].Count > 0 ? idsOf[j] : new List<string> { owners[j].Id }));
                }

                built[i] = (list, units, floor);
            }

            var originalEnds = built.ToDictionary(kv => kv.Key, kv => kv.Value.List.Select(x => (x.Start, x.End)).ToList());
            int closingSpan = spans.Count - 1;
            foreach (bool sentencesOnly in new[] { true, false })
            {
                while (cur > hi + eps)
                {
                    int bestSpan = -1, bestPiece = -1;
                    double bestLength = 0, bestEnd = 0;
                    foreach (var (i, entry) in built)
                    {
                        double spanLen = entry.List.Sum(x => x.End - x.Start);
                        for (int j = 0; j < entry.List.Count; j++)
                        {
                            if (i == closingSpan && j == entry.List.Count - 1) continue;
                            var piece = entry.List[j];
                            double length = piece.End - piece.Start;
                            if (length <= bestLength + eps) continue;
                            double end = EarlierPieceEnd(entry.Units, piece.Start, piece.End, spanLen, entry.Floor, eps, sentencesOnly);
                            if (double.IsNaN(end)) continue;
                            bestLength = length;
                            bestSpan = i;
                            bestPiece = j;
                            bestEnd = end;
                        }
                    }

                    if (bestSpan < 0) break;
                    var chosenPiece = built[bestSpan].List[bestPiece];
                    cur -= chosenPiece.End - bestEnd;
                    built[bestSpan].List[bestPiece] = (chosenPiece.Start, bestEnd, chosenPiece.Footage, chosenPiece.Ids);
                }
            }

            foreach (var (i, entry) in built)
                for (int j = 1; j < entry.List.Count; j++)
                {
                    var piece = entry.List[j];
                    var ordered = entry.Units.OrderBy(u => u.StartSec).ToList();
                    int at = ordered.FindIndex(u => u.StartSec + eps < piece.Start && piece.Start < u.EndSec - eps && u.StartSec >= entry.List[j - 1].End - eps);
                    if (at < 0) continue;
                    int first = at;
                    while (first > 0 && ordered[first - 1].EndKind != SentenceUnitKind.Sentence && ordered[first - 1].StartSec >= entry.List[j - 1].End - eps) first--;
                    cur += piece.Start - ordered[first].StartSec;
                    entry.List[j] = (ordered[first].StartSec, piece.End, piece.Footage, piece.Ids);
                }

            if (built.TryGetValue(closingSpan, out var closing) && closing.List.Count > 0)
            {
                int last = closing.List.Count - 1;
                foreach (bool sentencesOnly in new[] { true, false })
                    while (cur > hi + eps)
                    {
                        var piece = closing.List[last];
                        var starts = closing.Units.Where(u => u.StartSec > piece.Start + eps && piece.End - u.StartSec >= TargetLengthPlanner.MinSpanSec - eps
                            && closing.List.Sum(x => x.End - x.Start) - (u.StartSec - piece.Start) >= closing.Floor - eps
                            && (!sentencesOnly || closing.Units.Any(v => v.EndKind == SentenceUnitKind.Sentence && v.EndSec <= u.StartSec + eps && v.EndSec > piece.Start + eps))).OrderBy(u => u.StartSec).ToList();
                        if (starts.Count == 0) break;
                        cur -= starts[0].StartSec - piece.Start;
                        closing.List[last] = (starts[0].StartSec, piece.End, piece.Footage, piece.Ids);
                    }
            }

            foreach (var (i, entry) in built)
            {
                bool trimmedAny = false;
                for (int j = 0; j < entry.List.Count; j++)
                {
                    var piece = entry.List[j];
                    if (piece.End >= originalEnds[i][j].End - eps && Math.Abs(piece.Start - originalEnds[i][j].Start) < eps) continue;
                    keepTrimmed.Add((i, piece.Ids, piece.Footage, piece.End - piece.Start));
                    trimmedAny = true;
                }

                if (!trimmedAny) continue;
                pieces[i] = entry.List;
                if (cur > hi + eps) keepMinimum.Add(i);
            }
        }

        bool overCap = targetSec > 0 && cur > hi + eps;
        var result = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>(spans.Count);
        var footageBefore = new List<double>(spans.Count);
        var report = new List<UnitFitSpan>();
        for (int i = 0; i < spans.Count; i++)
        {
            var sp = spans[i];
            Pick p = picks[i];
            double end = Math.Min(p.End, sp.End);
            if (pieces[i] is { } split)
            {
                foreach (var piece in split)
                {
                    result.Add((piece.Start, piece.End, sp.SourceIndex, piece.Ids));
                    footageBefore.Add(piece.Footage);
                }

                foreach (var k in keepTrimmed.Where(k => k.Span == i))
                    report.Add(new UnitFitSpan(i, k.Ids, k.Footage, k.Length, TrimmedInsideMergedSpan));
                report.Add(new UnitFitSpan(i, sp.OriginIds, before[i], split.Sum(x => x.End - x.Start), overCap && keepMinimum.Contains(i) ? OverCapKeepMinimum : TrimmedInsideMergedSpan));
                continue;
            }

            result.Add((sp.Start, end, sp.SourceIndex, sp.OriginIds));
            footageBefore.Add(Math.Max(before[i], end - sp.Start));
            if (!p.Changed) continue;
            string reason = p.Reason;
            if (overCap && end > p.Planned + eps && (reason is ExtendedToUnit or KeptNoBoundary))
                reason = p.Back is not null ? OverCapNearerThanStepBack : p.KeepBound ? OverCapKeepBoundary : p.AnyEarlier ? OverCapFloor : OverCapSingleUnit;
            report.Add(new UnitFitSpan(i, sp.OriginIds, before[i], end - sp.Start, reason));
        }

        double total2 = result.Sum(x => x.End - x.Start);
        double overrun = targetSec > 0 ? Math.Max(0, total2 - targetSec) : 0;
        double underrun = targetSec > 0 ? Math.Max(0, targetSec - total2) : 0;
        return (result, new UnitFitReport(before.Sum(), total2, overrun, report) { OverrunCapSec = cap, UnderrunSec = underrun, FootageBeforeSec = footageBefore });
    }

    private static double EarlierPieceEnd(
        IReadOnlyList<SpeechUnit> units, double start, double end, double spanLen, double floor, double eps, bool sentencesOnly)
    {
        double minEnd = start + TargetLengthPlanner.MinSpanSec;
        double best = double.NaN;
        foreach (SpeechUnit u in units)
        {
            if (sentencesOnly && u.EndKind != SentenceUnitKind.Sentence) continue;
            if (u.EndSec < minEnd - eps || u.EndSec >= end - eps || u.EndSec <= start + eps) continue;
            if (spanLen - (end - u.EndSec) < floor - eps) continue;
            if (double.IsNaN(best) || u.EndSec > best) best = u.EndSec;
        }

        if (!double.IsNaN(best)) return best;

        return double.NaN;
    }

    /// <summary>
    /// On a source with sentence ends, a span the fit moved onto a clause end moves on to the next sentence end of its kept
    /// range when the overrun cap allows, so a fitted span does not stop mid-sentence.
    /// </summary>
    private static void PromoteToSentenceEnds(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, Pick[] picks,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource, double targetSec, double hi, double eps)
    {
        if (targetSec <= 0) return;
        for (int i = 0; i < spans.Count; i++)
        {
            if (!picks[i].Changed || !unitsBySource.TryGetValue(spans[i].SourceIndex, out IReadOnlyList<SpeechUnit>? units)) continue;
            if (units.Count(u => u.EndKind == SentenceUnitKind.Sentence) < 2) continue;
            double end = picks[i].End;
            if (units.Any(u => u.StartSec + eps < end && end < u.EndSec - eps)) continue;
            var before = units.Where(u => u.EndSec <= end + eps).OrderByDescending(u => u.EndSec).ToList();
            if (before.Count == 0 || before[0].EndKind == SentenceUnitKind.Sentence) continue;
            var next = units.Where(u => u.EndKind == SentenceUnitKind.Sentence && u.EndSec > end + eps && u.EndSec <= spans[i].End + eps).OrderBy(u => u.EndSec).ToList();
            if (next.Count == 0) continue;
            double total = picks.Select((p, k) => p.End - spans[k].Start).Sum();
            if (total + (next[0].EndSec - end) > hi + eps) continue;
            picks[i].End = next[0].EndSec;
            picks[i].Reason = ExtendedToUnit;
        }
    }

    /// <summary>
    /// Grows a short cut by whole speech units, the last span first: a span may only win back footage up to its own kept end
    /// (never a same-source gap, the tail after its last kept id, a shot never offered or a rejected retake) and never past the
    /// overrun cap. On a source with sentence ends only sentence ends are used. What cannot be filled is reported as underrun.
    /// </summary>
    private static void FillToTarget(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, Pick[] picks,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource, double targetSec, double hi, double eps, int endExclusive)
    {
        if (targetSec <= 0) return;
        var sorted = unitsBySource.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(u => u.EndSec).ToList());
        double Total() => picks.Select((p, i) => p.End - spans[i].Start).Sum();
        while (Total() < targetSec - eps)
        {
            bool grown = false;
            for (int i = endExclusive - 1; i >= 0 && !grown; i--)
            {
                if (!sorted.TryGetValue(spans[i].SourceIndex, out List<SpeechUnit>? units) || units.Count == 0) continue;
                double end = picks[i].End;
                double limit = spans[i].End;
                bool punctuated = units.Count(u => u.EndKind == SentenceUnitKind.Sentence) >= 2;
                var candidates = units.Where(u => u.EndSec > end + eps && (!punctuated || u.EndKind == SentenceUnitKind.Sentence)).ToList();
                if (candidates.Count == 0) continue;
                SpeechUnit next = candidates[0];
                if (next.EndSec > limit + eps) continue;
                double extra = next.EndSec - end;
                if (Total() + extra > hi + eps) continue;
                picks[i].End = next.EndSec;
                picks[i].Planned = Math.Max(picks[i].Planned, next.EndSec);
                picks[i].Changed = true;
                picks[i].Reason = FilledToTarget;
                grown = true;
            }

            if (!grown) break;
        }
    }

    /// <summary>
    /// The program must not end inside a unit. The last span completes forward to a sentence end, else to the unit end, when both
    /// stay inside its kept range and the cap. Otherwise it steps back to the previous sentence end (a sentence end within the
    /// overrun cap, 2 s at most), then to a clause end within the same reach, keeping the span's minimum and every keep's footage.
    /// Beyond that reach the end stays. Returns true when it stepped back to a sentence end, so earlier spans can be filled.
    /// </summary>
    private static bool CompleteLastEnd(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans, Pick[] picks,
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> unitsBySource, IReadOnlyList<double>? floors, List<double> before,
        double targetSec, double hi, double eps, IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)>? keepRanges)
    {
        int i = spans.Count - 1;
        if (i < 0 || targetSec <= 0) return false;
        if (!unitsBySource.TryGetValue(spans[i].SourceIndex, out IReadOnlyList<SpeechUnit>? units) || units.Count == 0) return false;
        double end = picks[i].End;
        double total = picks.Select((p, k) => p.End - spans[k].Start).Sum();
        double limit = spans[i].End;
        var insideUnits = units.Where(u => u.StartSec + eps < end && end < u.EndSec - eps).ToList();
        var earlier = units.Where(u => u.EndSec <= end + eps).OrderBy(u => u.EndSec).ToList();
        bool endsOnSentence = insideUnits.Count == 0 && (earlier.Count == 0 || earlier[^1].EndKind == SentenceUnitKind.Sentence)
            || insideUnits.Count == 0 && !units.Any(u => u.EndSec > end + eps);
        if (endsOnSentence) return false;

        var nextSentences = units.Where(u => u.EndKind == SentenceUnitKind.Sentence && u.EndSec > end + eps).OrderBy(u => u.EndSec).ToList();
        if (nextSentences.Count > 0 && nextSentences[0].EndSec <= limit + eps && total + (nextSentences[0].EndSec - end) <= hi + eps)
        {
            picks[i].End = nextSentences[0].EndSec;
            picks[i].Changed = true;
            picks[i].Reason = EndedOnUnit;
            return false;
        }

        double floorSec = floors is not null && i < floors.Count ? Math.Max(0, floors[i]) : 0;
        double keepMinEnd = 0;
        if (keepRanges is not null)
            foreach (string id in spans[i].OriginIds)
                if (keepRanges.TryGetValue(id, out var kr) && kr.SourceIndex == spans[i].SourceIndex)
                    keepMinEnd = Math.Max(keepMinEnd, Math.Min(kr.Start + TargetLengthPlanner.MinSpanSec, kr.End));
        double minimum = Math.Min(before[i], Math.Max(Math.Max(floorSec, TargetLengthPlanner.MinSpanSec), keepMinEnd - spans[i].Start));
        double reach = OverrunCapSec(targetSec);
        var earlierSentences = units.Where(u => u.EndKind == SentenceUnitKind.Sentence && u.EndSec <= end + eps && end - u.EndSec <= reach + eps && u.EndSec > spans[i].Start + eps
            && u.EndSec - spans[i].Start >= minimum - eps).OrderByDescending(u => u.EndSec).ToList();
        if (earlierSentences.Count > 0)
        {
            picks[i].End = earlierSentences[0].EndSec;
            picks[i].Changed = true;
            picks[i].Reason = EndedOnUnit;
            return true;
        }

        if (insideUnits.Count == 0) return false;
        SpeechUnit inside = insideUnits[0];
        if (inside.EndSec <= limit + eps && total + (inside.EndSec - end) <= hi + eps)
        {
            picks[i].End = inside.EndSec;
            picks[i].Changed = true;
            picks[i].Reason = EndedOnUnit;
            return false;
        }

        double floor = floors is not null && i < floors.Count ? Math.Max(0, floors[i]) : 0;
        double minLen = minimum;
        double? back = units.Where(u => u.EndSec <= end + eps && end - u.EndSec <= reach + eps && u.EndSec > spans[i].Start + eps && u.EndSec - spans[i].Start >= minLen - eps)
            .Select(u => (double?)u.EndSec).OrderByDescending(x => x).FirstOrDefault();
        if (back is double b)
        {
            picks[i].End = b;
            picks[i].Changed = true;
            picks[i].Reason = EndedOnUnit;
        }

        return false;
    }

    /// <summary>
    /// Editor keeps (origin ids) that overlapped some span before the fit and overlap none after it, each named with its reason.
    /// <paramref name="keepRanges"/> maps an origin id to its source range.
    /// </summary>
    public static IReadOnlyList<KeepWithoutFootage> KeepsWithoutFootage(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> beforeSpans,
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> afterSpans,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> keepRanges)
    {
        var lost = new List<KeepWithoutFootage>();
        foreach (string id in beforeSpans.SelectMany(sp => sp.OriginIds).Distinct(StringComparer.Ordinal))
        {
            if (!keepRanges.TryGetValue(id, out var range)) continue;
            bool Overlaps((double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) sp) =>
                sp.SourceIndex == range.SourceIndex && sp.Start < range.End - 1e-3 && sp.End > range.Start + 1e-3;
            if (beforeSpans.Any(Overlaps) && !afterSpans.Any(Overlaps))
                lost.Add(new KeepWithoutFootage(id, TrimmedByFit));
        }

        return lost;
    }
}
