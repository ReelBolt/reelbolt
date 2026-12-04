using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The gain of the music bed as the compile resolved it, as the clip's own gain: the dipped level everywhere except over the lift windows, where it
/// rises to the bed level with a linear ramp at each edge (the compile's own expression), written as dB keys on whole frames sampled along each ramp.
/// Pure and deterministic.
/// </summary>
public static class MusicBedKeys
{
    private const int MaxRampSamples = 16;

    /// <summary>The gain, or null when the windows need more keys than a clip may hold (the caller refuses by name). No window gives the dipped level alone.</summary>
    public static Keyframed<double>? Build(AnchorMusicBed bed, double fps)
    {
        double duck = Math.Pow(10, bed.DuckGainDb / 20.0), top = Math.Pow(10, bed.BedGainDb / 20.0);
        if (bed.LiftWindows.Count == 0 || fps <= 0) return new Keyframed<double>(Math.Round(bed.DuckGainDb, 3));

        double ramp = Math.Max(0.01, bed.RampSec);
        int perRamp = Math.Min(MaxRampSamples, Math.Max(1, EditTimelineValidator.MaxKeyframes / (2 * bed.LiftWindows.Count) - 1));
        if (bed.LiftWindows.Count * 2 * (perRamp + 1) + 1 > EditTimelineValidator.MaxKeyframes) return null;

        SortedSet<long> frames = [0];
        foreach (AnchorWindow w in bed.LiftWindows)
        {
            double r = Math.Min(ramp, Math.Max(0.001, (w.EndSec - w.StartSec) / 2));
            for (int j = 0; j <= perRamp; j++)
            {
                double u = j / (double)perRamp;
                frames.Add(Math.Max(0, Whole(w.StartSec + r * u, fps)));
                frames.Add(Math.Max(0, Whole(w.EndSec - r + r * u, fps)));
            }
        }

        List<Keyframe<double>> keys = [];
        foreach (long frame in frames)
        {
            double lift = LiftAt(bed.LiftWindows, ramp, frame / fps);
            double gain = duck + (top - duck) * lift;
            keys.Add(new Keyframe<double>(frame, Math.Round(20 * Math.Log10(Math.Max(gain, 1e-5)), 3), InterpKind.Linear));
        }

        return new Keyframed<double>(Math.Round(bed.DuckGainDb, 3), keys);
    }

    private static long Whole(double seconds, double fps) => (long)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);

    private static double LiftAt(IReadOnlyList<AnchorWindow> windows, double ramp, double t)
    {
        double best = 0;
        foreach (AnchorWindow w in windows)
        {
            double up = Math.Clamp((t - w.StartSec) / ramp, 0, 1), down = Math.Clamp((w.EndSec - t) / ramp, 0, 1);
            best = Math.Max(best, up * down);
        }

        return best;
    }
}
