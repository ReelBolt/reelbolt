namespace ReelBolt.Shared.Analysis;

/// <summary>The named boundary types of the <c>transitions</c> kind.</summary>
public static class TransitionTypes
{
    public const string Cut = "cut";
    public const string Dissolve = "dissolve";
    public const string FadeIn = "fade-in";
    public const string FadeOut = "fade-out";
    public const string DipToBlack = "dip-to-black";
    public const string DipToWhite = "dip-to-white";
    public const string Flash = "flash";
    public const string Wipe = "wipe";
    public const string Whip = "whip";
    public const string Unknown = "unknown";
}

/// <summary>What a boundary does to the shot list.</summary>
public enum TransitionEffect
{
    Split,
    None,
    TrimHead,
    TrimTail,
}

/// <summary>
/// One boundary found between frames. <see cref="FirstFrame"/> is the last frame that still shows the outgoing picture and
/// <see cref="LastFrame"/> the first frame that shows the incoming one, so a cut is two adjacent frames and a dissolve spans the blend.
/// </summary>
public sealed record TransitionCandidate(
    string Type,
    int FirstFrame,
    int LastFrame,
    double Confidence,
    TransitionEffect Effect,
    IReadOnlyDictionary<string, double> Evidence,
    string? Note = null);

/// <summary>An inclusive frame range of one shot.</summary>
public readonly record struct TransitionShotFrames(int StartFrame, int EndFrame);

/// <summary>The boundaries and the shots of one clip, in frames.</summary>
public sealed record TransitionAnalysis(int FrameCount, IReadOnlyList<TransitionCandidate> Boundaries, IReadOnlyList<TransitionShotFrames> Shots);

/// <summary>
/// Finds and types the shot boundaries of a clip from its decoded thumbnails, one 32x18 grey picture per decoded frame, in decode order.
/// Every frame number is an index into that sequence. Every threshold is a ratio or a physical quantity, never a value fitted to one film;
/// the reason for each is on its constant and in docs/analysis-engine.md.
/// </summary>
public static partial class TransitionTyper
{
    public const int ThumbWidth = 32;
    public const int ThumbHeight = 18;
    public const int ThumbPixels = ThumbWidth * ThumbHeight;
    public const int HistogramBins = 16;

    /// <summary>A cut moves at least this share of full scale between two adjacent frames; codec noise on a downscaled thumbnail stays far below it.</summary>
    public const double CutFloor = 0.06;

    /// <summary>
    /// Below <see cref="CutFloor"/> a jump cut inside a static shot (a punch-in, a posture change) is still a cut when it is an isolated
    /// spike: at least this share of full scale (5 grey levels over the whole thumbnail, above compression noise), this many times the
    /// quiet local median and this many times every step within three frames.
    /// </summary>
    public const double SubtleCutFloor = 0.02;

    public const double SubtleSpikeRatio = 6.0;

    public const double SubtleIsolation = 3.0;

    /// <summary>A cut stands out from the local step size by this factor, so sustained camera motion is never a cut.</summary>
    public const double SpikeRatio = 3.0;

    /// <summary>A cut is quiet on at least one side: a step no larger than twice both its neighbours is one frame of a ramp, not a cut.</summary>
    public const double CutIsolation = 2.0;

    /// <summary>A step whose histogram barely moved is motion unless it is overwhelmingly large.</summary>
    public const double CutHistogramFloor = 0.02;

    public const double CutOverwhelmingStep = 0.2;

    /// <summary>The shortest shot a viewer reads as a shot: a shorter run between two changes is one effect.</summary>
    public const double MinShotSec = 0.2;

    /// <summary>The longest gradual transition: past this a change is a sustained scene change, not an edit effect.</summary>
    public const double MaxTransitionSec = 2.0;

    public const int MinTransitionSteps = 3;

    /// <summary>A gradual step is any step this far above the local baseline.</summary>
    public const double StepRatio = 1.6;

    /// <summary>A gradual step is at least this large, above thumbnail noise.</summary>
    public const double StepFloor = 0.006;

    /// <summary>A gradual transition changes the picture at least this much end to end.</summary>
    public const double EndpointFloor = 0.08;

    /// <summary>End-to-end change over the sum of the steps: a blend adds up coherently, motion that wanders does not.</summary>
    public const double CoherenceFloor = 0.5;

    /// <summary>A blend of two different pictures moves the histogram; a pan does not.</summary>
    public const double EndpointHistogramFloor = 0.10;

    /// <summary>Mean luma (0-255) at or below which a frame is read as black, and at or above which as white.</summary>
    public const double DarkLuma = 24;

    public const double BrightLuma = 231;

    public const double FadeLumaGap = 40;

    /// <summary>The longest still black or white held between a fade out and the fade in that makes it one dip.</summary>
    public const double MaxDipHoldSec = 1.5;

    /// <summary>The spread of mid-transition progress across the pixels that differ: a uniform blend is tight, a wipe splits into done and not done.</summary>
    public const double WipeProgressSpread = 0.3;

    public const int WipeMinPixels = 24;
    public const int WipeSignificantDelta = 32;

    /// <summary>A flash gives the picture back: the frames either side of it differ by at most this share of the flash's own steps.</summary>
    public const double FlashReturnShare = 0.5;

    public static TransitionAnalysis Analyse(ReadOnlySpan<byte> thumbs, double fps)
    {
        int count = thumbs.Length / ThumbPixels;
        if (count == 0)
        {
            return new TransitionAnalysis(0, [], []);
        }

        if (count < 2 || fps <= 0)
        {
            return new TransitionAnalysis(count, [], [new TransitionShotFrames(0, count - 1)]);
        }

        Signals signals = Signals.Measure(thumbs, count);
        int minShot = Math.Max(2, (int)Math.Round(MinShotSec * fps));
        int maxTransition = Math.Max(MinTransitionSteps, (int)Math.Round(MaxTransitionSec * fps));

        List<TransitionCandidate> found = [];
        bool[] masked = new bool[count];
        FindCuts(signals, fps, minShot, found, masked);
        FindGradual(signals, fps, maxTransition, minShot, masked, found);

        List<TransitionCandidate> merged = MergeDips(found, signals, fps);
        List<TransitionCandidate> settled = Settle(merged, minShot);
        return new TransitionAnalysis(count, settled, BuildShots(settled, count));
    }

    internal sealed class Signals
    {
        public int Count;
        public byte[] Pixels = [];
        public float[] Step = [];
        public float[] Mean = [];
        public float[] Histogram = [];

        public static Signals Measure(ReadOnlySpan<byte> thumbs, int count)
        {
            Signals s = new()
            {
                Count = count,
                Pixels = thumbs[..(count * ThumbPixels)].ToArray(),
                Step = new float[count],
                Mean = new float[count],
                Histogram = new float[count * HistogramBins],
            };
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> frame = s.Frame(i);
                long sum = 0;
                for (int k = 0; k < ThumbPixels; k++)
                {
                    sum += frame[k];
                    s.Histogram[i * HistogramBins + (frame[k] >> 4)]++;
                }

                s.Mean[i] = sum / (float)ThumbPixels;
                for (int b = 0; b < HistogramBins; b++)
                {
                    s.Histogram[i * HistogramBins + b] /= ThumbPixels;
                }

                if (i > 0)
                {
                    s.Step[i] = (float)s.Distance(i - 1, i);
                }
            }

            return s;
        }

        public ReadOnlySpan<byte> Frame(int i) => Pixels.AsSpan(i * ThumbPixels, ThumbPixels);

        public double Distance(int a, int b)
        {
            ReadOnlySpan<byte> x = Frame(a);
            ReadOnlySpan<byte> y = Frame(b);
            long sum = 0;
            for (int k = 0; k < ThumbPixels; k++)
            {
                sum += Math.Abs(x[k] - y[k]);
            }

            return sum / (255.0 * ThumbPixels);
        }

        public double HistogramDistance(int a, int b)
        {
            double sum = 0;
            for (int k = 0; k < HistogramBins; k++)
            {
                sum += Math.Abs(Histogram[a * HistogramBins + k] - Histogram[b * HistogramBins + k]);
            }

            return sum / 2;
        }
    }

    internal static double MedianAround(float[] values, bool[] masked, int centre, int half, int excludeHalf)
    {
        Span<float> window = stackalloc float[Math.Min(2 * half + 1, 512)];
        int n = 0;
        int lo = Math.Max(1, centre - half);
        int hi = Math.Min(values.Length - 1, centre + half);
        for (int j = lo; j <= hi && n < window.Length; j++)
        {
            if (Math.Abs(j - centre) <= excludeHalf || masked[j])
            {
                continue;
            }

            window[n++] = values[j];
        }

        if (n == 0)
        {
            return 0;
        }

        window[..n].Sort();
        return window[n / 2];
    }

    internal static double Round(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    internal static Dictionary<string, double> Evidence(params (string Key, double Value)[] measures) =>
        measures.ToDictionary(m => m.Key, m => Round(m.Value), StringComparer.Ordinal);
}
