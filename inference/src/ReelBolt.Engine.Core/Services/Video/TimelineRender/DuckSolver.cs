using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// S14: derives the voice-over duck from the program's words, the way the render plan's <c>DialogueGate</c> does. With
/// <c>settings.program.voiceOverMode</c> of <c>duckDialogue</c> (attenuate the dialogue to <c>duckDepth</c> under each voice line,
/// ramped by <c>duckRamp</c>) or <c>replaceDialogue</c> (mute it), every dialogue track gets <c>Track.Duck</c> keys derived from the
/// CURRENT voice-over clips, so a moved line moves its duck (the keys are derived on every render and never stored). A dialogue track
/// that already carries an authored duck (keys or a static value) keeps it: the solver only fills a track that has none. Voice windows are sorted and merged when they overlap or abut
/// (so dialogue never comes back up mid-line); the ramps sit INSIDE the window (never longer than half of it); the gain interpolates
/// linearly in gain, written as dB keys sampled eight times per ramp, and a mute ends at the document's -60 dB floor, which the mix
/// turns into true silence. <c>overMusic</c>, an absent word, and a document with no voice-over clips are identity.
/// Voice-over tracks are the audio tracks named <c>Voice…</c> (what the shadow fold names them); music and sound-effect tracks
/// (<c>Music…</c>, <c>Sfx…</c>) are never ducked here (the music bed has its own ducking). Pure and deterministic.
/// </summary>
public static class DuckSolver
{
    public const string VoicePrefix = "Voice";

    /// <summary>The dB at or below which a duck key means true silence in the mix.</summary>
    public const double MuteDb = -60.0;

    private const int RampSteps = 8;

    /// <summary>The render warning code for voice lines the duck could not cover within the key cap.</summary>
    public const string UncoveredWarning = "duck_window_cap";

    /// <summary>The document with its derived ducks, and how many merged voice windows past the key cap got none.</summary>
    public sealed record Solution(EditTimeline Document, int UncoveredWindows);

    public static EditTimeline Apply(EditTimeline document) => Solve(document).Document;

    public static Solution Solve(EditTimeline document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ProgramIntent? program = document.Settings.Program;
        if (program?.VoiceOverMode is not ("duckDialogue" or "replaceDialogue")) return new Solution(document, 0);

        bool anySolo = SegmentPlanner.AnySolo(document);
        List<(long Start, long End)> windows = Merge([.. document.Tracks
            .Where(t => IsVoice(t) && SegmentPlanner.IsAudible(t, anySolo))
            .SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.Enabled && c.RecordOut > c.RecordIn)
            .Select(c => (c.RecordIn, c.RecordOut))]);
        if (windows.Count == 0) return new Solution(document, 0);

        double fps = document.Settings.Rate is { Den: > 0, Num: > 0 } r ? r.Num / (double)r.Den : 30.0;
        double floorGain = program.VoiceOverMode == "replaceDialogue" ? 0.0 : Math.Pow(10, DuckWords.DepthDb(program.DuckDepth) / 20.0);
        long ramp = Math.Max(1, (long)Math.Round(DuckWords.RampMs(program.DuckRamp) / 1000.0 * fps, MidpointRounding.AwayFromZero));

        List<Keyframe<double>> keys = [];
        void Add(long frame, double gain)
        {
            if (keys.Count > 0 && frame <= keys[^1].Frame) frame = keys[^1].Frame + 1;
            double db = gain <= 0 ? MuteDb : Math.Max(MuteDb, Math.Round(20 * Math.Log10(gain), 3));
            keys.Add(new Keyframe<double>(frame, db, InterpKind.Linear));
        }

        // Under the key cap every window gets the full eight samples per ramp; with many lines the samples are coarsened (down to the two
        // ends of each ramp) so every line is still ducked; only past four keys per line are the last lines left unducked, and counted.
        int coverable = Math.Min(windows.Count, EditTimelineValidator.MaxDenseKeyframes / 4);
        int sampleBudget = Math.Max(1, EditTimelineValidator.MaxDenseKeyframes / (2 * Math.Max(1, coverable)) - 1);
        int perRamp = Math.Min(RampSteps, sampleBudget);
        foreach ((long start, long end) in windows.Take(coverable))
        {
            long edge = Math.Min(ramp, Math.Max(1, (end - start) / 2));
            int steps = (int)Math.Min(perRamp, edge); // never more samples than frames, so no two keys share a frame
            for (int j = 0; j <= steps; j++)
            {
                double u = j / (double)steps;
                Add(start + (long)Math.Round(edge * u), 1 - (1 - floorGain) * u);
            }

            for (int j = 0; j <= steps; j++)
            {
                double u = 1 - j / (double)steps;
                Add(end - edge + (long)Math.Round(edge * j / (double)steps), 1 - (1 - floorGain) * u);
            }
        }

        Keyframed<double> duck = new(0, keys);
        EditTimeline solved = document with { Tracks = [.. document.Tracks.Select(t => IsDialogue(t) && !HasAuthoredDuck(t) ? t with { Duck = duck } : t)] };
        return new Solution(solved, windows.Count - coverable);
    }

    private static bool HasAuthoredDuck(Track t) => t.Duck is { } d && (d.Keys is { Count: > 0 } || d.Value != 0);

    /// <summary>Sorts the windows and merges the ones that overlap or abut.</summary>
    internal static List<(long Start, long End)> Merge(List<(long Start, long End)> windows)
    {
        List<(long Start, long End)> merged = [];
        foreach ((long start, long end) in windows.OrderBy(w => w.Start))
        {
            if (merged.Count > 0 && start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else merged.Add((start, end));
        }

        return merged;
    }

    private static bool IsVoice(Track t) => t.Kind == TrackKind.Audio && t.Name.StartsWith(VoicePrefix, StringComparison.Ordinal);

    /// <summary>An audio track that carries the cut's own dialogue: not a voice-over, music or sound-effect track, and not empty.</summary>
    public static bool IsDialogue(Track t) =>
        t.Kind == TrackKind.Audio && !t.Name.StartsWith(VoicePrefix, StringComparison.Ordinal)
        && !t.Name.StartsWith("Music", StringComparison.Ordinal) && !t.Name.StartsWith("Sfx", StringComparison.Ordinal)
        && t.Items.Count > 0;
}
