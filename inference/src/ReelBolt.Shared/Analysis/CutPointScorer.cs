using System.Globalization;

namespace ReelBolt.Shared.Analysis;

/// <summary>
/// Where a cut is clean and where it breaks, from what was measured. Pure: no I/O, no clock. Acoustic evidence is relative to the
/// level around each moment, so a music bed that never goes quiet does not hide a pause between phrases.
/// </summary>
public static class CutPointScorer
{
    public static CutPointResult Score(CutPointInputs inputs)
    {
        double duration = Math.Max(0, inputs.DurationSec);
        AcousticMap? map = inputs.Envelope is null ? null : AcousticMap.Build(inputs.Envelope);
        List<CutPointWord>? words = inputs.Words?
            .Where(w => !string.IsNullOrWhiteSpace(w.Text) && double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec))
            .OrderBy(w => w.StartSec)
            .ToList();

        List<string> builderNotes = [];
        List<RawRange> movement = CutPointNoCutBuilder.Movement(inputs, builderNotes);
        List<RawRange> ranges = CutPointNoCutBuilder.Build(inputs, map, words)
            .Where(r => double.IsFinite(r.StartSec) && double.IsFinite(r.EndSec) && r.EndSec > r.StartSec)
            .ToList();
        List<RawRange> wordRanges = ranges.Where(r => r.Reason == CutPointFormat.ReasonWord).ToList();
        List<EvidencePoint> points = CutPointEvidence.Speech(inputs, map, words, wordRanges);
        List<(double Start, double End)> spoken = (words ?? []).Select(w => (Math.Min(w.StartSec, w.EndSec), Math.Max(w.StartSec, w.EndSec))).ToList();
        CutPointEvidence.Silences(inputs, points);
        CutPointEvidence.Boundaries(inputs, points);
        CutPointEvidence.Movement(inputs, points);
        List<EvidencePoint> clusters = MergeBoundariesIntoPauses(
            Cluster(points.Where(p => double.IsFinite(p.Time) && p.Time >= 0 && (duration <= 0 || p.Time <= duration))),
            CutPointEvidence.OpenWindows(words, duration),
            t => spoken.Any(w => t > w.Start + CutPointWeights.InteriorToleranceSec && t < w.End - CutPointWeights.InteriorToleranceSec));
        Blocks audio = new(ranges.Where(r => r.Scope is CutPointFormat.SideAudio or CutPointFormat.SideBoth));
        Blocks picture = new(ranges.Where(r => r.Scope is CutPointFormat.SidePicture or CutPointFormat.SideBoth));
        Blocks inTransition = new(ranges.Where(r => r.Reason.StartsWith(CutPointFormat.ReasonTransition + ":", StringComparison.Ordinal)));
        int suppressed = 0;
        List<(EvidencePoint Cluster, bool Audio, bool Picture)> placed = [];
        foreach (EvidencePoint c in clusters)
        {
            (double Time, int Priority)[] members = (c.Members.Count == 0 ? [(c.Time, c.Priority)] : c.Members.ToArray())
                .Where(m => m.Time > CutPointWeights.EdgeSec && (duration <= 0 || m.Time < duration - CutPointWeights.EdgeSec))
                .ToArray();
            bool found = false;
            foreach ((double time, _) in members.OrderByDescending(m => m.Priority).ThenBy(m => m.Time))
            {
                bool wantAudio = c.Audio && !audio.Contains(time);
                bool wantPicture = c.Picture && (c.ShotBoundary == true ? !inTransition.Contains(time) : !picture.Contains(time));
                if (wantAudio || wantPicture)
                {
                    c.Time = time;
                    placed.Add((c, wantAudio, wantPicture));
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                suppressed++;
            }
        }

        List<EvidencePoint> beatClusters = placed.Select(p => p.Cluster).ToList();
        int beforeBeats = beatClusters.Count;
        CutPointEvidence.Beats(inputs, beatClusters, t => !audio.Contains(t) || !picture.Contains(t));
        foreach (EvidencePoint added in beatClusters.Skip(beforeBeats))
        {
            placed.Add((added, !audio.Contains(added.Time), !picture.Contains(added.Time)));
        }

        List<CutPointCandidate> scored = [];
        foreach ((EvidencePoint c, bool wantAudio, bool wantPicture) in placed.OrderBy(p => p.Cluster.Time))
        {
            bool insideWord = spoken.Any(w => c.Time > w.Start + CutPointWeights.InteriorToleranceSec && c.Time < w.End - CutPointWeights.InteriorToleranceSec);
            double score = Math.Round(CappedScore(c, insideWord), 2);
            if (score < CutPointWeights.MinEmit && c.ShotBoundary != true)
            {
                continue;
            }

            string sides = wantAudio && wantPicture ? CutPointFormat.SideBoth : wantAudio ? CutPointFormat.SideAudio : CutPointFormat.SidePicture;
            scored.Add(new CutPointCandidate(
                string.Empty,
                Math.Round(c.Time, 3),
                inputs.Fps is > 0 ? (int)Math.Round(c.Time * inputs.Fps.Value) : null,
                score,
                CutPointFormat.GradeOf(score),
                sides,
                ReasonsOf(c, insideWord, c.ShotBoundary == true && !wantAudio && audio.Contains(c.Time), movement.Any(m => c.Time > m.StartSec && c.Time < m.EndSec)),
                c.Anchors.ToList(),
                c.WindowStart is { } ws ? Math.Round(Math.Min(ws, c.Time), 3) : null,
                c.WindowEnd is { } we ? Math.Round(Math.Max(we, c.Time), 3) : null));
        }

        if (scored.Count > CutPointFormat.MaxCandidates)
        {
            scored = scored.OrderByDescending(c => c.Score).ThenBy(c => c.TimeSec).Take(CutPointFormat.MaxCandidates).ToList();
        }

        int n = 0;
        List<CutPointCandidate> candidates = scored
            .OrderBy(c => c.TimeSec)
            .Select(c => c with { Id = "c" + (++n).ToString(CultureInfo.InvariantCulture) })
            .ToList();

        List<RawRange> presented = Presented(ranges, candidates);
        List<CutPointNoCut> noCut = presented
            .Select(r => new CutPointNoCut(Math.Round(r.StartSec, 3), Math.Round(r.EndSec, 3), r.Reason, r.Scope, Math.Round(r.Sure, 2), r.Count))
            .ToList();
        double covered = Union(presented, duration);
        CutPointCounts counts = new(
            candidates.Count(c => c.Grade == CutPointFormat.Clean),
            candidates.Count(c => c.Grade == CutPointFormat.Usable),
            candidates.Count(c => c.Grade == CutPointFormat.Risky),
            noCut.Count,
            Math.Round(covered, 3),
            duration > 0 ? Math.Round(covered / duration, 4) : 0,
            suppressed);
        List<CutPointInputState> states = States(inputs, map, words);
        return new CutPointResult(CutPointFormat.Version, inputs.MediaKey, Math.Round(duration, 3), inputs.Fps, states, candidates, noCut, counts, Notes(states, inputs, builderNotes));
    }

    internal static double CappedScore(EvidencePoint c, bool insideWord)
    {
        double score = ScoreOf(c);
        bool has(string t) => c.Terms.TryGetValue(t, out double e) && e > 0;
        bool pause = has(CutPointTerms.Pause);
        bool silence = has(CutPointTerms.Silence);
        bool recogniser = has(CutPointTerms.Gap) || has(CutPointTerms.Sentence) || has(CutPointTerms.Phrase);
        if (insideWord)
        {
            return Math.Min(score, CutPointWeights.RiskyCap);
        }

        bool eligible = (pause && (recogniser || silence))
            || (has(CutPointTerms.Boundary) && (pause || silence || has(CutPointTerms.Aligned)))
            || has(CutPointTerms.SpeechEdge)
            || (pause && silence);
        return !eligible && score > CutPointWeights.CleanCap ? CutPointWeights.CleanCap : score;
    }

    internal static double ScoreOf(EvidencePoint point)
    {
        bool confirmed = point.Terms.TryGetValue(CutPointTerms.Pause, out double pause) && pause > 0
            || point.Terms.TryGetValue(CutPointTerms.Silence, out double silence) && silence > 0;
        double miss = 1.0;
        foreach ((string term, double e) in point.Terms)
        {
            double factor = CutPointTerms.IsRecogniser(term) && !confirmed ? CutPointWeights.UnconfirmedRecogniserFactor : 1.0;
            miss *= 1 - (CutPointTerms.WeightOf(term) * Math.Clamp(e, 0, 1) * factor);
        }

        return Math.Clamp(1 - miss, 0, 1);
    }

    private static List<EvidencePoint> MergeBoundariesIntoPauses(List<EvidencePoint> clusters, List<(double Start, double End)> open, Func<double, bool> inWord)
    {
        List<EvidencePoint> hosts = clusters.Where(c => c.ShotBoundary != true && c.WindowStart is not null && c.Audio).ToList();
        List<EvidencePoint> result = [];
        foreach (EvidencePoint c in clusters)
        {
            if (c.ShotBoundary != true)
            {
                result.Add(c);
                continue;
            }

            if (c.BoundaryTime is { } bt && inWord(bt))
            {
                result.Add(c);
                continue;
            }

            if (c.WindowStart is null)
            {
                EvidencePoint? host = hosts
                    .Where(h => c.Time >= h.WindowStart!.Value - 1e-9 && c.Time <= h.WindowEnd!.Value + 1e-9)
                    .OrderBy(h => Math.Abs(h.Time - c.Time))
                    .FirstOrDefault();
                if (host is not null)
                {
                    hosts.Remove(host);
                    host.Absorb(c);
                    Snap(host);
                    host.Add(CutPointTerms.Aligned, CutPointWeights.WindowEvidence((host.WindowEnd!.Value - host.WindowStart!.Value) * 1000));
                    continue;
                }

                foreach ((double start, double end) in open)
                {
                    if (c.Time >= start && c.Time <= end)
                    {
                        c.Widen(start, end);
                        break;
                    }
                }
            }

            if (c.WindowStart is { } a && c.WindowEnd is { } b)
            {
                c.Add(CutPointTerms.Aligned, CutPointWeights.WindowEvidence((b - a) * 1000));
                Snap(c);
            }

            result.Add(c);
        }

        return result;
    }

    private static void Snap(EvidencePoint c)
    {
        if (c.BoundaryTime is { } at)
        {
            c.Members.Insert(0, (at, int.MaxValue));
            c.Time = at;
            c.Priority = int.MaxValue;
        }
    }

    private static List<EvidencePoint> Cluster(IEnumerable<EvidencePoint> points)
    {
        List<EvidencePoint> byTime = points.OrderBy(p => p.Time).ToList();
        double[] times = byTime.Select(p => p.Time).ToArray();
        List<EvidencePoint> representatives = [];
        foreach (EvidencePoint p in byTime.OrderByDescending(p => p.Priority).ThenBy(p => p.Time))
        {
            if (!representatives.Any(r => Math.Abs(r.Time - p.Time) <= CutPointWeights.MergeSec))
            {
                representatives.Add(p);
            }
        }

        List<EvidencePoint> clusters = [];
        foreach (EvidencePoint rep in representatives)
        {
            EvidencePoint cluster = rep.Copy();
            int from = LowerBound(times, rep.Time - CutPointWeights.MergeSec - 1e-9);
            List<EvidencePoint> near = [];
            for (int i = from; i < byTime.Count && times[i] <= rep.Time + CutPointWeights.MergeSec + 1e-9; i++)
            {
                if (!ReferenceEquals(byTime[i], rep))
                {
                    near.Add(byTime[i]);
                }
            }

            foreach (EvidencePoint other in near.OrderByDescending(p => p.Priority).ThenBy(p => Math.Abs(p.Time - rep.Time)))
            {
                cluster.Absorb(other);
            }

            clusters.Add(cluster);
        }

        foreach (EvidencePoint c in clusters.Where(c => c.Agreement == CutPointFormat.RecogniserOnly && c.Terms.ContainsKey(CutPointTerms.Silence)))
        {
            c.Agreement = CutPointFormat.Agree;
        }

        return clusters;
    }

    private static List<RawRange> Presented(List<RawRange> ranges, List<CutPointCandidate> candidates)
    {
        List<RawRange> words = [];
        foreach (RawRange r in ranges.Where(r => r.Reason == CutPointFormat.ReasonWord))
        {
            RawRange? previous = words.Count > 0 ? words[^1] : null;
            if (previous is not null
                && !candidates.Any(c => c.Sides != CutPointFormat.SidePicture
                    && c.TimeSec > previous.EndSec - CutPointWeights.InteriorToleranceSec
                    && c.TimeSec < r.StartSec + CutPointWeights.InteriorToleranceSec))
            {
                double lengthLast = Math.Max(1e-6, previous.EndSec - previous.StartSec);
                double lengthNew = Math.Max(1e-6, r.EndSec - r.StartSec);
                words[^1] = previous with
                {
                    EndSec = Math.Max(previous.EndSec, r.EndSec),
                    Sure = ((previous.Sure * lengthLast) + (r.Sure * lengthNew)) / (lengthLast + lengthNew),
                    Count = previous.Count + r.Count,
                };
            }
            else
            {
                words.Add(r);
            }
        }

        return ranges.Where(r => r.Reason != CutPointFormat.ReasonWord).Concat(words).OrderBy(r => r.StartSec).ThenBy(r => r.EndSec).ToList();
    }

    private static int LowerBound(double[] sorted, double value)
    {
        int low = 0;
        int high = sorted.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (sorted[mid] < value)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private static CutPointReasons ReasonsOf(EvidencePoint c, bool insideWord, bool carryAudio, bool duringMovement) => new(
        c.GapMs,
        c.DipDb,
        c.WidthMs,
        c.SilenceMs,
        c.SentenceEnd,
        c.PhraseEnd,
        c.ShotBoundary,
        c.TransitionType,
        c.BeatOffsetMs,
        c.DownBeat,
        c.AfterMovement,
        duringMovement ? true : null,
        c.SpeechStart,
        c.SpeechEnd,
        insideWord ? true : null,
        carryAudio ? true : null,
        c.Agreement,
        c.DisagreementMs is > 0 ? c.DisagreementMs : null);

    private static double Union(List<RawRange> ranges, double duration)
    {
        double total = 0;
        double end = double.NegativeInfinity;
        foreach (RawRange r in ranges.OrderBy(r => r.StartSec))
        {
            double from = Math.Max(r.StartSec, Math.Max(0, end));
            double to = duration > 0 ? Math.Min(r.EndSec, duration) : r.EndSec;
            if (to > from)
            {
                total += to - from;
            }

            end = Math.Max(end, r.EndSec);
        }

        return total;
    }

    private static List<CutPointInputState> States(CutPointInputs inputs, AcousticMap? map, IReadOnlyList<CutPointWord>? words)
    {
        bool Failed(string name) => inputs.Failed?.Contains(name) == true;
        CutPointInputState State(string name, bool present, string? readyNote = null, string? absentNote = null) =>
            present
                ? new CutPointInputState(name, CutPointFormat.Ready, readyNote)
                : Failed(name)
                    ? new CutPointInputState(name, CutPointFormat.Failed, absentNote)
                    : new CutPointInputState(name, CutPointFormat.NotMeasured, absentNote);

        return
        [
            State(CutPointInputNames.Acoustics, map is not null, null, "no fine energy envelope: gap candidates are recogniser-only and cannot grade clean"),
            State(CutPointInputNames.Transcript, words is not null, null, "speech was not measured: no word edges, sentence ends or word no-cut ranges"),
            State(CutPointInputNames.Silence, inputs.Silences is not null),
            State(CutPointInputNames.Shots, inputs.Shots is not null),
            State(CutPointInputNames.Transitions, inputs.Transitions is not null, null, "no typed transitions: shot boundaries are untyped and gradual transitions are not known"),
            State(CutPointInputNames.Beats, inputs.Beats is not null, inputs.Beats is { Steady: false } ? "the grid is not steady, so beats were not used" : null),
            State(CutPointInputNames.Motion, inputs.Motion is not null),
            State(CutPointInputNames.Events, inputs.Events is not null),
            State(CutPointInputNames.Text, inputs.Texts is not null, "read; no cut range is derived from it", "on-screen text was not measured"),
            inputs.ReadNotUsed?.Contains(CutPointInputNames.Audio) == true
                ? new CutPointInputState(CutPointInputNames.Audio, CutPointFormat.Ready, "read, not used: the envelope is measured directly")
                : State(CutPointInputNames.Audio, false),
        ];
    }

    private static List<string> Notes(List<CutPointInputState> states, CutPointInputs inputs, List<string> builderNotes)
    {
        List<string> notes = [.. builderNotes];
        if (states.All(s => s.State != CutPointFormat.Ready))
        {
            notes.Add("nothing was measured, so nothing can be claimed");
        }

        foreach (CutPointInputState s in states.Where(s => s.State != CutPointFormat.Ready && s.Note is not null))
        {
            notes.Add($"{s.Name} {s.State}: {s.Note}");
        }

        if (inputs.Fps is null)
        {
            notes.Add("frame rate unknown: candidates carry seconds only");
        }

        return notes;
    }

    private sealed class Blocks
    {
        private readonly List<(double Start, double End)> _merged = [];

        public Blocks(IEnumerable<RawRange> ranges)
        {
            foreach (RawRange r in ranges.OrderBy(r => r.StartSec))
            {
                if (_merged.Count > 0 && r.StartSec <= _merged[^1].End)
                {
                    _merged[^1] = (_merged[^1].Start, Math.Max(_merged[^1].End, r.EndSec));
                }
                else
                {
                    _merged.Add((r.StartSec, r.EndSec));
                }
            }
        }

        public bool Contains(double t)
        {
            int low = 0;
            int high = _merged.Count - 1;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                (double start, double end) = _merged[mid];
                if (t <= start + CutPointWeights.InteriorToleranceSec)
                {
                    high = mid - 1;
                }
                else if (t >= end - CutPointWeights.InteriorToleranceSec)
                {
                    low = mid + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }
    }
}
