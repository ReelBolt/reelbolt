using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Follow;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The motion family: camera moves (keyframes on the cut clip), flashes (a generator clip) and region effects.</summary>
public sealed partial class TimelineFold
{
    private readonly record struct ResolvedReframeKey(long Frame, double Zoom, double CenterX, double CenterY, string Interp);

    private static string InterpOf(string easing) => easing switch
    {
        nameof(ReframeEasing.EaseIn) => "easeInQuad",
        nameof(ReframeEasing.EaseOut) => "easeOutQuad",
        nameof(ReframeEasing.EaseInOut) => "smoothstep",
        nameof(ReframeEasing.Hold) => "step",
        _ => "linear"
    };

    private static long ProgramFrame(MediaClip clip, long sourceFrame) =>
        clip.RecordIn + (long)Math.Round((sourceFrame - clip.SourceIn) / clip.PlaybackRate, MidpointRounding.AwayFromZero);

    /// <summary>
    /// ApplyReframe [reframeId]: one reframe the compile resolved (<see cref="AnchorReframe"/>), laid as transform keys on every
    /// cut clip its source window overlaps. The keys are the compile's own (zoom, centre, easing): scale is the zoom and the
    /// position is the layer offset that puts the centre on the canvas middle, so the picture is cropped exactly as the compile's
    /// <c>zoompan</c> crops it. A window that starts inside the clip gets an identity key before it, as the compile's curve does.
    /// </summary>
    private Step CompileApplyReframe(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count == 0 || anchors.Reframe(action.Ids[0]) is not { } reframe) return Step.Fail(TimelineDropReason.PartMissing);
        if (anchors.SourceAsset(reframe.SourceIndex) is not { } source || Find(document, VideoTrack) is not { } video)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        double fps = Fps(document);
        long windowStart = Frames(document, reframe.StartSec);
        long windowEnd = Math.Max(windowStart + 1, Frames(document, reframe.EndSec));
        bool lastIsIdentity = reframe.Keyframes.Count > 0
            && Math.Abs(reframe.Keyframes[^1].Zoom - 1) < 1e-9
            && Math.Abs(reframe.Keyframes[^1].CenterX - 0.5) < 1e-9
            && Math.Abs(reframe.Keyframes[^1].CenterY - 0.5) < 1e-9;

        EditTimeline next = document;
        bool placed = false;
        foreach (MediaClip clip in video.Items.OfType<MediaClip>().Where(c => c.AssetRef == source.Ref && c.RecordOut > c.RecordIn).ToList())
        {
            long sourceOut = clip.SourceIn + (long)Math.Round((clip.RecordOut - clip.RecordIn) * clip.PlaybackRate);
            long from = Math.Max(windowStart, clip.SourceIn);
            long to = reframe.OpenEnded ? sourceOut : Math.Min(windowEnd, sourceOut);
            if (to <= from) continue;

            List<ResolvedReframeKey> keys = [];
            foreach (AnchorReframeKey cue in reframe.Keyframes)
            {
                long sourceFrame = windowStart + (long)Math.Round(cue.AtSec * fps, MidpointRounding.AwayFromZero);
                if (sourceFrame < from || sourceFrame > to) continue;
                keys.Add(new ResolvedReframeKey(ProgramFrame(clip, sourceFrame), cue.Zoom, cue.CenterX, cue.CenterY, InterpOf(cue.Easing)));
            }

            if (!reframe.OpenEnded && windowEnd < sourceOut && !lastIsIdentity)
                keys.Add(new ResolvedReframeKey(ProgramFrame(clip, windowEnd), 1.0, 0.5, 0.5, "step"));

            List<ResolvedReframeKey> kept = [];
            foreach (ResolvedReframeKey cue in keys.OrderBy(k => k.Frame))
            {
                if (cue.Frame < clip.RecordIn || cue.Frame > clip.RecordOut) continue;
                if (kept.Count > 0 && kept[^1].Frame == cue.Frame) kept[^1] = cue;
                else kept.Add(cue);
            }

            if (kept.Count < 2) continue;

            double clipSourceSec = clip.SourceIn / fps;
            double offset = reframe.StartSec - clipSourceSec;
            double startSec = Math.Max(0, offset);
            double endSec = reframe.OpenEnded ? (sourceOut - clip.SourceIn) / fps : reframe.EndSec - clipSourceSec;
            List<ReframeZoompanKey> trackKeys = [];
            foreach (AnchorReframeKey cue in reframe.Keyframes)
            {
                double at = offset + cue.AtSec - startSec;
                if (at < -1e-9) continue;
                trackKeys.Add(new ReframeZoompanKey(Math.Max(0, at), cue.Zoom, cue.CenterX, cue.CenterY, cue.Easing));
            }

            EditTimeline current = next;
            (double fitScale, double fitX, double fitY) = ReframePlacement.FitOf(clip.Transform);
            foreach ((string param, Func<ResolvedReframeKey, double> value) in new (string, Func<ResolvedReframeKey, double>)[]
            {
                ("scale", k => fitScale * k.Zoom),
                ("positionX", k => k.Zoom * (fitX + 0.5 - k.CenterX)),
                ("positionY", k => k.Zoom * (fitY + 0.5 - k.CenterY)),
            })
            {
                if (param != "scale" && kept.All(k => Math.Abs(value(k)) < 1e-9)) continue;
                KeyframeSpec[] specs = [.. kept.Select(k => new KeyframeSpec(k.Frame, Math.Round(value(k), 6), k.Interp))];
                if (primitives.AddKeyframes(current, clip.Id.ToString(), false, param, specs).Edit is not { } edit)
                    return Step.Fail(TimelineDropReason.SettingRejected);
                current = edit.Document;
            }

            if (trackKeys.Count >= 2 && endSec > startSec)
            {
                if (clip.Crop is not null)
                    current = UpdateItem(current, clip.Id, i => Patch(i, n => n.Remove("crop")));
                ReframeZoompanTrack track = new(startSec, endSec, trackKeys);
                next = UpdateItem(current, clip.Id, i => Patch(i, n =>
                    n["reframeZoompan"] = JsonSerializer.SerializeToNode(track, EditTimelineJson.Options)));
            }
            else
            {
                next = current;
            }

            placed = true;
        }

        return placed ? Step.Ok(next) : Step.Fail(TimelineDropReason.AnchorCutAway);
    }

    /// <summary>
    /// AddMove [eventId]: the compile's move, in the document. The keyframes (zoom, centre, easing, hold, snap and release, the shake
    /// jolts) come from <see cref="EventMoveExpander.Keyframes"/> with the event's own 3x3 cell centre, so the numbers are the
    /// compile's; they are written as scale and position keys on the cut clip under the event.
    /// </summary>
    private Step CompileAddMove(EditTimeline document, TimelineAction action, string key)
    {
        if (RangeOfIds(document, action.Ids) is not { } range || ClipAt(document, range.Start) is not { } clip)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (!Known(
                action,
                ("move", ["punchin", "pushin", "pullout", "panleft", "panright", "panup", "pandown", "shake"]),
                ("intensity", StrengthWords), ("hold", ["short", "medium", "long"]), ("easing", ["linear", "easein", "easeout", "easeinout"])))
            return Step.Fail(TimelineDropReason.SettingRejected);

        EventMoveRequest request = new(
            action.Ids[0],
            Word(action, "move", "punchin") switch
            {
                "pushin" => EventMoveKind.PushIn,
                "pullout" => EventMoveKind.PullOut,
                "panleft" => EventMoveKind.PanLeft,
                "panright" => EventMoveKind.PanRight,
                "panup" => EventMoveKind.PanUp,
                "pandown" => EventMoveKind.PanDown,
                "shake" => EventMoveKind.Shake,
                _ => EventMoveKind.PunchIn
            },
            Word(action, "intensity", "normal") switch { "subtle" => EventMoveIntensity.Subtle, "strong" => EventMoveIntensity.Strong, _ => EventMoveIntensity.Normal },
            Word(action, "hold", "medium") switch { "short" => EventMoveHold.Short, "long" => EventMoveHold.Long, _ => EventMoveHold.Medium },
            Word(action, "easing", "easeinout") switch { "linear" => ReframeEasing.Linear, "easein" => ReframeEasing.EaseIn, "easeout" => ReframeEasing.EaseOut, _ => ReframeEasing.EaseInOut });

        (double cx, double cy, ulong seed) = (0.5, 0.5, EventMoveExpander.Seed(request.EventId, 0, 0));
        if (anchors is FootageAnchors footage && VideoEventOffers.Find(footage.Artifact, request.EventId) is { } ev)
        {
            (cx, cy) = EventMoveExpander.CellCentre(ev.Region);
            seed = EventMoveExpander.Seed(request.EventId, ev.SourceIndex ?? 0, ev.Frame);
        }

        List<ReframeKeyframe> keys = EventMoveExpander.Keyframes(request, cx, cy, seed);
        // A shake starts a beat early so its first jolt lands on the event, as in the compile.
        long start = request.Move == EventMoveKind.Shake ? Math.Max(clip.RecordIn, range.Start - Frames(document, EventMoveExpander.ShakeLeadSeconds)) : range.Start;
        return ApplyReframe(document, clip, start, keys);
    }

    /// <summary>
    /// A reframe (zoom plus centre per key) as the clip's transform: scale = zoom, position = zoom * (0.5 - centre), the layer offset that puts
    /// the centre point on the middle of the canvas. Key times are seconds from <paramref name="startFrame"/>; each key's easing leads to the next.
    /// </summary>
    private Step ApplyReframe(EditTimeline document, MediaClip clip, long startFrame, IReadOnlyList<ReframeKeyframe> keys)
    {
        IReadOnlyList<(long Frame, ReframeKeyframe Key)> placed = ReframePlacement.Place(keys, startFrame, Fps(document), clip.RecordOut);
        if (placed.Count < 2) return Step.Fail(TimelineDropReason.AnchorCutAway);

        EditTimeline next = document;
        foreach ((string param, IReadOnlyList<KeyframeSpec> specs) in ReframePlacement.Channels(placed, clip.Transform))
        {
            if (primitives.AddKeyframes(next, clip.Id.ToString(), false, param, specs).Edit is not { } edit) return Step.Fail(TimelineDropReason.SettingRejected);
            next = edit.Document;
        }

        return Step.Ok(next);
    }

    /// <summary>
    /// FollowSubject [trackId]: the compile's follow camera. <see cref="FollowSubjectExpander"/> turns the track's boxes and the
    /// tightness/smoothness/onlost words into the same reframe keyframes the compile renders; they are written as transform keys on the
    /// cut clip under the span. Without the artifact (or when the expander refuses) the action drops.
    /// </summary>
    private Step CompileFollowSubject(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors is not FootageAnchors footage || action.Ids.Count == 0) return Step.Fail(TimelineDropReason.PartMissing);
        if (!Known(action, ("tightness", ["loose", "medium", "tight"]), ("smoothness", ["gentle", "normal", "snappy"]), ("onlost", ["hold", "widen"])))
            return Step.Fail(TimelineDropReason.SettingRejected);

        FollowSubjectRequest request = new(
            action.Ids[0],
            Tightness: Word(action, "tightness", "medium") switch { "loose" => FollowTightness.Loose, "tight" => FollowTightness.Tight, _ => FollowTightness.Medium },
            Smoothness: Word(action, "smoothness", "normal") switch { "gentle" => FollowSmoothness.Gentle, "snappy" => FollowSmoothness.Snappy, _ => FollowSmoothness.Normal },
            OnLost: Word(action, "onlost", "hold") == "widen" ? FollowOnLost.Widen : FollowOnLost.Hold);
        RunTimelineStepConfig config = new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with { FollowSubject = [request] };
        VideoAnalysisArtifact artifact = footage.Artifact;
        VideoAnalysisMedia canvas = new(0, document.Settings.Rate.Num, document.Settings.Rate.Den, document.Settings.Width, document.Settings.Height, "h264", "aac");
        FollowSubjectExpansion expansion = FollowSubjectExpander.Expand(
            config, artifact, i => artifact.Sources?.FirstOrDefault(s => s.SourceIndex == i)?.Media ?? artifact.Media, canvas, _ => true);
        if (expansion.ErrorCode is not null || expansion.Reframes.Count == 0) return Step.Fail(TimelineDropReason.PartMissing);

        EditTimeline next = document;
        foreach (VideoReframe reframe in expansion.Reframes)
        {
            AnchorSpan span = new(AnchorDomain.Source, reframe.FromSec ?? 0, reframe.ToSec ?? reframe.FromSec ?? 0, reframe.SourceIndex);
            if (ProgramRange(next, span) is not { } range || ClipAt(next, range.Start) is not { } clip) return Step.Fail(TimelineDropReason.AnchorCutAway);
            Step applied = ApplyReframe(next, clip, range.Start, reframe.Keyframes);
            if (applied.Document is not { } doc) return applied;
            next = doc;
        }

        return Step.Ok(next);
    }

    /// <summary>AddFlash [eventId]: a short flash generator over the program at the event.</summary>
    private Step CompileAddFlash(EditTimeline document, TimelineAction action, string key)
    {
        if (RangeOfIds(document, action.Ids) is not { } range) return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (!Known(action, ("colour", ["white", "warm", "cool"]), ("strength", StrengthWords), ("length", ["short", "medium", "long"])))
            return Step.Fail(TimelineDropReason.SettingRejected);

        string colour = Word(action, "colour", "white");
        string hex = colour switch { "warm" => "#FFD699", "cool" => "#AACDFF", _ => "#FFFFFF" };
        // The compile's own tables (FlashCueExpander): peak 0.30/0.55/0.85 held for 40% of the flash, then half of it until the end,
        // over 0.10/0.20/0.40 s. The opacity is keyed (a step at the 40% mark), so the render draws what the compile draws.
        double seconds = FlashCueExpander.LengthSeconds(Word(action, "length", "short") switch { "long" => FlashLength.Long, "medium" => FlashLength.Medium, _ => FlashLength.Short });
        double peak = FlashCueExpander.PeakAlpha(Word(action, "strength", "normal") switch { "subtle" => FlashStrength.Subtle, "strong" => FlashStrength.Strong, _ => FlashStrength.Normal });
        long length = Math.Max(1, Frames(document, seconds));
        // The compile gates the peak by time (the first 40% of the flash), so every frame that STARTS inside it is a peak frame.
        long peakFrames = Math.Max(1, (long)Math.Ceiling(seconds * FlashCueExpander.PeakShare * Fps(document) - 1e-9));
        List<Keyframe<double>> opacityKeys = [new(range.Start, peak, InterpKind.Step)];
        if (peakFrames < length) opacityKeys.Add(new(range.Start + peakFrames, peak / 2, InterpKind.Step));
        GeneratorClip flash = new(
            ItemIdOf(key), "Flash", range.Start, range.Start + length, "flash",
            new Dictionary<string, object> { ["color"] = hex }, Opacity: new Keyframed<double>(peak, opacityKeys))
        {
            Intent = new ItemIntent("flash", SafeId(action.Ids[0]), colour)
        };
        return PlaceFree(document, "Flash", TrackKind.Video, flash) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>
    /// ApplyRegionEffect [anchorId, segmentationTrackId, analysisStepResultId]: an effect over a segmentation track of the cut
    /// clip under the anchor. The document needs a segmentation mask, so without a track and an analysis result it drops as
    /// no_parity (the render cannot show it).
    /// </summary>
    private Step CompileApplyRegionEffect(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count == 1 && anchors.RegionEffects is { } carried
            && carried.FirstOrDefault(e => e.Key == action.Ids[0]) is { } kept)
            return anchors.RegionEffectsTrusted ? ApplyCarriedRegionEffect(document, kept) : Step.Fail(TimelineDropReason.PartMissing);

        if (action.Ids.Count < 3 || !Guid.TryParse(action.Ids[2], out Guid analysis)) return Step.Fail(TimelineDropReason.PartMissing);
        if (RangeOfIds(document, [action.Ids[0]]) is not { } range || ClipAt(document, range.Start) is not { } clip)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (!Known(action, ("effect", ["blur", "pixelate", "highlight", "spotlight", "colorpop", "outline", "flash", "glow"]), ("strength", StrengthWords)))
            return Step.Fail(TimelineDropReason.SettingRejected);

        // The optional window: ids[3] / ids[4] are the compile's FromEventId / ToEventId. Each is anchored to the event's own instant by a
        // marker named after the event id, which the renderer resolves (RegionEffectWindowResolver); an event that cannot be placed holds
        // the effect off, as the compile does.
        string? fromId = null, toId = null;
        EditTimeline marked = document;
        foreach ((int index, string id) in new[] { (3, action.Ids.Count > 3 ? action.Ids[3] : ""), (4, action.Ids.Count > 4 ? action.Ids[4] : "") })
        {
            if (id.Length == 0) continue;
            string safe = SafeId(id);
            if (RangeOfIds(document, [id]) is not { } at) return Step.Fail(TimelineDropReason.AnchorCutAway);
            if (!marked.Markers.Any(m => m.Name == safe))
            {
                Guid markerId = new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes("marker:" + safe)));
                marked = marked with { Markers = [.. marked.Markers, new Marker(markerId, at.Start, safe, null, null, null)] };
            }

            if (index == 3) fromId = safe; else toId = safe;
        }

        double strength = Word(action, "strength", "normal") switch { "subtle" => 0.3, "strong" => 0.9, _ => 0.6 };
        RegionClipEffect effect = new(Word(action, "effect", "blur"), strength,
            new ShapeMask(ShapeMask.SegmentationKind, Invert: false, AnalysisStepResultId: analysis, TrackIds: [action.Ids[1]], FeatherPx: 0), true, fromId, toId);
        return Step.Ok(UpdateItem(marked, clip.Id, i => Patch(i, n =>
        {
            JsonArray list = n["regionEffects"] as JsonArray ?? [];
            list.Add(JsonSerializer.SerializeToNode(effect, EditTimelineJson.Options));
            n["regionEffects"] = list;
        })));
    }

    /// <summary>
    /// A region effect the compile resolved, laid where it drew it: on every cut clip of a source the effect's mask tracks follow, inside the
    /// compile's window, with its effect word, strength, feather, opacity and analysis. The window's ends become markers the renderer resolves
    /// to frames; an effect the compile held off (an unplaceable window) is laid with a name no marker carries, so the renderer holds it off too.
    /// </summary>
    private Step ApplyCarriedRegionEffect(EditTimeline document, AnchorRegionEffect kept)
    {
        if (!Guid.TryParse(kept.AnalysisStepResultId, out Guid analysis)) return Step.Fail(TimelineDropReason.PartMissing);
        if (Find(document, VideoTrack) is not { } video) return Step.Fail(TimelineDropReason.AnchorCutAway);

        long windowStart = kept.FromSec is { } from ? Frames(document, from) : 0;
        long windowEnd = kept.ToSec is { } to ? Math.Max(windowStart + 1, Frames(document, to)) : long.MaxValue;
        EditTimeline marked = document;
        string? fromId = null, toId = null;
        if (kept.Never)
        {
            fromId = SafeId(kept.Key + "heldoff");
            toId = fromId;
        }
        else
        {
            if (kept.FromSec is not null)
            {
                fromId = SafeId(kept.Key + "from");
                marked = AddMarker(marked, fromId!, windowStart);
            }

            if (kept.ToSec is not null)
            {
                toId = SafeId(kept.Key + "to");
                marked = AddMarker(marked, toId!, windowEnd);
            }
        }

        EditTimeline next = marked;
        int placed = 0;
        foreach (AnchorRegionTrack track in kept.Tracks)
        {
            if (track.Windows is not { Count: > 0 }) continue;
            if (track.TrackIds is not { Count: > 0 }) return Step.Fail(TimelineDropReason.PartMissing);
            if (anchors.SourceAsset(track.SourceIndex)?.Ref is not { } asset) return Step.Fail(TimelineDropReason.AnchorCutAway);
            int placedForTrack = 0;
            foreach (MediaClip clip in Find(next, VideoTrack)!.Items.OfType<MediaClip>()
                         .Where(c => c.AssetRef == asset && c.RecordIn < windowEnd && c.RecordOut > windowStart).ToList())
            {
                RegionClipEffect effect = new(kept.Effect, kept.Strength,
                    new ShapeMask(ShapeMask.SegmentationKind, Invert: kept.Invert, AnalysisStepResultId: analysis,
                        TrackIds: [.. track.TrackIds], FeatherPx: kept.FeatherPx),
                    true, fromId, toId, kept.Opacity);
                next = UpdateItem(next, clip.Id, i => Patch(i, n =>
                {
                    JsonArray list = n["regionEffects"] as JsonArray ?? [];
                    list.Add(JsonSerializer.SerializeToNode(effect, EditTimelineJson.Options));
                    n["regionEffects"] = list;
                }));
                placedForTrack++;
                placed++;
            }

            if (placedForTrack == 0) return Step.Fail(TimelineDropReason.AnchorCutAway);
        }

        return placed > 0 ? Step.Ok(next) : Step.Fail(TimelineDropReason.AnchorCutAway);
    }

    private static EditTimeline AddMarker(EditTimeline document, string name, long frame)
    {
        Guid id = new(MD5.HashData(Encoding.UTF8.GetBytes("marker:" + name)));
        return document with { Markers = [.. document.Markers.Where(m => m.Name != name), new Marker(id, frame, name, null, null, null)] };
    }
}
