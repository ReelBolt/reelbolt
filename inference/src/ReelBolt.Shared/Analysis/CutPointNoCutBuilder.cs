namespace ReelBolt.Shared.Analysis;

internal sealed record RawRange(double StartSec, double EndSec, string Reason, string Scope, double Sure, int Count = 1);

internal static class CutPointNoCutBuilder
{
    public static List<RawRange> Build(CutPointInputs inputs, AcousticMap? map, IReadOnlyList<CutPointWord>? words)
    {
        List<RawRange> ranges = [];
        if (words is not null)
        {
            ranges.AddRange(MergeSame(words.Select(w => WordRange(map, w)).OfType<RawRange>()));
        }

        if (inputs.Transitions is not null)
        {
            foreach (CutPointBoundary b in inputs.Transitions.Where(t => t.Type != CutPointTransitionTypes.Cut && t.EndSec > t.StartSec))
            {
                ranges.Add(new RawRange(b.StartSec, b.EndSec, $"{CutPointFormat.ReasonTransition}:{b.Type}", CutPointFormat.SidePicture, Math.Clamp(b.Confidence, 0, 1)));
            }
        }

        return ranges.OrderBy(r => r.StartSec).ThenBy(r => r.EndSec).ToList();
    }

    public static IEnumerable<RawRange> HighMotion(IReadOnlyList<CutPointMotion> motion)
    {
        List<CutPointMotion> ordered = motion.Where(m => m.EndSec > m.StartSec).OrderBy(m => m.StartSec).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            CutPointMotion m = ordered[i];
            if (m.MotionClass != CutPointMotionClasses.High)
            {
                continue;
            }

            List<double> around = [];
            for (int j = Math.Max(0, i - CutPointWeights.MotionNeighbourhood); j <= Math.Min(ordered.Count - 1, i + CutPointWeights.MotionNeighbourhood); j++)
            {
                if (j != i)
                {
                    around.Add(ordered[j].Mean);
                }
            }

            bool standsOut = around.Count < 3 || m.Mean >= CutPointWeights.MotionRelativeFactor * Median(around);
            if (standsOut)
            {
                yield return new RawRange(m.StartSec, m.EndSec, CutPointFormat.ReasonMotion, CutPointFormat.SidePicture, CutPointWeights.MotionRangeSure);
            }
        }
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        int n = values.Count;
        return n % 2 == 1 ? values[n / 2] : (values[(n / 2) - 1] + values[n / 2]) / 2;
    }

    public static List<RawRange> MergeSame(IEnumerable<RawRange> ranges)
    {
        List<RawRange> merged = [];
        foreach (RawRange r in ranges.OrderBy(r => r.StartSec))
        {
            if (merged.Count > 0 && merged[^1].Reason == r.Reason && r.StartSec <= merged[^1].EndSec + 0.0005)
            {
                RawRange last = merged[^1];
                double lengthLast = Math.Max(1e-6, last.EndSec - last.StartSec);
                double lengthNew = Math.Max(1e-6, r.EndSec - r.StartSec);
                double sure = ((last.Sure * lengthLast) + (r.Sure * lengthNew)) / (lengthLast + lengthNew);
                merged[^1] = last with { EndSec = Math.Max(last.EndSec, r.EndSec), Sure = sure, Count = last.Count + r.Count };
            }
            else
            {
                merged.Add(r);
            }
        }

        return merged;
    }

    public static List<RawRange> Movement(CutPointInputs inputs, List<string> notes)
    {
        List<RawRange> spans = [];
        if (inputs.Events is not null)
        {
            spans.AddRange(MovementRanges(inputs.Events, notes));
        }

        if (inputs.Motion is not null)
        {
            spans.AddRange(MergeSame(HighMotion(inputs.Motion)));
        }

        return spans;
    }

    private static List<RawRange> MovementRanges(IReadOnlyList<CutPointEvent> events, List<string> notes)
    {
        List<RawRange> ranges = [];
        int continuous = 0;
        List<CutPointEvent> ordered = events.OrderBy(e => e.TimeSec).ToList();
        foreach ((string start, string stop, string reason) in new[]
        {
            (CutPointEventTypes.MoveStart, CutPointEventTypes.MoveStop, CutPointFormat.ReasonMovement),
            (CutPointEventTypes.CameraMoveStart, CutPointEventTypes.CameraMoveStop, CutPointFormat.ReasonCameraMove),
        })
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                if (ordered[i].Type != start)
                {
                    continue;
                }

                CutPointEvent? end = ordered.Skip(i + 1).FirstOrDefault(e => e.Type == stop);
                CutPointEvent? nextStart = ordered.Skip(i + 1).FirstOrDefault(e => e.Type == start);
                if (end is null || (nextStart is not null && nextStart.TimeSec < end.TimeSec))
                {
                    continue;
                }

                double to = Math.Max(end.TimeSec, ordered[i].EndSec ?? 0);
                if (to - ordered[i].TimeSec > CutPointWeights.MaxMoveSec)
                {
                    continuous++;
                }
                else if (to > ordered[i].TimeSec)
                {
                    ranges.Add(new RawRange(ordered[i].TimeSec, to, reason, CutPointFormat.SidePicture, CutPointWeights.EventRangeSure));
                }
            }
        }

        if (continuous > 0)
        {
            notes.Add($"{continuous} camera or subject moves ran longer than {CutPointWeights.MaxMoveSec:0} s and were read as continuous motion, not as a no-cut range");
        }

        return ranges;
    }

    private static RawRange? WordRange(AcousticMap? map, CutPointWord word)
    {
        double s = Math.Min(word.StartSec, word.EndSec);
        double e = Math.Max(word.StartSec, word.EndSec);
        double estimated = word.Estimated ? CutPointWeights.EstimatedWordFactor : 1.0;
        if (map is null)
        {
            return e > s ? new RawRange(s, e, CutPointFormat.ReasonWord, CutPointFormat.SideAudio, 0.5 * estimated) : null;
        }

        int hs = map.HopAt(s);
        int he = map.HopAt(Math.Max(s, e - 1e-9));
        (int runStart, int runEnd, int overlap) best = (-1, -1, 0);
        int hop = hs;
        while (hop <= he)
        {
            if (!map.IsActive(hop))
            {
                hop++;
                continue;
            }

            (int rs, int re) = map.RunAt(hop);
            int from = Math.Max(rs, hs);
            int to = Math.Min(re, he);
            if (to - from + 1 > best.overlap)
            {
                best = (rs, re, to - from + 1);
            }

            hop = re + 1;
        }

        if (best.overlap == 0)
        {
            return null;
        }

        int coreFrom = Math.Max(best.runStart, hs);
        int coreTo = Math.Min(best.runEnd, he);
        float level = Percentile(map, coreFrom, coreTo);
        int widenHops = (int)Math.Round(CutPointWeights.MaxWidenSec / map.HopSec);
        int left = coreFrom;
        if (coreFrom == hs)
        {
            while (left - 1 >= best.runStart && left - 1 >= hs - widenHops && map.DbAt(left - 1) >= level - CutPointWeights.WordLevelDb)
            {
                left--;
            }
        }

        int right = coreTo;
        if (coreTo == he)
        {
            while (right + 1 <= best.runEnd && right + 1 <= he + widenHops && map.DbAt(right + 1) >= level - CutPointWeights.WordLevelDb)
            {
                right++;
            }
        }

        double start = left * map.HopSec;
        double end = (right + 1) * map.HopSec;
        double shared = Math.Max(0, Math.Min(end, e) - Math.Max(start, s));
        double fraction = e > s ? shared / (e - s) : 1.0;
        double sure = (0.5 + (0.5 * Math.Clamp(fraction, 0, 1))) * estimated;
        return new RawRange(start, end, CutPointFormat.ReasonWord, CutPointFormat.SideAudio, sure);
    }

    private static float Percentile(AcousticMap map, int from, int to)
    {
        float[] values = new float[to - from + 1];
        for (int i = from; i <= to; i++)
        {
            values[i - from] = map.DbAt(i);
        }

        Array.Sort(values);
        return values[(int)(CutPointWeights.SurroundPercentile * (values.Length - 1))];
    }
}

public static class CutPointTransitionTypes
{
    public const string Cut = "cut";
}

public static class CutPointMotionClasses
{
    public const string High = "high";
}

public static class CutPointEventTypes
{
    public const string MoveStart = "move_start";
    public const string MoveStop = "move_stop";
    public const string CameraMoveStart = "camera_move_start";
    public const string CameraMoveStop = "camera_move_stop";
}
