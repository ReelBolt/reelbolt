using System.Text.Json.Nodes;
using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The cut family: kept spans (a video clip and its linked sound, through the S02 insert primitive) and speed ramps.</summary>
public sealed partial class TimelineFold
{
    private static readonly string[] RampWords = ["slowmo", "speedup", "freezehit", "rampin", "rampout"];

    /// <summary>The blurred copy of a padded clip's picture, laid under the cut so the bars beside it are filled as the compile filled them.</summary>
    private const string FillTrack = "V0";

    private static (EditTimeline Document, Track Track) EnsureTrackUnder(EditTimeline d, string name, TrackKind kind, string above)
    {
        if (Find(d, name) is { } found) return (d, found);
        Track track = new(TrackIdOf(name), kind, name, null, 40, false, true, false, false, null, []);
        List<Track> tracks = [.. d.Tracks];
        int at = tracks.FindIndex(t => t.Id == TrackIdOf(above));
        tracks.Insert(at < 0 ? 0 : at, track);
        return (d with { Tracks = tracks }, track);
    }

    private static MediaClip FillClip(Guid id, MediaClip main, AnchorSourceFit fit)
    {
        ClipCrop? cover = CanvasFitGeometry.Crop(fit.SourceWidth, fit.SourceHeight, fit.CanvasWidth, fit.CanvasHeight);
        double amount = Math.Clamp(LineageCalibration.CanvasFillBlurSigma / LineageCalibration.EditorBlurSigmaPerAmount, 0.01, EditTimelineValidator.MaxBlurAmount);
        return new MediaClip(id, Truncate("Fill " + main.Name, 40), main.RecordIn, main.RecordOut, main.AssetRef, SourceIn: main.SourceIn,
            PlaybackRate: main.PlaybackRate,
            Effects: [new ClipEffect("blur", amount)],
            Grade: new GradeStack(true, [new GradeNode(id, "Canvas fill dim", true, new GradePrimaries(Offset: new GradeWheel(Master: LineageCalibration.CanvasFillBrightness)))]),
            Crop: cover);
    }

    /// <summary>KeepSpans [fromId, toId]: the source range of the two anchors becomes a clip at the end of the cut, with its sound linked.</summary>
    private Step CompileKeepSpans(EditTimeline document, TimelineAction action, string key)
    {
        AnchorSpan? from = anchors.Resolve(action.Ids.FirstOrDefault() ?? "");
        AnchorSpan? to = anchors.Resolve(action.Ids.Count > 1 ? action.Ids[1] : action.Ids.FirstOrDefault() ?? "");
        if (from is null || to is null || from.Domain != AnchorDomain.Source || to.Domain != AnchorDomain.Source
            || from.SourceIndex != to.SourceIndex || anchors.SourceAsset(from.SourceIndex) is not { } asset)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        AnchorResolvedSpan? carried = anchors.ResolvedSpans?.FirstOrDefault(s => s.Id == action.Ids[0]);
        long sourceIn = Frames(document, from.StartSec);
        long sourceFrames = Frames(document, to.EndSec) - sourceIn;
        if (sourceFrames <= 0) return Step.Fail(TimelineDropReason.AnchorCutAway);
        double speed = carried?.Speed ?? 1.0;
        long length = speed == 1.0 ? sourceFrames : Math.Max(1, (long)Math.Round(sourceFrames / speed, MidpointRounding.AwayFromZero));
        ClipTransform? safePad = carried?.SafePadScale is { } padScale
            ? new ClipTransform(Scale: new Keyframed<double>(padScale))
            : null;

        (EditTimeline withVideo, Track video) = EnsureTrack(document, VideoTrack, TrackKind.Video);
        (EditTimeline withAudio, Track audio) = EnsureTrack(withVideo, DialogTrack, TrackKind.Audio);

        // A timeline-edition compile keeps how it joined this span to the one before it (a blend that overlaps the two, a dip, a sound ramp).
        AnchorSeam? seam = anchors.ProgramPlan?.Seams.FirstOrDefault(s => s.SpanId == action.Ids[0]);
        MediaClip? previous = seam is null ? null : video.Items.OfType<MediaClip>().OrderBy(c => c.RecordIn).LastOrDefault();
        MediaClip? previousSound = previous?.LinkId is { } prevLink ? audio.Items.OfType<MediaClip>().FirstOrDefault(c => c.LinkId == prevLink) : null;
        long overlap = seam is { Treatment: "blend" } ? OverlapFrames(withAudio, seam) : 0;
        if (seam is not null && previous is null) return Step.Fail(TimelineDropReason.TransitionUnplaceable);
        if (overlap > 0)
        {
            // The blend plays the end of the one and the start of the other together, so the program is shorter by it: the outgoing clip ends
            // that much earlier and its tail is played inside the transition (the clip's own source goes on there).
            if (previous!.RecordOut - previous.RecordIn <= overlap || length <= overlap) return Step.Fail(TimelineDropReason.TransitionUnplaceable);
            withAudio = UpdateItem(withAudio, previous.Id, i => Patch(i, n => n["recordOut"] = previous.RecordOut - overlap));
            if (previousSound is not null)
                withAudio = UpdateItem(withAudio, previousSound.Id, i => Patch(i, n => n["recordOut"] = previousSound.RecordOut - overlap));
            video = Find(withAudio, VideoTrack)!;
            audio = Find(withAudio, DialogTrack)!;
        }

        long at = End(video);
        string transition = Word(action, "transition");
        // Always anchored to the kept span's offered id, so later folds find the clip by it (the intent catalogue is closed).
        ItemIntent intent = transition.Length > 0 ? new ItemIntent("transition", SafeId(action.Ids[0]), transition) : new ItemIntent("note", SafeId(action.Ids[0]), carried?.Reason is { Length: > 0 } reason ? Truncate(reason, EditTimelineValidator.MaxNoteLength) : "keep");

        string name = Truncate(action.Ids.Count > 1 ? $"{action.Ids[0]}-{action.Ids[1]}" : action.Ids[0], 40);
        IReadOnlyList<ClipWhip>? whips = carried?.Whips is { Count: > 0 } carriedWhips
            ? [.. carriedWhips.Select(w => new ClipWhip(w.Side, w.Frames, w.FromOffset, w.ToOffset, w.BlurSigma, w.Easing))]
            : null;
        AnchorCanvasFit? canvas = anchors.CanvasFit;
        AnchorSourceFit? fit = canvas?.SourceFit(from.SourceIndex);
        bool fillBehind = safePad is null && fit is { Pad: true } && canvas?.Fill == "Blur";
        ClipTransform? fitTransform = safePad ?? (fit is null
            ? null
            : fit.Cover
                ? CanvasFitGeometry.Transform(fit.SourceWidth, fit.SourceHeight, fit.CanvasWidth, fit.CanvasHeight, cover: true, fit.FocusX, fit.FocusY, fit.Pad)
                : fillBehind ? CanvasFitGeometry.Identity() : null);
        MediaClip clip = new(ItemIdOf(key), name, at, at + length, asset.Ref, SourceIn: sourceIn,
            PlaybackRate: speed, Transform: fitTransform, InputProfile: fit?.InputProfile, LinkId: key, Whips: whips)
        {
            Intent = intent
        };
        MediaClip sound = new(ItemIdOf(key, 1), clip.Name, at, at + length, asset.Ref, SourceIn: sourceIn, LinkId: key);

        EditTimeline beforeMain = withAudio;
        if (fillBehind && fit is not null)
        {
            MediaClip fill = FillClip(ItemIdOf(key, 4), clip, fit);
            (EditTimeline withFill, Track fillTrack) = EnsureTrackUnder(beforeMain, FillTrack, TrackKind.Video, VideoTrack);
            if (primitives.InsertClip(withFill, fillTrack.Id.ToString(), ItemNode(fill)).Edit is not { } filled)
                return Step.Fail(seam is null ? TimelineDropReason.SettingRejected : TimelineDropReason.TransitionUnplaceable);
            beforeMain = filled.Document;
            video = Find(beforeMain, VideoTrack)!;
            audio = Find(beforeMain, DialogTrack)!;
        }

        if (primitives.InsertClip(beforeMain, video.Id.ToString(), ItemNode(clip)).Edit is not { } inserted)
            return Step.Fail(seam is null ? TimelineDropReason.SettingRejected : TimelineDropReason.TransitionUnplaceable);
        if (canvas?.MuteSourceAudio == true || fit?.MuteAudio == true || carried?.Purpose == AnchorResolvedSpanKinds.AlternationPurpose)
        {
            EditTimeline placedOnly = inserted.Document;
            Step placedStep = seam is null ? Step.Ok(placedOnly) : ApplySeam(placedOnly, seam, previous!, previousSound, clip, sound, overlap, key);
            return WithFlashes(placedStep, carried, at, length, key);
        }

        if (primitives.InsertClip(inserted.Document, audio.Id.ToString(), ItemNode(sound)).Edit is not { } both)
            return Step.Fail(seam is null ? TimelineDropReason.SettingRejected : TimelineDropReason.TransitionUnplaceable);
        Step laid = seam is null ? Step.Ok(both.Document) : ApplySeam(both.Document, seam, previous!, previousSound, clip, sound, overlap, key);
        return WithFlashes(laid, carried, at, length, key);
    }

    private static Step WithFlashes(Step laid, AnchorResolvedSpan? carried, long recordIn, long length, string key)
    {
        if (laid.Document is not { } withSeam || carried?.Flashes is not { Count: > 0 } flashes)
            return laid;
        return PlaceFlashes(withSeam, carried.Id, recordIn, length, flashes, key) is { } flashed
            ? Step.Ok(flashed)
            : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>
    /// The dynamics flashes of a resolved span as one-frame flash generators at the span's own program frames, exactly where
    /// the compile fills the frame white or black. Null when a flash cannot be placed on a free track.
    /// </summary>
    private static EditTimeline? PlaceFlashes(
        EditTimeline document, string spanId, long recordIn, long length, IReadOnlyList<AnchorSpanFlash> flashes, string key)
    {
        EditTimeline next = document;
        for (int i = 0; i < flashes.Count; i++)
        {
            AnchorSpanFlash flash = flashes[i];
            long frame = recordIn + flash.Frame;
            if (flash.Frame < 0 || frame >= recordIn + length) continue;
            string colour = flash.Color == AnchorSpanFlash.Black ? AnchorSpanFlash.Black : AnchorSpanFlash.White;
            GeneratorClip clip = new(
                ItemIdOf(key, 100 + i), "Flash", frame, frame + 1, "flash",
                new Dictionary<string, object> { ["color"] = colour == AnchorSpanFlash.Black ? "#000000" : "#FFFFFF" })
            {
                Intent = new ItemIntent("flash", SafeId(spanId), colour)
            };
            if (PlaceFree(next, "Flash", TrackKind.Video, clip) is not { } placed) return null;
            next = placed;
        }

        return next;
    }

    /// <summary>
    /// The frames a blend overlaps, counted the way the compile counts its time: the compile's overlaps add up in seconds, so this seam covers the frames
    /// between where the overlaps before it end and where they end with this one (rounded as a running total, never seam by seam), and a program of
    /// many seams is as long as the compile's to the frame.
    /// </summary>
    private long OverlapFrames(EditTimeline document, AnchorSeam seam)
    {
        IReadOnlyList<AnchorSeam> all = anchors.ProgramPlan?.Seams ?? [];
        int at = all.ToList().FindIndex(s => s.SpanId == seam.SpanId);
        double before = at <= 0 ? 0 : all.Take(at).Where(s => s.Treatment == "blend").Sum(s => s.OverlapSec);
        double fps = Fps(document);
        long frames = (long)Math.Round((before + seam.OverlapSec) * fps, MidpointRounding.AwayFromZero) - (long)Math.Round(before * fps, MidpointRounding.AwayFromZero);
        return Math.Max(1, frames);
    }

    /// <summary>
    /// Lays one resolved seam on the two clips that meet there. A blend is a transition of the compile's own xfade word over the overlap
    /// (the incoming clip is pulled back by it), with the sound crossfaded over the same frames; a dip fades both pictures to black and back
    /// over the compile's length; an audio-only seam ramps the sound out and in over it.
    /// </summary>
    private Step ApplySeam(EditTimeline document, AnchorSeam seam, MediaClip previous, MediaClip? previousSound, MediaClip clip, MediaClip sound, long overlap, string key)
    {
        long half = Math.Max(1, Frames(document, seam.DurationSec / 2.0));
        if (seam.Treatment == "blend")
        {
            string word = EditTimelineValidator.TransitionTypes.Contains(seam.Xfade) ? seam.Xfade : string.Empty;
            if (word.Length == 0) return Step.Fail(TimelineDropReason.TransitionUnplaceable);
            JsonObject Node(Guid id, string? audioRamp)
            {
                JsonObject node = new() { ["id"] = id.ToString(), ["name"] = Truncate("Seam " + clip.Name, 40), ["transitionType"] = word, ["easing"] = "linear", ["enabled"] = true };
                if (audioRamp is not null) node["audioRamp"] = audioRamp;
                return node;
            }

            if (primitives.AddTransition(document, previous.Id.ToString(), Node(ItemIdOf(key, 2), null), 0, overlap).Edit is not { } video) return Step.Fail(TimelineDropReason.TransitionUnplaceable);
            EditTimeline next = video.Document;
            if (previousSound is not null)
            {
                if (primitives.AddTransition(next, previousSound.Id.ToString(), Node(ItemIdOf(key, 3), "crossfade"), 0, overlap).Edit is not { } audio) return Step.Fail(TimelineDropReason.TransitionUnplaceable);
                next = audio.Document;
            }

            return Step.Ok(next);
        }

        if (seam.Treatment == "dipCut")
        {
            EditTimeline next = UpdateItem(document, previous.Id, i => Patch(i, n => n["fadeOutFrames"] = half));
            return Step.Ok(UpdateItem(next, clip.Id, i => Patch(i, n => n["fadeInFrames"] = half)));
        }

        if (seam.Treatment == "audioOnly")
        {
            EditTimeline next = document;
            if (previousSound is not null) next = UpdateItem(next, previousSound.Id, i => Patch(i, n => n["fadeOutFrames"] = half));
            return Step.Ok(UpdateItem(next, sound.Id, i => Patch(i, n => n["fadeInFrames"] = half)));
        }

        return Step.Fail(TimelineDropReason.TransitionUnplaceable);
    }

    /// <summary>
    /// AddRamp [eventId]: the compile's ramp, in the document. The window(s) come from <see cref="SpeedRampPlanner.Windows"/> (the same word
    /// tables as the render plan: 0.5/1/1.5 s spans, the 4-step staircase for ramp in/out, 0.3/0.6/1 s freezes, 0.35-0.75 slow and 1.5-3 fast
    /// rates), and <see cref="RampRipple"/> retimes the whole program through them: the clips under the window play at its rates, the
    /// program grows or shrinks by the ramp, and every later item (captions, sound, overlays, music) moves with it.
    /// </summary>
    private Step CompileAddRamp(EditTimeline document, TimelineAction action, string key)
    {
        if (RangeOfIds(document, action.Ids) is not { } range) return Step.Fail(TimelineDropReason.AnchorCutAway);
        if (ClipAt(document, range.Start) is null) return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (!Known(action, ("ramp", RampWords), ("strength", StrengthWords), ("span", ["short", "medium", "long"])))
            return Step.Fail(TimelineDropReason.SettingRejected);

        SpeedRampRequest request = new(
            action.Ids[0],
            Word(action, "ramp", "slowmo") switch
            {
                "speedup" => SpeedRampKind.SpeedUp,
                "freezehit" => SpeedRampKind.FreezeHit,
                "rampin" => SpeedRampKind.RampIn,
                "rampout" => SpeedRampKind.RampOut,
                _ => SpeedRampKind.SlowMo
            },
            Word(action, "strength", "normal") switch { "subtle" => SpeedRampStrength.Subtle, "strong" => SpeedRampStrength.Strong, _ => SpeedRampStrength.Normal },
            Word(action, "span", "medium") switch { "short" => SpeedRampSpan.Short, "long" => SpeedRampSpan.Long, _ => SpeedRampSpan.Medium });

        double fps = Fps(document);
        double programSec = document.Tracks.SelectMany(t => t.Items).Select(i => i.RecordOut).DefaultIfEmpty(0).Max() / fps;
        List<RampWindow> windows = SpeedRampPlanner.Windows(request, range.Start / fps, programSec);
        if (windows.Count == 0 || (!windows[0].IsFreeze && windows[^1].End - windows[0].Start < SpeedRampPlanner.MinWindowSeconds))
            return Step.Fail(TimelineDropReason.SettingRejected);

        // One ramp per stretch, like the compile (overlaps_other_ramp): a window over clips already retimed or held is dropped.
        long from = (long)Math.Floor(windows[0].Start * fps), to = (long)Math.Ceiling(windows[^1].End * fps);
        if (document.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Any(c =>
                c.RecordIn < Math.Max(to, from + 1) && from < c.RecordOut && ((c.Hold && c.Overlay is null) || Math.Abs(c.PlaybackRate - 1.0) > 1e-9)))
            return Step.Fail(TimelineDropReason.Overlap);

        return Step.Ok(RampRipple.Apply(document, RampTimeline.Build(programSec, windows)));
    }
}
