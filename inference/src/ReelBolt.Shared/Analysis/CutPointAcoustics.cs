namespace ReelBolt.Shared.Analysis;

/// <summary>A dip in the envelope, measured against the level around it, not against a fixed floor.</summary>
internal sealed record AcousticDip(double TimeSec, double StartSec, double EndSec, double WidthMs, double DipDb);

internal sealed class AcousticMap
{
    private readonly float[] _db;
    private readonly int[] _runStart;
    private readonly int[] _runEnd;

    private AcousticMap(double hopSec, float[] db, int[] runStart, int[] runEnd, List<AcousticDip> dips)
    {
        HopSec = hopSec;
        _db = db;
        _runStart = runStart;
        _runEnd = runEnd;
        Dips = dips;
    }

    public double HopSec { get; }

    public IReadOnlyList<AcousticDip> Dips { get; }

    public int Length => _db.Length;

    public static AcousticMap? Build(CutPointEnvelope envelope)
    {
        int n = envelope.Db.Count;
        if (n == 0 || !(envelope.HopSec > 0) || !double.IsFinite(envelope.HopSec))
        {
            return null;
        }

        float[] db = new float[n];
        for (int i = 0; i < n; i++)
        {
            float v = envelope.Db[i];
            db[i] = float.IsFinite(v) ? v : -120f;
        }

        float[] surround = Surround(db);
        bool[] inDip = new bool[n];
        for (int i = 0; i < n; i++)
        {
            inDip[i] = surround[i] >= CutPointWeights.SignalFloorDb && surround[i] - db[i] >= CutPointWeights.MinDipDb;
        }

        int minHops = (int)Math.Ceiling(CutPointWeights.MinWidthMs / 1000.0 / envelope.HopSec);
        bool[] real = new bool[n];
        List<AcousticDip> dips = [];
        int pos = 0;
        while (pos < n)
        {
            if (!inDip[pos])
            {
                pos++;
                continue;
            }

            int first = pos;
            while (pos < n && inDip[pos])
            {
                pos++;
            }

            int last = pos - 1;
            if (last - first + 1 < minHops)
            {
                continue;
            }

            for (int i = first; i <= last; i++)
            {
                real[i] = true;
            }

            dips.Add(Describe(db, surround, first, last, envelope.HopSec));
        }

        int[] runStart = new int[n];
        int[] runEnd = new int[n];
        int p = 0;
        while (p < n)
        {
            if (real[p])
            {
                runStart[p] = -1;
                runEnd[p] = -1;
                p++;
                continue;
            }

            int s = p;
            while (p < n && !real[p])
            {
                p++;
            }

            for (int i = s; i < p; i++)
            {
                runStart[i] = s;
                runEnd[i] = p - 1;
            }
        }

        return new AcousticMap(envelope.HopSec, db, runStart, runEnd, dips);
    }

    public int HopAt(double timeSec) => Math.Clamp((int)Math.Floor(timeSec / HopSec), 0, Length - 1);

    public bool IsActive(int hop) => _runStart[hop] >= 0;

    public (int Start, int End) RunAt(int hop) => (_runStart[hop], _runEnd[hop]);

    public float DbAt(int hop) => _db[hop];

    private static float[] Surround(float[] db)
    {
        int n = db.Length;
        int stride = CutPointWeights.SurroundStrideHops;
        int half = CutPointWeights.SurroundHalfWindowHops;
        int samples = (n + stride - 1) / stride;
        float[] sampled = new float[samples];
        float[] window = new float[(2 * half) + 1];
        for (int k = 0; k < samples; k++)
        {
            int centre = Math.Min(n - 1, (k * stride) + (stride / 2));
            int from = Math.Max(0, centre - half);
            int to = Math.Min(n - 1, centre + half);
            int count = to - from + 1;
            Array.Copy(db, from, window, 0, count);
            Array.Sort(window, 0, count);
            sampled[k] = window[(int)(CutPointWeights.SurroundPercentile * (count - 1))];
        }

        float[] result = new float[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = sampled[i / stride];
        }

        return result;
    }

    private static AcousticDip Describe(float[] db, float[] surround, int first, int last, double hop)
    {
        float min = float.MaxValue;
        for (int i = first; i <= last; i++)
        {
            min = Math.Min(min, db[i]);
        }

        List<int> bottom = [];
        for (int i = first; i <= last; i++)
        {
            if (db[i] <= min + CutPointWeights.BottomToleranceDb)
            {
                bottom.Add(i);
            }
        }

        int at = bottom[bottom.Count / 2];
        double depth = Math.Min(CutPointWeights.MaxDipDb, surround[at] - db[at]);
        return new AcousticDip(
            Math.Round((at + 0.5) * hop, 3),
            Math.Round(first * hop, 3),
            Math.Round((last + 1) * hop, 3),
            Math.Round((last - first + 1) * hop * 1000),
            Math.Round(depth));
    }
}
