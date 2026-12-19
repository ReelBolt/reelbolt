namespace ReelBolt.Shared.Analysis;

public static partial class TransitionTyper
{
    private static void FindGradual(Signals s, double fps, int maxTransition, int minShot, bool[] masked, List<TransitionCandidate> found)
    {
        float[] baseline = new float[s.Count];
        bool[] active = new bool[s.Count];
        for (int i = 1; i < s.Count; i++)
        {
            if (masked[i])
            {
                continue;
            }

            baseline[i] = (float)MedianAround(s.Step, masked, i, maxTransition, 0);
            active[i] = s.Step[i] >= Math.Max(StepRatio * baseline[i], StepFloor);
        }

        int index = 1;
        while (index < s.Count)
        {
            if (!active[index])
            {
                index++;
                continue;
            }

            int start = index;
            int end = index;
            while (end + 1 < s.Count && (active[end + 1] || (end + 2 < s.Count && !masked[end + 1] && active[end + 2])))
            {
                end++;
            }

            while (!active[end])
            {
                end--;
            }

            index = end + 1;
            int steps = end - start + 1;
            if (steps >= MinTransitionSteps && steps <= maxTransition && Evaluate(s, start - 1, end, fps) is { } candidate)
            {
                found.Add(candidate);
            }
        }
    }

    private static TransitionCandidate? Evaluate(Signals s, int from, int to, double fps)
    {
        double meanFrom = s.Mean[from];
        double meanTo = s.Mean[to];
        double sumSteps = 0;
        double lowest = double.MaxValue;
        double highest = double.MinValue;
        for (int f = from + 1; f <= to; f++)
        {
            sumSteps += s.Step[f];
            lowest = Math.Min(lowest, s.Mean[f]);
            highest = Math.Max(highest, s.Mean[f]);
        }

        if (lowest <= DarkLuma && lowest < Math.Min(meanFrom, meanTo) - FadeLumaGap)
        {
            return DipOf(s, from, to, "black", meanFrom, meanTo, lowest);
        }

        if (highest >= BrightLuma && highest > Math.Max(meanFrom, meanTo) + FadeLumaGap)
        {
            return DipOf(s, from, to, "white", meanFrom, meanTo, highest);
        }

        double endToEnd = s.Distance(from, to);
        double histogram = s.HistogramDistance(from, to);
        double coherence = sumSteps > 0 ? endToEnd / sumSteps : 0;
        if (endToEnd < EndpointFloor)
        {
            return null;
        }

        Dictionary<string, double> evidence = Evidence(
            ("endToEndChange", endToEnd), ("histogramChange", histogram), ("coherence", coherence), ("steps", to - from), ("lumaFrom", meanFrom), ("lumaTo", meanTo));
        double confidence = Round(Math.Max(0.3, 0.5 * Math.Min(1, endToEnd / 0.3) + 0.5 * Math.Clamp((coherence - CoherenceFloor) / 0.4, 0, 1)));
        string? fade = FadeColour(meanFrom, meanTo, out bool fadeOut);
        if (coherence < CoherenceFloor)
        {
            return endToEnd >= 0.15 && histogram >= 0.2
                ? new TransitionCandidate(TransitionTypes.Whip, from, to, 0.5, TransitionEffect.Split, evidence, "camera-sweep-between-different-pictures")
                : null;
        }

        if (fade is not null)
        {
            bool dark = fade == "black";
            bool edge = fadeOut ? TailIsFlat(s, to, dark) : HeadIsFlat(s, from, dark);
            return new TransitionCandidate(
                fadeOut ? TransitionTypes.FadeOut : TransitionTypes.FadeIn,
                from,
                to,
                confidence,
                edge ? (fadeOut ? TransitionEffect.TrimTail : TransitionEffect.TrimHead) : TransitionEffect.Split,
                evidence,
                fade);
        }

        if (histogram < EndpointHistogramFloor)
        {
            return endToEnd >= 0.15
                ? new TransitionCandidate(TransitionTypes.Unknown, from, to, 0.3, TransitionEffect.Split, evidence, "pictures-alike-after-gradual-change")
                : null;
        }

        double spread = ProgressSpread(s, from, to, out int pixels);
        evidence["progressSpread"] = Round(spread);
        evidence["measuredPixels"] = pixels;
        string type = pixels >= WipeMinPixels && spread >= WipeProgressSpread ? TransitionTypes.Wipe : TransitionTypes.Dissolve;
        return new TransitionCandidate(type, from, to, confidence, TransitionEffect.Split, evidence);
    }

    private static string? FadeColour(double meanFrom, double meanTo, out bool fadeOut)
    {
        fadeOut = true;
        if (meanTo <= DarkLuma && meanFrom >= meanTo + FadeLumaGap)
        {
            return "black";
        }

        if (meanTo >= BrightLuma && meanFrom <= meanTo - FadeLumaGap)
        {
            return "white";
        }

        fadeOut = false;
        if (meanFrom <= DarkLuma && meanTo >= meanFrom + FadeLumaGap)
        {
            return "black";
        }

        return meanFrom >= BrightLuma && meanTo <= meanFrom - FadeLumaGap ? "white" : null;
    }

    private static TransitionCandidate DipOf(Signals s, int from, int to, string colour, double meanFrom, double meanTo, double extreme)
    {
        double endToEnd = s.Distance(from, to);
        return new TransitionCandidate(
            colour == "black" ? TransitionTypes.DipToBlack : TransitionTypes.DipToWhite,
            from,
            to,
            Round(Math.Max(0.3, Math.Min(1, (Math.Abs(extreme - (meanFrom + meanTo) / 2) / 128)))),
            TransitionEffect.Split,
            Evidence(("lumaFrom", meanFrom), ("lumaTo", meanTo), ("extremeLuma", extreme), ("holdFrames", 0), ("endToEndChange", endToEnd)),
            colour);
    }

    private static bool HeadIsFlat(Signals s, int upTo, bool dark)
    {
        for (int f = 0; f <= upTo; f++)
        {
            if (dark ? s.Mean[f] > DarkLuma : s.Mean[f] < BrightLuma)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TailIsFlat(Signals s, int from, bool dark)
    {
        for (int f = from; f < s.Count; f++)
        {
            if (dark ? s.Mean[f] > DarkLuma : s.Mean[f] < BrightLuma)
            {
                return false;
            }
        }

        return true;
    }

    private static double ProgressSpread(Signals s, int from, int to, out int pixels)
    {
        ReadOnlySpan<byte> a = s.Frame(from);
        ReadOnlySpan<byte> b = s.Frame(to);
        ReadOnlySpan<byte> m = s.Frame((from + to) / 2);
        List<double> progress = [];
        for (int k = 0; k < ThumbPixels; k++)
        {
            int delta = b[k] - a[k];
            if (Math.Abs(delta) >= WipeSignificantDelta)
            {
                progress.Add((m[k] - a[k]) / (double)delta);
            }
        }

        pixels = progress.Count;
        if (progress.Count == 0)
        {
            return 0;
        }

        double mean = progress.Average();
        return Math.Sqrt(progress.Sum(p => (p - mean) * (p - mean)) / progress.Count);
    }
}
