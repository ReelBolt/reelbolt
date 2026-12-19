namespace ReelBolt.Shared.Analysis;

internal static class CutPointTerms
{
    public const string Pause = "pause";
    public const string Silence = "silence";
    public const string Gap = "gap";
    public const string Sentence = "sentence";
    public const string Phrase = "phrase";
    public const string Boundary = "boundary";
    public const string Beat = "beat";
    public const string Movement = "movement";
    public const string SpeechEdge = "speechEdge";
    public const string Aligned = "aligned";

    public static double WeightOf(string term) => term switch
    {
        Pause => CutPointWeights.PauseWeight,
        Silence => CutPointWeights.SilenceWeight,
        Gap => CutPointWeights.GapWeight,
        Sentence => CutPointWeights.SentenceWeight,
        Phrase => CutPointWeights.PhraseWeight,
        Boundary => CutPointWeights.BoundaryWeight,
        Beat => CutPointWeights.BeatWeight,
        SpeechEdge => CutPointWeights.SpeechEdgeWeight,
        Aligned => CutPointWeights.AlignedWeight,
        _ => CutPointWeights.MovementWeight,
    };

    public static bool IsRecogniser(string term) => term is Gap or Sentence or Phrase;
}

internal sealed class EvidencePoint
{
    public double Time { get; set; }

    public int Priority { get; set; }

    public List<(double Time, int Priority)> Members { get; } = [];

    public Dictionary<string, double> Terms { get; } = [];

    public List<string> Anchors { get; } = [];

    public bool Audio { get; set; }

    public bool Picture { get; set; }

    public double? BoundaryTime { get; set; }

    public double? WindowStart { get; set; }

    public double? WindowEnd { get; set; }

    public void Widen(double start, double end)
    {
        WindowStart = WindowStart is { } a ? Math.Min(a, start) : start;
        WindowEnd = WindowEnd is { } b ? Math.Max(b, end) : end;
    }

    public double? GapMs { get; set; }

    public double? DipDb { get; set; }

    public double? WidthMs { get; set; }

    public double? SilenceMs { get; set; }

    public double? BeatOffsetMs { get; set; }

    public double? DisagreementMs { get; set; }

    public bool? SentenceEnd { get; set; }

    public bool? PhraseEnd { get; set; }

    public bool? ShotBoundary { get; set; }

    public bool? DownBeat { get; set; }

    public bool? AfterMovement { get; set; }

    public bool? SpeechStart { get; set; }

    public bool? SpeechEnd { get; set; }

    public string? TransitionType { get; set; }

    public string? Agreement { get; set; }

    public EvidencePoint Copy()
    {
        EvidencePoint copy = new() { Time = Time, Priority = Priority };
        copy.Absorb(this);
        copy.Members.Clear();
        copy.Members.Add((Time, Priority));
        copy.Members.AddRange(Members.Where(m => m != (Time, Priority)));
        return copy;
    }

    public void Add(string term, double evidence)
    {
        double safe = double.IsFinite(evidence) ? evidence : 0;
        Terms[term] = Terms.TryGetValue(term, out double have) ? Math.Max(have, safe) : safe;
    }

    public void Absorb(EvidencePoint other)
    {
        Members.AddRange(other.Members.Count == 0 ? [(other.Time, other.Priority)] : other.Members);
        foreach ((string term, double e) in other.Terms)
        {
            Add(term, e);
        }

        foreach (string anchor in other.Anchors.Where(a => !Anchors.Contains(a)))
        {
            Anchors.Add(anchor);
        }

        if (other.WindowStart is { } ws && other.WindowEnd is { } we)
        {
            Widen(ws, we);
        }

        BoundaryTime ??= other.BoundaryTime;
        Audio |= other.Audio;
        Picture |= other.Picture;
        GapMs ??= other.GapMs;
        DipDb ??= other.DipDb;
        WidthMs ??= other.WidthMs;
        SilenceMs ??= other.SilenceMs;
        BeatOffsetMs ??= other.BeatOffsetMs;
        DisagreementMs ??= other.DisagreementMs;
        SentenceEnd ??= other.SentenceEnd;
        PhraseEnd ??= other.PhraseEnd;
        ShotBoundary ??= other.ShotBoundary;
        DownBeat ??= other.DownBeat;
        AfterMovement ??= other.AfterMovement;
        SpeechStart ??= other.SpeechStart;
        SpeechEnd ??= other.SpeechEnd;
        TransitionType ??= other.TransitionType;
        Agreement ??= other.Agreement;
    }
}

internal static class CutPointEvidence
{
    private const int PausePriority = 6;
    private const int SilencePriority = 5;
    private const int BoundaryPriority = 4;
    private const int MovementPriority = 3;
    private const int GapPriority = 2;
    private const int BeatPriority = 1;

    private sealed record Pair(CutPointWord Word, CutPointWord? Next, double EdgeEnd, double EdgeStart, double? GapMs, bool Sentence, bool Phrase)
    {
        public double Mid => (EdgeEnd + EdgeStart) / 2;

        public double DistanceTo(double t) => t < EdgeEnd ? EdgeEnd - t : t > EdgeStart ? t - EdgeStart : 0;
    }

    public static List<(double Start, double End)> OpenWindows(IReadOnlyList<CutPointWord>? words, double duration)
    {
        List<(double Start, double End)> windows = [];
        if (words is null || words.Count == 0)
        {
            return windows;
        }

        double first = words[0].StartSec;
        double last = words.Max(w => Math.Max(w.StartSec, w.EndSec));
        if (first * 1000 >= CutPointWeights.MinGapMs)
        {
            windows.Add((0, first));
        }

        if (duration > last && (duration - last) * 1000 >= CutPointWeights.MinGapMs)
        {
            windows.Add((last, duration));
        }

        return windows;
    }

    public static string Anchor(string kind, string local) => $"{kind}:{local}";

    public static List<EvidencePoint> Speech(CutPointInputs inputs, AcousticMap? map, IReadOnlyList<CutPointWord>? words, IReadOnlyList<RawRange> wordRanges)
    {
        List<EvidencePoint> points = [];
        List<Pair> pairs = words is null ? [] : BuildPairs(words, inputs.Gaps);
        Dictionary<Pair, List<(AcousticDip Dip, EvidencePoint Point)>> assigned = [];
        if (map is not null)
        {
            foreach (AcousticDip dip in map.Dips)
            {
                EvidencePoint point = new() { Time = dip.TimeSec, Priority = PausePriority, Audio = true, Picture = true, DipDb = dip.DipDb, WidthMs = dip.WidthMs, WindowStart = dip.StartSec, WindowEnd = dip.EndSec };
                point.Add(CutPointTerms.Pause, CutPointWeights.PauseEvidence(dip.WidthMs, dip.DipDb));
                points.Add(point);
                if (words is not null)
                {
                    if (NearestPair(pairs, dip.TimeSec) is { } pair)
                    {
                        if (!assigned.TryGetValue(pair, out List<(AcousticDip, EvidencePoint)>? list))
                        {
                            assigned[pair] = list = [];
                        }

                        list.Add((dip, point));
                    }
                }
            }
        }

        foreach (Pair pair in pairs)
        {
            if (assigned.TryGetValue(pair, out List<(AcousticDip Dip, EvidencePoint Point)>? dips))
            {
                (AcousticDip dip, EvidencePoint point) = dips
                    .OrderByDescending(d => CutPointWeights.PauseEvidence(d.Dip.WidthMs, d.Dip.DipDb))
                    .ThenBy(d => Math.Abs(d.Dip.TimeSec - pair.Mid))
                    .First();
                Attach(point, pair, dip.TimeSec, true);
                double from = Math.Max(pair.EdgeEnd, dip.StartSec);
                double to = Math.Min(pair.EdgeStart, dip.EndSec);
                if (to > from)
                {
                    point.WindowStart = from;
                    point.WindowEnd = to;
                }
            }
            else if (pair.Next is not null && pair.GapMs is >= CutPointWeights.MinGapMs)
            {
                EvidencePoint point = new() { Time = pair.Mid, Priority = GapPriority, Audio = true, Picture = true, Agreement = CutPointFormat.RecogniserOnly };
                Attach(point, pair, pair.Mid, false);
                point.WindowStart = pair.EdgeEnd;
                point.WindowEnd = pair.EdgeStart;
                points.Add(point);
            }
        }

        if (words is not null)
        {
            AddSpeechEdges(points, words, wordRanges, inputs.DurationSec);
        }

        return points;
    }

    private static void AddSpeechEdges(List<EvidencePoint> points, IReadOnlyList<CutPointWord> words, IReadOnlyList<RawRange> wordRanges, double duration)
    {
        for (int i = 0; i < words.Count; i++)
        {
            CutPointWord w = words[i];
            double previousEnd = i == 0 ? 0 : Math.Max(words[i - 1].StartSec, words[i - 1].EndSec);
            if (w.StartSec - previousEnd >= CutPointWeights.LongStretchSec)
            {
                RawRange? range = wordRanges.FirstOrDefault(r => r.StartSec <= (w.StartSec + w.EndSec) / 2 && r.EndSec >= (w.StartSec + w.EndSec) / 2);
                double at = (range is not null && Math.Abs(range.StartSec - w.StartSec) <= CutPointWeights.MaxWidenSec ? Math.Min(range.StartSec, w.StartSec) : w.StartSec) - CutPointWeights.SpeechEdgeLeadSec;
                points.Add(SpeechEdgePoint(at, true, w.Id, w.StartSec - CutPointWeights.SpeechEdgeLeadSec));
            }

            double end = Math.Max(w.StartSec, w.EndSec);
            double nextStart = i + 1 < words.Count ? words[i + 1].StartSec : duration;
            if (nextStart - end >= CutPointWeights.LongStretchSec)
            {
                RawRange? range = wordRanges.FirstOrDefault(r => r.StartSec <= (w.StartSec + w.EndSec) / 2 && r.EndSec >= (w.StartSec + w.EndSec) / 2);
                double at = (range is not null && Math.Abs(range.EndSec - end) <= CutPointWeights.MaxWidenSec ? Math.Max(range.EndSec, end) : end) + CutPointWeights.SpeechEdgeLeadSec;
                points.Add(SpeechEdgePoint(at, false, w.Id, end + CutPointWeights.SpeechEdgeLeadSec));
            }
        }
    }

    private static EvidencePoint SpeechEdgePoint(double at, bool start, string wordId, double recogniserAt)
    {
        EvidencePoint p = new() { Time = at, Priority = PausePriority, Audio = true, Picture = true, SpeechStart = start ? true : null, SpeechEnd = start ? null : true };
        p.Add(CutPointTerms.SpeechEdge, 1.0);
        p.Members.Add((at, PausePriority));
        p.Members.Add((recogniserAt, PausePriority));
        p.Anchors.Add(Anchor("word", wordId));
        return p;
    }

    public static void Silences(CutPointInputs inputs, List<EvidencePoint> points)
    {
        if (inputs.Silences is null)
        {
            return;
        }

        foreach (CutPointSpan silence in inputs.Silences.Where(s => s.EndSec > s.StartSec))
        {
            double seconds = silence.EndSec - silence.StartSec;
            string anchor = Anchor("silence", silence.Id);
            List<EvidencePoint> inside = points.Where(p => p.Priority == PausePriority && p.Time >= silence.StartSec - 0.02 && p.Time <= silence.EndSec + 0.02).ToList();
            if (inside.Count == 0)
            {
                inside = [new EvidencePoint { Time = (silence.StartSec + silence.EndSec) / 2, Priority = SilencePriority, Audio = true, Picture = true }];
                points.Add(inside[0]);
            }

            foreach (EvidencePoint p in inside)
            {
                p.Add(CutPointTerms.Silence, CutPointWeights.SilenceEvidence(seconds));
                p.SilenceMs = Math.Round(seconds * 1000);
                p.Anchors.Add(anchor);
            }
        }
    }

    public static void Boundaries(CutPointInputs inputs, List<EvidencePoint> points)
    {
        if (inputs.Transitions is not null)
        {
            foreach (CutPointBoundary b in inputs.Transitions.Where(t => double.IsFinite(t.StartSec) && double.IsFinite(t.EndSec)))
            {
                double confidence = Math.Clamp(b.Confidence, 0, 1);
                if (b.Type == CutPointTransitionTypes.Cut)
                {
                    points.Add(BoundaryPoint(inputs, b.EndSec, confidence, b.Type));
                }
                else
                {
                    foreach (double t in new[] { b.StartSec, b.EndSec })
                    {
                        points.Add(BoundaryPoint(inputs, t, confidence * CutPointWeights.GradualEndFactor, b.Type));
                    }
                }
            }
        }

        if (inputs.Shots is not null)
        {
            foreach (CutPointSpan shot in inputs.Shots.OrderBy(s => s.StartSec).Skip(1))
            {
                points.Add(BoundaryPoint(inputs, shot.StartSec, CutPointWeights.UntypedBoundary, null));
            }
        }

        points.RemoveAll(p => p.ShotBoundary == true && (p.Time <= CutPointWeights.InteriorToleranceSec || p.Time >= inputs.DurationSec - CutPointWeights.InteriorToleranceSec));
    }

    public static void Movement(CutPointInputs inputs, List<EvidencePoint> points)
    {
        List<double> ends = [];
        if (inputs.Events is not null)
        {
            ends.AddRange(inputs.Events
                .Where(e => e.Type is CutPointEventTypes.MoveStop or CutPointEventTypes.CameraMoveStop)
                .Select(e => e.TimeSec));
        }

        if (inputs.Motion is not null)
        {
            List<CutPointMotion> ordered = inputs.Motion.OrderBy(m => m.StartSec).ToList();
            foreach (RawRange run in CutPointNoCutBuilder.MergeSame(CutPointNoCutBuilder.HighMotion(ordered)))
            {
                if (run.EndSec < inputs.DurationSec - CutPointWeights.InteriorToleranceSec)
                {
                    ends.Add(run.EndSec);
                }
            }
        }

        foreach (double t in ends.Where(t => t > CutPointWeights.InteriorToleranceSec && t < inputs.DurationSec - CutPointWeights.InteriorToleranceSec))
        {
            EvidencePoint p = new() { Time = t, Priority = MovementPriority, Picture = true, AfterMovement = true };
            p.Add(CutPointTerms.Movement, 1.0);
            points.Add(p);
        }
    }

    public static void Beats(CutPointInputs inputs, List<EvidencePoint> clusters, Func<double, bool> placeable)
    {
        CutPointBeats? beats = inputs.Beats;
        if (beats is null || !beats.Steady || beats.TimesSec.Count == 0)
        {
            return;
        }

        double[] times = beats.TimesSec.ToArray();
        double confidence = Math.Clamp(beats.Confidence, 0, 1);
        double tolerance = CutPointWeights.BeatToleranceMs / 1000.0;
        HashSet<int> used = [];
        foreach (EvidencePoint c in clusters)
        {
            (int index, double distance) = c.Members.Count == 0
                ? Nearest(times, c.Time)
                : c.Members.Select(m => Nearest(times, m.Time)).OrderBy(m => m.Distance).First();
            if (distance > tolerance)
            {
                continue;
            }

            Mark(inputs, beats, c, index, times[index] - c.Time, confidence, distance);
            used.Add(index);
        }

        for (int i = 0; i < times.Length; i++)
        {
            if (used.Contains(i) || !IsDownbeat(beats, i) || times[i] <= CutPointWeights.EdgeSec || times[i] >= inputs.DurationSec - CutPointWeights.EdgeSec || !placeable(times[i]))
            {
                continue;
            }

            if (clusters.Any(c => Math.Abs(c.Time - times[i]) <= tolerance))
            {
                continue;
            }

            EvidencePoint p = new() { Time = times[i], Priority = BeatPriority, Audio = true, Picture = true };
            Mark(inputs, beats, p, i, 0, confidence, 0);
            clusters.Add(p);
        }
    }

    public static bool EndsSentence(string text)
    {
        string trimmed = text.TrimEnd().TrimEnd('"', '\'', '”', '’', ')', ']');
        return trimmed.Length > 0 && trimmed[^1] is '.' or '!' or '?' or '…';
    }

    public static bool EndsPhrase(string text)
    {
        string trimmed = text.TrimEnd().TrimEnd('"', '\'', '”', '’', ')', ']');
        return trimmed.Length > 0 && trimmed[^1] is ',' or ';' or ':' or '—' or '–';
    }

    private static void Mark(CutPointInputs inputs, CutPointBeats beats, EvidencePoint p, int index, double offsetSec, double confidence, double distanceSec)
    {
        bool down = IsDownbeat(beats, index);
        double strength = confidence * (1 - (distanceSec * 1000 / CutPointWeights.BeatToleranceMs)) * (down ? 1.0 : CutPointWeights.NonDownbeatFactor);
        p.Add(CutPointTerms.Beat, Math.Clamp(strength, 0, 1));
        p.BeatOffsetMs = Math.Round(offsetSec * 1000);
        p.DownBeat = down ? true : null;
        p.Anchors.Add(Anchor("beat", (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static bool IsDownbeat(CutPointBeats beats, int index) =>
        beats.BeatsPerBar > 0 && ((index - beats.FirstDownbeatIndex) % beats.BeatsPerBar + beats.BeatsPerBar) % beats.BeatsPerBar == 0;

    private static (int Index, double Distance) Nearest(double[] sorted, double t)
    {
        int i = NearestIndex(sorted, t);
        return (i, Math.Abs(sorted[i] - t));
    }

    private static int NearestIndex(double[] sorted, double t)
    {
        int at = Array.BinarySearch(sorted, t);
        if (at >= 0)
        {
            return at;
        }

        int next = ~at;
        if (next == 0)
        {
            return 0;
        }

        if (next >= sorted.Length)
        {
            return sorted.Length - 1;
        }

        return t - sorted[next - 1] <= sorted[next] - t ? next - 1 : next;
    }

    private static EvidencePoint BoundaryPoint(CutPointInputs inputs, double time, double evidence, string? type)
    {
        EvidencePoint p = new() { Time = time, Priority = BoundaryPriority, Picture = true, ShotBoundary = true, TransitionType = type, BoundaryTime = time };
        p.Add(CutPointTerms.Boundary, evidence);
        if (inputs.Shots?.FirstOrDefault(s => Math.Abs(s.StartSec - time) <= 0.05 && s.StartSec > 0) is { } shot)
        {
            p.Anchors.Add(Anchor("shot", shot.Id));
        }

        return p;
    }

    private static List<Pair> BuildPairs(IReadOnlyList<CutPointWord> words, IReadOnlyList<CutPointSpan>? gaps)
    {
        List<Pair> pairs = [];
        for (int i = 0; i < words.Count; i++)
        {
            CutPointWord word = words[i];
            CutPointWord? next = i + 1 < words.Count ? words[i + 1] : null;
            double end = Math.Max(word.StartSec, word.EndSec);
            double start = next is null ? end : Math.Max(end, next.StartSec);
            double? gapMs = null;
            if (next is not null)
            {
                gapMs = gaps is null
                    ? (start - end) * 1000
                    : gaps.Where(g => g.EndSec >= end - 0.05 && g.StartSec <= start + 0.05).Select(g => (g.EndSec - g.StartSec) * 1000).DefaultIfEmpty(0).Max();
            }

            pairs.Add(new Pair(word, next, end, start, gapMs, EndsSentence(word.Text), EndsPhrase(word.Text)));
        }

        return pairs;
    }

    private static Pair? NearestPair(List<Pair> pairs, double t)
    {
        if (pairs.Count == 0)
        {
            return null;
        }

        int low = 0;
        int high = pairs.Count - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (pairs[mid].EdgeEnd <= t + CutPointWeights.ZoneToleranceSec)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        Pair? best = null;
        for (int i = low; i >= Math.Max(0, low - 4); i--)
        {
            Pair p = pairs[i];
            if (p.DistanceTo(t) <= CutPointWeights.ZoneToleranceSec && (best is null || p.DistanceTo(t) < best.DistanceTo(t)))
            {
                best = p;
            }
        }

        return best;
    }

    private static void Attach(EvidencePoint point, Pair pair, double time, bool confirmedByDip)
    {
        if (pair.GapMs is { } gapMs)
        {
            if (gapMs >= CutPointWeights.MinGapMs)
            {
                point.GapMs = Math.Round(gapMs);
                point.Add(CutPointTerms.Gap, CutPointWeights.GapEvidence(gapMs));
            }
        }

        if (pair.Sentence)
        {
            point.SentenceEnd = true;
            point.Add(CutPointTerms.Sentence, 1.0);
        }

        if (pair.Phrase)
        {
            point.PhraseEnd = true;
            point.Add(CutPointTerms.Phrase, 1.0);
        }

        point.Anchors.Add(Anchor("word", pair.Word.Id));
        if (pair.Next is not null)
        {
            point.Anchors.Add(Anchor("word", pair.Next.Id));
        }

        if (confirmedByDip)
        {
            double off = pair.DistanceTo(time) * 1000;
            if (off > CutPointWeights.DisagreeMs)
            {
                point.DisagreementMs = Math.Round(off);
                point.Agreement = CutPointFormat.Disagree;
            }
            else if (pair.GapMs is >= CutPointWeights.MinGapMs)
            {
                point.Agreement = CutPointFormat.Agree;
            }
        }
    }
}
