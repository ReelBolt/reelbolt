namespace ReelBolt.Shared.Analysis;

public static partial class TransitionTyper
{
    private static List<TransitionCandidate> MergeDips(List<TransitionCandidate> found, Signals s, double fps)
    {
        List<TransitionCandidate> ordered = found.OrderBy(b => b.FirstFrame).ThenBy(b => b.LastFrame).ToList();
        List<TransitionCandidate> result = [];
        int maxHold = (int)Math.Round(MaxDipHoldSec * fps);
        for (int i = 0; i < ordered.Count; i++)
        {
            TransitionCandidate current = ordered[i];
            if (current.Type == TransitionTypes.FadeOut
                && i + 1 < ordered.Count
                && ordered[i + 1] is { Type: TransitionTypes.FadeIn } next
                && next.Note == current.Note
                && next.FirstFrame - current.LastFrame <= maxHold
                && HoldIsStill(s, current.LastFrame, next.FirstFrame))
            {
                int hold = next.FirstFrame - current.LastFrame;
                result.Add(new TransitionCandidate(
                    current.Note == "black" ? TransitionTypes.DipToBlack : TransitionTypes.DipToWhite,
                    current.FirstFrame,
                    next.LastFrame,
                    Math.Min(current.Confidence, next.Confidence),
                    TransitionEffect.Split,
                    Evidence(("holdFrames", hold), ("lumaFrom", s.Mean[current.FirstFrame]), ("lumaTo", s.Mean[next.LastFrame]), ("extremeLuma", s.Mean[current.LastFrame])),
                    current.Note));
                i++;
                continue;
            }

            result.Add(current);
        }

        return result;
    }

    private static bool HoldIsStill(Signals s, int from, int to)
    {
        for (int f = from + 1; f <= to; f++)
        {
            if (Math.Abs(s.Mean[f] - s.Mean[from]) > 8)
            {
                return false;
            }
        }

        return true;
    }

    private static List<TransitionCandidate> Settle(List<TransitionCandidate> merged, int minShot)
    {
        List<TransitionCandidate> list = [];
        foreach (TransitionCandidate candidate in merged.OrderBy(b => b.FirstFrame))
        {
            if (list.Count > 0 && candidate.FirstFrame <= list[^1].LastFrame)
            {
                if (candidate.Confidence > list[^1].Confidence)
                {
                    list[^1] = Absorbed(candidate);
                }
                else
                {
                    list[^1] = Absorbed(list[^1]);
                }

                continue;
            }

            list.Add(candidate);
        }

        bool changed = true;
        while (changed)
        {
            changed = false;
            int previous = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Effect != TransitionEffect.Split)
                {
                    continue;
                }

                if (previous >= 0 && list[i].FirstFrame - list[previous].LastFrame + 1 < minShot)
                {
                    int drop = list[i].Confidence > list[previous].Confidence ? previous : i;
                    int keep = drop == i ? previous : i;
                    list[keep] = Absorbed(list[keep]);
                    list.RemoveAt(drop);
                    changed = true;
                    break;
                }

                previous = i;
            }
        }

        return list;
    }

    private static TransitionCandidate Absorbed(TransitionCandidate kept)
    {
        Dictionary<string, double> evidence = new(kept.Evidence, StringComparer.Ordinal);
        evidence["absorbedCandidates"] = evidence.GetValueOrDefault("absorbedCandidates") + 1;
        return kept with { Evidence = evidence };
    }

    private static List<TransitionShotFrames> BuildShots(IReadOnlyList<TransitionCandidate> boundaries, int count)
    {
        List<TransitionShotFrames> shots = [];
        int start = 0;
        int end = count - 1;
        foreach (TransitionCandidate b in boundaries)
        {
            switch (b.Effect)
            {
                case TransitionEffect.Split:
                    if (b.FirstFrame >= start)
                    {
                        shots.Add(new TransitionShotFrames(start, b.FirstFrame));
                    }

                    start = b.LastFrame;
                    break;
                case TransitionEffect.TrimHead:
                    start = b.LastFrame;
                    break;
                case TransitionEffect.TrimTail:
                    end = b.FirstFrame;
                    break;
            }
        }

        if (end >= start)
        {
            shots.Add(new TransitionShotFrames(start, end));
        }

        return shots;
    }
}
