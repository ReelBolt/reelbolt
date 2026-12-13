namespace ReelBolt.Shared.Editing.Silence;

/// <summary>
/// The one implementation of <see cref="ISilenceTrimmer"/>. It holds no state, so <see cref="Default"/> is the
/// single instance every caller shares.
/// </summary>
public sealed class SilenceTrimmer : ISilenceTrimmer
{
    public static readonly SilenceTrimmer Default = new();

    /// <summary>
    /// The most gaps one source may supply to a single plan: 20,000. The provider entry cap is 200,000 entries per
    /// transcript, so this bounds one request to a tenth of the largest transcript that layer accepts; 20,000 pauses
    /// is already hours of unusually pause-heavy speech. A longer catalogue is refused with
    /// <see cref="SilenceGapLimitExceededException"/>, never truncated.
    /// </summary>
    public const int MaxGapsPerSource = 20_000;

    private const double Epsilon = 1e-9;
    private const double ToleranceMs = 1e-6;

    private SilenceTrimmer()
    {
    }

    public SilenceTrimPlan Plan(SilenceTrimRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Gaps);
        SilencePolicy policy = request.Policy
            ?? throw new ArgumentNullException(nameof(request), "A silence trim request needs a policy.");

        RequireWithinLimit(request.Gaps.ScribeGaps, SilenceGapSource.ScribeSpacing);
        RequireWithinLimit(request.Gaps.AnalysisSilences, SilenceGapSource.AnalysisFallback);

        (SilenceGapSource source, IReadOnlyList<ISilenceGap> gaps) = SelectCatalogue(request.Gaps);
        WordIndex words = WordIndex.Build(request.Words ?? []);

        List<SilenceRange> ranges = [];
        List<SilenceGapLeftAlone> leftAlone = [];
        int touched = 0;

        foreach (ISilenceGap gap in gaps)
        {
            (double start, double end, SilenceGapLeftAloneReason? reason) = Normalise(gap);
            reason ??= LeftAloneReason(policy, start, end, words);

            List<SilenceRange> candidates = [];
            if (reason is null)
            {
                (candidates, reason) = Ranges(policy, start, end);
                if (reason is null && candidates.Any(range => words.Clips(range)))
                {
                    candidates.Clear();
                    reason = SilenceGapLeftAloneReason.WouldClipSpeech;
                }
            }

            if (reason is { } left)
            {
                leftAlone.Add(new SilenceGapLeftAlone(start, end, left));
                continue;
            }

            touched++;
            ranges.AddRange(candidates);
        }

        List<SilenceRange> merged = Merge(ranges);
        double secondsRemoved = merged.Where(range => range.Kind == SilenceEditKind.Remove).Sum(range => range.EndSec - range.StartSec);
        double secondsMuted = merged.Where(range => range.Kind == SilenceEditKind.Mute).Sum(range => range.EndSec - range.StartSec);

        return new SilenceTrimPlan(
            policy,
            merged,
            new SilenceTrimReport(source, gaps.Count, touched, secondsRemoved, secondsMuted, leftAlone));
    }

    private static void RequireWithinLimit(IReadOnlyCollection<ISilenceGap>? gaps, SilenceGapSource catalogue)
    {
        if (gaps is { Count: > MaxGapsPerSource })
            throw new SilenceGapLimitExceededException(catalogue, gaps.Count, MaxGapsPerSource);
    }

    private static (SilenceGapSource Source, IReadOnlyList<ISilenceGap> Gaps) SelectCatalogue(SilenceGapCatalogue catalogue)
    {
        if (catalogue.ScribeGaps is { Count: > 0 } scribe)
            return (SilenceGapSource.ScribeSpacing, scribe);

        if (catalogue.AnalysisSilences is { Count: > 0 } fallback)
            return (SilenceGapSource.AnalysisFallback, fallback);

        return (SilenceGapSource.None, []);
    }

    private static (double Start, double End, SilenceGapLeftAloneReason? Reason) Normalise(ISilenceGap gap)
    {
        double start = gap.StartSec;
        double end = gap.EndSec;

        if (!double.IsFinite(start) || !double.IsFinite(end))
            return (0, 0, SilenceGapLeftAloneReason.EmptyGap);

        if (end < start)
            (start, end) = (end, start);

        start = Math.Max(0, start);
        end = Math.Max(0, end);

        return end - start <= Epsilon
            ? (start, end, SilenceGapLeftAloneReason.EmptyGap)
            : (start, end, null);
    }

    private static SilenceGapLeftAloneReason? LeftAloneReason(
        SilencePolicy policy,
        double start,
        double end,
        WordIndex words)
    {
        if ((end - start) * 1000 + ToleranceMs < policy.MinSilenceMs)
            return SilenceGapLeftAloneReason.BelowMinSilence;

        return words.SideMatches(policy.Sides, start, end)
            ? null
            : SilenceGapLeftAloneReason.SideNotSelected;
    }

    private static (List<SilenceRange> Ranges, SilenceGapLeftAloneReason? Reason) Ranges(
        SilencePolicy policy,
        double start,
        double end) =>
        policy.Mode switch
        {
            SilenceTrimMode.Remove => FullGap(start, end, SilenceEditKind.Remove),
            SilenceTrimMode.Mute => FullGap(start, end, SilenceEditKind.Mute),
            SilenceTrimMode.Pad => PadRanges(policy, start, end),
            SilenceTrimMode.Cap => CapRanges(policy, start, end),
            _ => throw new ArgumentOutOfRangeException(nameof(policy), policy.Mode, "Unknown silence trim mode.")
        };

    private static (List<SilenceRange> Ranges, SilenceGapLeftAloneReason? Reason) FullGap(
        double start,
        double end,
        SilenceEditKind kind) =>
        ([new SilenceRange(start, end, kind)], null);

    private static (List<SilenceRange> Ranges, SilenceGapLeftAloneReason? Reason) PadRanges(
        SilencePolicy policy,
        double start,
        double end)
    {
        double pad = policy.PadSec;
        if (pad <= 0)
            return FullGap(start, end, SilenceEditKind.Remove);

        double middleStart = start + pad;
        double middleEnd = end - pad;
        if (middleEnd - middleStart <= Epsilon)
            return ([], SilenceGapLeftAloneReason.PadConsumesGap);

        return ([new SilenceRange(middleStart, middleEnd, SilenceEditKind.Remove)], null);
    }

    private static (List<SilenceRange> Ranges, SilenceGapLeftAloneReason? Reason) CapRanges(
        SilencePolicy policy,
        double start,
        double end)
    {
        double cap = policy.EffectiveCapSec;
        if (cap <= 0)
            return ([], SilenceGapLeftAloneReason.CapNotConfigured);

        double length = end - start;
        if (length <= cap + Epsilon)
            return ([], SilenceGapLeftAloneReason.CapNotReached);

        double halfExcess = (length - cap) / 2;
        List<SilenceRange> ranges =
        [
            new SilenceRange(start, start + halfExcess, SilenceEditKind.Remove),
            new SilenceRange(end - halfExcess, end, SilenceEditKind.Remove)
        ];

        return (ranges, null);
    }

    private sealed class WordIndex
    {
        private readonly double[] _starts;
        private readonly double[] _prefixMaxEnds;

        private WordIndex(double[] starts, double[] prefixMaxEnds)
        {
            _starts = starts;
            _prefixMaxEnds = prefixMaxEnds;
        }

        public static WordIndex Build(IReadOnlyList<SpokenWordRange> words)
        {
            for (int index = 0; index < words.Count; index++)
            {
                SpokenWordRange word = words[index];
                if (!double.IsFinite(word.StartSec) || !double.IsFinite(word.EndSec))
                    throw new ArgumentException(
                        $"A spoken word range must have finite bounds; word {index} was ({word.StartSec}, {word.EndSec}).",
                        nameof(words));
            }

            SpokenWordRange[] ordered = [.. words.OrderBy(word => word.StartSec)];
            double[] starts = new double[ordered.Length];
            double[] prefixMaxEnds = new double[ordered.Length];
            double maxEnd = double.NegativeInfinity;

            for (int index = 0; index < ordered.Length; index++)
            {
                starts[index] = ordered[index].StartSec;
                maxEnd = Math.Max(maxEnd, ordered[index].EndSec);
                prefixMaxEnds[index] = maxEnd;
            }

            return new WordIndex(starts, prefixMaxEnds);
        }

        public bool SideMatches(SilenceSides sides, double start, double end) =>
            sides switch
            {
                SilenceSides.Before => _starts.Length > 0 && _prefixMaxEnds[^1] > end + Epsilon,
                SilenceSides.After => _starts.Length > 0 && _starts[0] < start - Epsilon,
                _ => true
            };

        public bool Clips(SilenceRange range)
        {
            int candidates = CountStartsBelow(range.EndSec - Epsilon);
            return candidates > 0 && _prefixMaxEnds[candidates - 1] > range.StartSec + Epsilon;
        }

        private int CountStartsBelow(double limit)
        {
            int low = 0;
            int high = _starts.Length;

            while (low < high)
            {
                int middle = (low + high) >>> 1;
                if (_starts[middle] < limit)
                    low = middle + 1;
                else
                    high = middle;
            }

            return low;
        }
    }

    private static List<SilenceRange> Merge(List<SilenceRange> ranges)
    {
        List<SilenceRange> ordered = [.. ranges.OrderBy(range => range.StartSec).ThenBy(range => range.EndSec)];
        List<SilenceRange> merged = new(ordered.Count);

        foreach (SilenceRange range in ordered)
        {
            if (merged.Count > 0 && merged[^1].Kind == range.Kind && range.StartSec < merged[^1].EndSec - Epsilon)
            {
                SilenceRange last = merged[^1];
                merged[^1] = last with { EndSec = Math.Max(last.EndSec, range.EndSec) };
                continue;
            }

            merged.Add(range);
        }

        return merged;
    }
}
