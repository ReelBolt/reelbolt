using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The duck keys of the cut's own sound that reproduce the compile's dialogue gate: the gain is the compile's own expression (the product,
/// over every merged window, of <c>1-(1-g)*min(1,max(0,(t-a)/r))*min(1,max(0,(b-t)/r))</c>, with a mute window's g at 0 and the ramp never
/// longer than half a window), evaluated on whole frames and written as dB keys sampled along each ramp. A key is on a whole frame, so an
/// edge differs from the compile's by at most half a frame. Pure and deterministic.
/// </summary>
public static class DialogueGateKeys
{
    private const int MaxRampSamples = 8;

    /// <summary>The keys, or null when the windows need more keys than a track may hold (the caller refuses by name). Null windows give an empty key list.</summary>
    public static Keyframed<double>? Build(AnchorDialogueGate gate, double fps)
    {
        List<(double Start, double End, double Gain)> windows = [];
        double duckGain = Math.Clamp(Math.Pow(10, gate.DuckGainDb / 20.0), 0.0, 1.0);
        foreach (AnchorWindow w in Merge(gate.MuteWindows)) windows.Add((w.StartSec, w.EndSec, 0.0));
        foreach (AnchorWindow w in Merge(gate.DuckWindows)) windows.Add((w.StartSec, w.EndSec, duckGain));
        if (windows.Count == 0 || fps <= 0) return new Keyframed<double>(0);

        double ramp = Math.Clamp(gate.RampMs, 0, 1000) / 1000.0;
        int perRamp = Math.Min(MaxRampSamples, Math.Max(1, EditTimelineValidator.MaxDenseKeyframes / (2 * windows.Count) - 1));
        if (windows.Count * (ramp > 0 ? 2 * (perRamp + 1) : 4) > EditTimelineValidator.MaxDenseKeyframes) return null;

        SortedSet<long> frames = [];
        foreach ((double start, double end, _) in windows)
        {
            if (ramp <= 0)
            {
                long a = Whole(start, fps), b = Whole(end, fps);
                foreach (long f in new[] { a - 1, a, b - 1, b }) frames.Add(Math.Max(0, f));
                continue;
            }

            double r = Ramp(ramp, start, end);
            for (int j = 0; j <= perRamp; j++)
            {
                double u = j / (double)perRamp;
                frames.Add(Math.Max(0, Whole(start + r * u, fps)));
                frames.Add(Math.Max(0, Whole(end - r + r * u, fps)));
            }
        }

        List<Keyframe<double>> keys = [];
        foreach (long frame in frames)
        {
            double gain = GainAt(windows, ramp, frame / fps);
            double db = gain <= 0 ? DuckSolverMuteDb : Math.Max(DuckSolverMuteDb, Math.Round(20 * Math.Log10(gain), 3));
            keys.Add(new Keyframe<double>(frame, db, InterpKind.Linear));
        }

        return new Keyframed<double>(0, keys);
    }

    private const double DuckSolverMuteDb = -60.0;

    private static long Whole(double seconds, double fps) => (long)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);

    private static double Ramp(double ramp, double start, double end) => Math.Min(ramp, Math.Max(0.001, (end - start) / 2));

    private static double GainAt(List<(double Start, double End, double Gain)> windows, double ramp, double t)
    {
        double gain = 1;
        foreach ((double a, double b, double g) in windows)
        {
            if (ramp <= 0)
            {
                if (t >= a && t < b) gain *= g;
                continue;
            }

            double r = Ramp(ramp, a, b);
            double depth = Math.Min(1, Math.Max(0, (t - a) / r)) * Math.Min(1, Math.Max(0, (b - t) / r));
            gain *= 1 - (1 - g) * depth;
        }

        return gain;
    }

    private static List<AnchorWindow> Merge(IReadOnlyList<AnchorWindow> windows)
    {
        List<AnchorWindow> merged = [];
        foreach (AnchorWindow w in windows.Where(w => double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec) && w.EndSec > w.StartSec)
            .Select(w => new AnchorWindow(Math.Max(0, w.StartSec), w.EndSec)).OrderBy(w => w.StartSec))
        {
            if (merged.Count > 0 && w.StartSec <= merged[^1].EndSec) merged[^1] = new AnchorWindow(merged[^1].StartSec, Math.Max(merged[^1].EndSec, w.EndSec));
            else merged.Add(w);
        }

        return merged;
    }
}
