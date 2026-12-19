namespace ReelBolt.Shared.Analysis;

public static partial class TransitionTyper
{
    private static void FindCuts(Signals s, double fps, int minShot, List<TransitionCandidate> found, bool[] masked)
    {
        int half = Math.Max(6, (int)Math.Round(0.5 * fps));
        bool[] none = new bool[s.Count];
        List<(int Index, double Step, double Ratio, double Histogram)> cuts = [];
        for (int i = 1; i < s.Count; i++)
        {
            double step = s.Step[i];
            if (step < SubtleCutFloor || step <= s.Step[i - 1] || (i + 1 < s.Count && step < s.Step[i + 1]))
            {
                continue;
            }

            double median = MedianAround(s.Step, none, i, half, 1);
            double histogram = s.HistogramDistance(i - 1, i);
            double ratio;
            if (step >= CutFloor)
            {
                ratio = step / Math.Max(median, 0.01);
                if (ratio < SpikeRatio
                    || step < CutIsolation * QuieterNeighbour(s, i)
                    || (histogram < CutHistogramFloor && step < CutOverwhelmingStep))
                {
                    continue;
                }
            }
            else
            {
                ratio = step / Math.Max(median, 0.002);
                if (ratio < SubtleSpikeRatio || step < SubtleIsolation * NeighbourMax(s, i, 3))
                {
                    continue;
                }
            }

            cuts.Add((i, step, ratio, histogram));
        }

        int c = 0;
        while (c < cuts.Count)
        {
            int end = c;
            while (end + 1 < cuts.Count && cuts[end + 1].Index - cuts[end].Index <= minShot)
            {
                end++;
            }

            List<(int Index, double Step, double Ratio, double Histogram)> cluster = cuts.GetRange(c, end - c + 1);
            found.Add(cluster.Count == 1 ? CutOf(cluster[0]) : ClusterOf(s, cluster));
            for (int m = cluster[0].Index; m <= cluster[^1].Index; m++)
            {
                masked[m] = true;
            }

            c = end + 1;
        }
    }

    private static double QuieterNeighbour(Signals s, int index) =>
        Math.Min(s.Step[index - 1], index + 1 < s.Count ? s.Step[index + 1] : 0);

    private static double NeighbourMax(Signals s, int index, int reach)
    {
        double max = 0;
        for (int j = Math.Max(1, index - reach); j <= Math.Min(s.Count - 1, index + reach); j++)
        {
            if (j != index)
            {
                max = Math.Max(max, s.Step[j]);
            }
        }

        return max;
    }

    private static TransitionCandidate CutOf((int Index, double Step, double Ratio, double Histogram) cut)
    {
        double strength = Math.Min(1, cut.Step / 0.25);
        bool subtle = cut.Step < CutFloor;
        double contrast = Math.Min(1, (cut.Ratio - SpikeRatio) / (4 * SpikeRatio));
        return new TransitionCandidate(
            TransitionTypes.Cut,
            cut.Index - 1,
            cut.Index,
            Round(subtle ? 0.5 : Math.Max(0.3, 0.5 * strength + 0.5 * contrast)),
            TransitionEffect.Split,
            Evidence(("step", cut.Step), ("spikeRatio", cut.Ratio), ("histogramStep", cut.Histogram), ("subtle", subtle ? 1 : 0)));
    }

    private static TransitionCandidate ClusterOf(Signals s, List<(int Index, double Step, double Ratio, double Histogram)> cluster)
    {
        int first = cluster[0].Index;
        int last = cluster[^1].Index;
        double weakest = cluster.Min(x => x.Step);
        double outer = s.Distance(first - 1, last);
        if (outer <= FlashReturnShare * weakest)
        {
            double peak = 0;
            for (int f = first; f < last; f++)
            {
                peak = Math.Max(peak, s.Mean[f]);
            }

            return new TransitionCandidate(
                TransitionTypes.Flash,
                first - 1,
                last,
                Round(Math.Clamp(1 - outer / weakest, 0.3, 1)),
                TransitionEffect.None,
                Evidence(("peakLuma", peak), ("frameDistanceAcross", outer), ("weakestStep", weakest), ("flashFrames", last - first)));
        }

        return new TransitionCandidate(
            TransitionTypes.Whip,
            first - 1,
            last,
            Round(Math.Clamp(Math.Min(1, outer / 0.25), 0.3, 1)),
            TransitionEffect.Split,
            Evidence(("frameDistanceAcross", outer), ("weakestStep", weakest), ("steps", cluster.Count)));
    }
}
