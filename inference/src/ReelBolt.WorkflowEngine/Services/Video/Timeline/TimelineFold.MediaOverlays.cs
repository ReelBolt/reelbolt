using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The media-overlay family: a picture or video the compile placed over the film is a media clip with an overlay over its window.</summary>
public sealed partial class TimelineFold
{
    /// <summary>The most clips one looping overlay becomes (a very short clip over a long window is refused by name, not unrolled without bound).</summary>
    internal const int MaxOverlayLoopClips = 400;

    /// <summary>
    /// PlaceOverlay [overlayId]: the content file as a media clip over the overlay's program window, with the compile's form, anchor, size and
    /// opacity. A video shorter than its window that loops is laid end to end, each cycle from the start of the content, as the compile loops
    /// its input; one that plays once stops at its own end, and the film shows through after it. Every number is the compile's kept record's.
    /// </summary>
    private Step CompilePlaceOverlay(EditTimeline document, TimelineAction action, string key)
    {
        string id = action.Ids.FirstOrDefault() ?? "";
        if (anchors.MediaOverlay(id) is not { } look || anchors.Asset(id) is not { } asset) return Step.Fail(TimelineDropReason.PartMissing);
        if (anchors.Resolve(id) is null) return Step.Fail(TimelineDropReason.AnchorCutAway);
        if (!EditTimelineValidator.OverlayForms.Contains(look.Form) || !EditTimelineValidator.TextPositions.Contains(look.Anchor)
            || !EditTimelineValidator.OverlayAudioWords.Contains(look.Audio)
            || !double.IsFinite(look.Size) || look.Size <= 0 || look.Size > 1 || !double.IsFinite(look.Opacity) || look.Opacity is < 0 or > 1)
            return Step.Fail(TimelineDropReason.SettingRejected);

        if (!double.IsFinite(look.SafeMargin) || look.SafeMargin is < 0 or > 0.15) return Step.Fail(TimelineDropReason.SettingRejected);

        MediaOverlay overlay = new(look.Form, look.Anchor, look.Size, look.Opacity, look.Audio, look.SafeMargin);
        // An inset's hairline border is the compile's whole pixels, written as the fraction of the canvas width the clip border takes; the
        // renderer rounds it back to the same pixels. A card has none.
        ClipBorder? border = look.Form == "pictureInPicture" && look.Border is "light" or "dark" && look.CanvasWidth > 0 && look.CanvasHeight > 0
            ? new ClipBorder(MediaOverlayFilterBuilder.BorderPixels(look.CanvasHeight) / (double)look.CanvasWidth, look.Border == "light" ? "#FFFFFF" : "#000000")
            : null;
        Keyframed<double>? gain = look.Audio == "keep" && look.GainDb != 0 ? new Keyframed<double>(look.GainDb) : null;

        // The window in program frames, as the compile's own stage shows it (measured against its overlay filter): the picture's first frame is
        // the first frame at or after the window's start second, and its last is the frame before the last frame at or before the end second,
        // so the frames are [ceil(start * rate), floor(end * rate)).
        double fps = Fps(document);
        long start = (long)Math.Ceiling((look.StartSec * fps) - 1e-6), end = (long)Math.Floor((look.EndSec * fps) + 1e-6);
        if (Find(document, VideoTrack) is not null && ProgramEnd(document) is > 0 and var programEnd) end = Math.Min(end, programEnd);
        if (end <= start) return Step.Fail(TimelineDropReason.AnchorCutAway);

        // The cycles of the content inside the window: one, or one per loop of the content when it is a video that loops. The compile loops
        // the input stream (stream_loop) and sets each of its frames at the content's own clock, so loop k starts k times the content's
        // duration after the window's start, rounded to a program frame as the compile's frame-rate conversion rounds it: a cycle is not a
        // whole number of program frames when the content's rate is not the film's, and the starts must not drift with a rounded cycle length.
        double contentSec = look.IsVideo && look.ContentDurationSec is > 0 ? look.ContentDurationSec.Value : 0;
        List<(long In, long Out)> cycles = [];
        if (contentSec == 0 || end - start <= contentSec * fps - 1e-6) cycles.Add((start, end));
        else if (look.PlayOnce) cycles.Add((start, Math.Min(end, start + (long)Math.Ceiling((contentSec * fps) - 1e-6))));
        else
        {
            if ((end - start) / (contentSec * fps) > MaxOverlayLoopClips) return Step.Fail(TimelineDropReason.PartMissing);
            for (int k = 0; ; k++)
            {
                long at = start + (long)Math.Round(k * contentSec * fps, MidpointRounding.AwayFromZero);
                if (at >= end) break;
                long nextStart = start + (long)Math.Round((k + 1) * contentSec * fps, MidpointRounding.AwayFromZero);
                cycles.Add((at, Math.Min(end, nextStart)));
            }
        }

        // A card that mutes the film's sound silences everything the program mix carries across its window (as the compile's last mix stage
        // does): each audio track's fader goes to the mute floor with a 50 ms edge each side. It is done before the overlay's own sound is
        // placed, which the compile adds after the mute, so it is heard.
        EditTimeline next = document;
        if (look.Form == "card" && look.CardMute)
        {
            if (MutedAudio(next, Frames(document, look.StartSec), Frames(document, look.EndSec)) is not { } muted) return Step.Fail(TimelineDropReason.PartMissing);
            next = muted;
        }

        // The overlay's own sound is an audio-track clip sharing the picture clip's link (the planner reads the audio word from the picture).
        bool carriesSound = look.Audio == "keep" && look.IsVideo;
        for (int i = 0; i < cycles.Count; i++)
        {
            string? link = carriesSound ? (cycles.Count == 1 ? "ov-" + SafeId(id) : "ov-" + SafeId(id) + "-" + i) : null;
            MediaClip clip = new(ItemIdOf(key, i), Truncate(id, 40), cycles[i].In, cycles[i].Out, asset.Ref, Border: border, LinkId: link, Overlay: overlay, Hold: !look.IsVideo);
            if (PlaceFree(next, "Media Overlays", TrackKind.Video, clip) is not { } placed) return Step.Fail(TimelineDropReason.Overlap);
            next = placed;
            if (link is null) continue;
            MediaClip sound = new(ItemIdOf(key, 1000 + i), Truncate(id, 40), cycles[i].In, cycles[i].Out, asset.Ref, GainDb: gain, LinkId: link);
            if (PlaceFree(next, OverlaySoundTrack, TrackKind.Audio, sound) is not { } withSound) return Step.Fail(TimelineDropReason.Overlap);
            next = withSound;
        }

        return Step.Ok(next);
    }

    /// <summary>The audio track name (and prefix) the overlays' own sound is placed on; a card's mute never reaches it.</summary>
    internal const string OverlaySoundTrack = "Media Overlay Sound";

    /// <summary>
    /// The document with every audio track's fader at the mute floor between <paramref name="start"/> and <paramref name="end"/> (frames),
    /// ramped over 50 ms at each end. Windows already muted on a track (an earlier card) are kept and merged with this one when they overlap or
    /// touch. Null when a track's fader has other keys than the mute windows (a refusal by name, not a guess).
    /// </summary>
    private static EditTimeline? MutedAudio(EditTimeline d, long start, long end)
    {
        if (end <= start) return d;
        EditTimeline next = d;
        foreach (Track track in d.Tracks.Where(t => t.Kind == TrackKind.Audio && !t.Name.StartsWith(OverlaySoundTrack, StringComparison.Ordinal)))
        {
            Keyframed<double> fader = track.GainDb ?? new Keyframed<double>(0);
            if (MuteWindowsOf(fader) is not { } windows) return null;
            windows.Add((start, end));
            windows.Sort();
            List<(long S, long E)> merged = [];
            foreach ((long s, long e) in windows)
            {
                if (merged.Count > 0 && s <= merged[^1].E) merged[^1] = (merged[^1].S, Math.Max(merged[^1].E, e));
                else merged.Add((s, e));
            }

            long ramp = (long)Math.Round(0.05 * Fps(d));
            List<Keyframe<double>> keys = [];
            foreach ((long s, long e) in merged)
            {
                long r = Math.Max(1, Math.Min((e - s) / 2, ramp));
                keys.Add(new(s, fader.Value, InterpKind.Linear));
                keys.Add(new(s + r, DuckSolver.MuteDb, InterpKind.Linear));
                if (e - r > s + r) keys.Add(new(e - r, DuckSolver.MuteDb, InterpKind.Linear));
                keys.Add(new(e, fader.Value, InterpKind.Linear));
            }

            next = next with { Tracks = [.. next.Tracks.Select(t => t.Id == track.Id ? t with { GainDb = new Keyframed<double>(fader.Value, keys) } : t)] };
        }

        return next;
    }

    /// <summary>The mute windows (frames) a fader's keys describe when they are only mute windows (level, floor..., level), else null.</summary>
    private static List<(long S, long E)>? MuteWindowsOf(Keyframed<double> fader)
    {
        List<Keyframe<double>> keys = [.. (fader.Keys ?? []).OrderBy(k => k.Frame)];
        List<(long S, long E)> windows = [];
        for (int i = 0; i < keys.Count;)
        {
            if (keys[i].Value != fader.Value || i + 1 >= keys.Count || keys[i + 1].Value != DuckSolver.MuteDb) return null;
            int j = i + 1;
            while (j < keys.Count && keys[j].Value == DuckSolver.MuteDb) j++;
            if (j >= keys.Count || keys[j].Value != fader.Value) return null;
            windows.Add((keys[i].Frame, keys[j].Frame));
            i = j + 1;
        }

        return windows;
    }
}
