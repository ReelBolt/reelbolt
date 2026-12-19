namespace ReelBolt.Shared.Analysis;

/// <summary>One word's start and end in seconds, as stored by the transcript kind.</summary>
public sealed record AudioWordTime(double StartSec, double EndSec);

/// <summary>The samples and optional word times the span analysis reads: 16 kHz mono floats in -1..1.</summary>
public sealed record AudioSpanInput(float[] Samples, int SampleRate, IReadOnlyList<AudioWordTime>? Words);

/// <summary>
/// Decides, second by second, whether a music bed is present and whether someone speaks, from evidence that survives a voice on
/// top of the music, and merges the two into the labels music, speech-over-music, speech and quiet.
/// </summary>
public static class AudioSpanAnalysis
{
    public const string TranscriptEvidence = "transcript";

    public const string AcousticEvidence = "acoustic";
    public const string MixedEvidence = "transcript, acoustic where the transcript has no words";
    public const double UncoveredMarginSec = 2;

    public const int FftSize = 512;

    public const int HopSamples = 800;

    public const double MergeWordGapSec = 0.7;

    public const double MinSpanSec = 2;

    public const double BedGapAboveFloorDb = 12;

    public const double BedMaxFlatness = 0.3;

    public const double BedMaxGapSpreadDb = 6;

    public const double BandMaxSpreadDb = 4;

    public const double SpeechMinRangeDb = 9;

    public const double WordCoverageMin = 0.4;

    public const double LowConfidence = 0.3;

    private const double LowBandMaxHz = 150;

    private const double HighBandMinHz = 5000;

    private const double VoiceLowHz = 300;

    private const double VoiceHighHz = 3400;

    private const double GapLowHz = 100;

    private const double GapHighHz = 4000;

    private const double HalfWindowSec = 1.5;

    private const double DipShare = 0.25;

    private const int MinGapFrames = 4;

    private sealed record Frame(double TimeSec, double Db, double Flatness, double LowDb, double HighDb, double VoiceDb);

    public sealed record Tracks(string[] Labels, double[] Confidence, string Evidence);

    public static Tracks Analyse(AudioSpanInput input, int seconds, double floorDbfs, double[] levelPerSecond)
    {
        string evidence = input.Words is null ? AcousticEvidence : TranscriptEvidence;
        if (seconds == 0)
            return new([], [], evidence);

        List<Frame> frames = Frames(input.Samples, input.SampleRate);
        List<(double Start, double End)> words = MergedWords(input.Words);
        double[] bedRaw = new double[seconds];
        double[] bedConfidence = new double[seconds];
        double[] speechRaw = new double[seconds];
        double[] speechConfidence = new double[seconds];
        double lastWordEnd = words.Count == 0 ? double.NegativeInfinity : words.Max(w => w.End);
        bool usedFallback = false;

        for (int s = 0; s < seconds; s++)
        {
            List<Frame> window = frames.Where(f => f.TimeSec >= s - HalfWindowSec + 0.5 && f.TimeSec < s + HalfWindowSec + 0.5).ToList();
            (bedRaw[s], bedConfidence[s]) = BedAt(window, words, input.Words is not null, floorDbfs);
            bool uncovered = input.Words is not null && s >= lastWordEnd + UncoveredMarginSec;
            if (uncovered)
            {
                usedFallback = true;
                (speechRaw[s], speechConfidence[s]) = AcousticSpeechAt(frames.Where(f => f.TimeSec >= s && f.TimeSec < s + 1).ToList(), floorDbfs);
                speechConfidence[s] = Math.Min(speechConfidence[s], LowConfidence);
            }
            else
            {
                (speechRaw[s], speechConfidence[s]) = input.Words is not null
                    ? WordSpeechAt(words, s)
                    : AcousticSpeechAt(frames.Where(f => f.TimeSec >= s && f.TimeSec < s + 1).ToList(), floorDbfs);
            }
        }

        bool[] bed = Settle(bedRaw);
        bool[] speech = Settle(speechRaw);
        string[] labels = new string[seconds];
        double[] confidence = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            if (bed[s] && speech[s])
                (labels[s], confidence[s]) = ("speech-over-music", Math.Min(bedConfidence[s], speechConfidence[s]));
            else if (speech[s])
                (labels[s], confidence[s]) = ("speech", speechConfidence[s]);
            else if (bed[s])
                (labels[s], confidence[s]) = ("music", bedConfidence[s]);
            else if (levelPerSecond[s] < floorDbfs + 6)
                (labels[s], confidence[s]) = ("quiet", levelPerSecond[s] < floorDbfs ? 1.0 : 0.7);
            else
                (labels[s], confidence[s]) = (speechRaw[s] > bedRaw[s] ? "speech" : "music", LowConfidence);
        }

        MergeShortLabelRuns(labels, confidence);
        return new(labels, confidence, usedFallback ? MixedEvidence : evidence);
    }

    private static (double Bed, double Confidence) BedAt(List<Frame> window, List<(double Start, double End)> words, bool hasWords, double floor)
    {
        if (window.Count < MinGapFrames)
            return (0, 0);

        List<Frame> gap = hasWords
            ? window.Where(f => !words.Exists(w => f.TimeSec + 0.016 > w.Start && f.TimeSec - 0.016 < w.End)).ToList()
            : [];
        if (gap.Count < MinGapFrames)
            gap = window.OrderBy(f => f.Db).Take(Math.Max(MinGapFrames, (int)(window.Count * DipShare))).ToList();

        double gapLevel = Percentile(gap.Select(f => f.Db), 0.25);
        double gapFlatness = Median(gap.Select(f => f.Flatness));
        double gapSpread = Percentile(gap.Select(f => f.Db), 0.5) - Percentile(gap.Select(f => f.Db), 0.1);
        bool gapBed = gapLevel >= floor + BedGapAboveFloorDb && gapFlatness <= BedMaxFlatness && gapSpread <= BedMaxGapSpreadDb;

        double lowLevel = Median(window.Select(f => f.LowDb));
        double highLevel = Median(window.Select(f => f.HighDb));
        bool lowBed = lowLevel >= floor + BedGapAboveFloorDb && Spread(window.Select(f => f.LowDb)) <= BandMaxSpreadDb;
        bool highBed = highLevel >= floor + BedGapAboveFloorDb && Spread(window.Select(f => f.HighDb)) <= BandMaxSpreadDb;

        if (gapBed)
            return (1, Math.Clamp(0.5 + (gapLevel - floor - BedGapAboveFloorDb) / 40, 0.4, 1.0));
        if (lowBed || highBed)
            return (1, 0.5);
        return (0, 0);
    }

    private static (double Speech, double Confidence) WordSpeechAt(List<(double Start, double End)> words, int second)
    {
        double covered = words.Sum(w => Math.Max(0, Math.Min(w.End, second + 1) - Math.Max(w.Start, second)));
        bool speaks = covered >= WordCoverageMin;
        return (speaks ? 1 : 0, speaks ? Math.Clamp(0.6 + covered * 0.4, 0.6, 1.0) : 1.0);
    }

    private static (double Speech, double Confidence) AcousticSpeechAt(List<Frame> second, double floor)
    {
        if (second.Count < 10)
            return (0, 0);
        List<double> voice = second.Select(f => f.VoiceDb).OrderBy(v => v).ToList();
        double high = voice[(int)(voice.Count * 0.9)];
        double low = voice[(int)(voice.Count * 0.15)];
        double middle = (high + low) / 2;
        int crossings = 0;
        for (int i = 1; i < second.Count; i++)
        {
            if (second[i - 1].VoiceDb < middle && second[i].VoiceDb >= middle)
                crossings++;
        }

        bool speaks = high >= floor + 15 && high - low >= SpeechMinRangeDb && crossings is >= 2 and <= 9;
        return (speaks ? 1 : 0, speaks ? Math.Clamp(0.4 + (high - low - SpeechMinRangeDb) / 30, 0.4, 0.8) : 0.5);
    }

    private static bool[] Settle(double[] raw)
    {
        int n = raw.Length;
        double[] smooth = new double[n];
        for (int s = 0; s < n; s++)
            smooth[s] = Enumerable.Range(Math.Max(0, s - 1), Math.Min(n, s + 2) - Math.Max(0, s - 1)).Average(i => raw[i]);

        bool[] on = new bool[n];
        bool state = false;
        for (int s = 0; s < n; s++)
        {
            state = state ? smooth[s] > 0.4 : smooth[s] >= 0.6;
            on[s] = state;
        }

        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            for (int s = 0; s < n;)
            {
                int end = s + 1;
                while (end < n && on[end] == on[s])
                    end++;
                bool edge = s == 0 || end == n;
                if (end - s < MinSpanSec && !edge)
                {
                    for (int i = s; i < end; i++)
                        on[i] = !on[s];
                    changed = true;
                }

                s = end;
            }

            if (!changed)
                break;
        }

        return on;
    }

    private static void MergeShortLabelRuns(string[] labels, double[] confidence)
    {
        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            for (int s = 0; s < labels.Length;)
            {
                int end = s + 1;
                while (end < labels.Length && labels[end] == labels[s])
                    end++;
                if (end - s < MinSpanSec && (s > 0 || end < labels.Length))
                {
                    int before = s > 0 ? RunLength(labels, s - 1, -1) : -1;
                    int after = end < labels.Length ? RunLength(labels, end, 1) : -1;
                    int source = before >= after ? s - 1 : end;
                    for (int i = s; i < end; i++)
                    {
                        labels[i] = labels[source];
                        confidence[i] = Math.Min(confidence[source], LowConfidence + 0.1);
                    }

                    changed = true;
                }

                s = end;
            }

            if (!changed)
                break;
        }
    }

    private static int RunLength(string[] labels, int at, int direction)
    {
        int length = 1;
        for (int i = at + direction; i >= 0 && i < labels.Length && labels[i] == labels[at]; i += direction)
            length++;
        return length;
    }

    private static List<(double Start, double End)> MergedWords(IReadOnlyList<AudioWordTime>? words)
    {
        List<(double Start, double End)> merged = [];
        if (words is null)
            return merged;
        foreach (AudioWordTime w in words.Where(w => double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec) && w.EndSec >= w.StartSec).OrderBy(w => w.StartSec))
        {
            if (merged.Count > 0 && w.StartSec - merged[^1].End < MergeWordGapSec)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, w.EndSec));
            else
                merged.Add((w.StartSec, w.EndSec));
        }

        return merged;
    }

    private static List<Frame> Frames(float[] samples, int sampleRate)
    {
        List<Frame> frames = [];
        double[] window = new double[FftSize];
        for (int i = 0; i < FftSize; i++)
            window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
        double binHz = (double)sampleRate / FftSize;
        double[] re = new double[FftSize];
        double[] im = new double[FftSize];
        int hop = (int)Math.Round(sampleRate * 0.05);
        for (int start = 0; start + FftSize <= samples.Length; start += hop)
        {
            double sumSquares = 0;
            for (int i = 0; i < FftSize; i++)
            {
                double v = samples[start + i];
                sumSquares += v * v;
                re[i] = v * window[i];
                im[i] = 0;
            }

            Fft(re, im);
            double windowPower = window.Sum(w => w * w);
            double[] power = new double[FftSize / 2];
            for (int k = 0; k < power.Length; k++)
                power[k] = (re[k] * re[k] + im[k] * im[k]) * 2 / (windowPower * FftSize) + 1e-18;

            double db = ToDb(sumSquares / FftSize);
            frames.Add(new(
                (start + FftSize / 2.0) / sampleRate,
                db,
                Flatness(power, (int)(GapLowHz / binHz), (int)(GapHighHz / binHz)),
                ToDb(BandPower(power, 1, (int)(LowBandMaxHz / binHz))),
                ToDb(BandPower(power, (int)(HighBandMinHz / binHz), power.Length - 1)),
                ToDb(BandPower(power, (int)(VoiceLowHz / binHz), (int)(VoiceHighHz / binHz)))));
        }

        return frames;
    }

    private static double BandPower(double[] power, int from, int to)
    {
        double sum = 0;
        for (int k = Math.Max(0, from); k <= Math.Min(power.Length - 1, to); k++)
            sum += power[k];
        return sum;
    }

    private static double Flatness(double[] power, int from, int to)
    {
        double logSum = 0;
        double sum = 0;
        int count = 0;
        for (int k = from; k <= to && k < power.Length; k++)
        {
            logSum += Math.Log(power[k]);
            sum += power[k];
            count++;
        }

        return count == 0 ? 1 : Math.Exp(logSum / count) / (sum / count);
    }

    private static double ToDb(double meanSquare) => 10 * Math.Log10(Math.Max(meanSquare, 1e-12));

    private static double Median(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static double Percentile(IEnumerable<double> values, double share)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(sorted.Length * share))];
    }

    private static double Spread(IEnumerable<double> values)
    {
        double[] sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[(int)(sorted.Length * 0.9)] - sorted[(int)(sorted.Length * 0.1)];
    }

    private static void Fft(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double angle = -2 * Math.PI / len;
            double wr = Math.Cos(angle);
            double wi = Math.Sin(angle);
            for (int i = 0; i < n; i += len)
            {
                double cr = 1;
                double ci = 0;
                for (int k = 0; k < len / 2; k++)
                {
                    int a = i + k;
                    int b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci;
                    double ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr;
                    im[b] = im[a] - ti;
                    re[a] += tr;
                    im[a] += ti;
                    double next = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = next;
                }
            }
        }
    }
}
