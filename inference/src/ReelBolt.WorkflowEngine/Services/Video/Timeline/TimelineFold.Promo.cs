using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The promo family: scene items and direction as markers, spoken lines as audio clips under their scenes and the
/// one film item as a clip of the composition render's step result. Every number comes from the artifact
/// (<see cref="ITimelineAnchors.Asset"/>: the render's probed length, a line's measured length) or a table in code.
/// </summary>
public sealed partial class TimelineFold
{
    public const string SceneMarkerPrefix = "scene ";
    public const string DirectionMarkerPrefix = "direction ";

    private static Marker? SceneMarker(EditTimeline d, string sceneId) =>
        d.Markers.FirstOrDefault(m => m.Name == SceneMarkerPrefix + sceneId);

    /// <summary>WriteScene [sceneId]: a marker after the scenes before it, as long as its duration word says until its voice line replaces that.</summary>
    private Step CompileWriteScene(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count == 0 || SafeId(action.Ids[0]) is not { } sceneId) return Step.Fail(TimelineDropReason.TargetGone);
        if (SceneMarker(document, sceneId) is not null) return Step.Fail(TimelineDropReason.Overlap);

        long length = (long)Math.Ceiling(PromoShadowTranslator.SecondsFor(Word(action, "length")) * Fps(document));
        long start = document.Markers
            .Where(m => m.Name.StartsWith(SceneMarkerPrefix, StringComparison.Ordinal))
            .Select(m => m.Frame + (m.DurationFrames ?? 0))
            .DefaultIfEmpty(0).Max();
        Marker marker = new(TimelineItemIds.ItemIdOf(key), start, SceneMarkerPrefix + sceneId, null, CleanText(action.Text), length);
        return Step.Ok(document with { Markers = [.. document.Markers, marker] });
    }

    /// <summary>DirectScene [sceneId?]: a note on the scene's frame (frame 0 for the whole film).</summary>
    private Step CompileDirectScene(EditTimeline document, TimelineAction action, string key)
    {
        long frame = 0;
        if (action.Ids.Count > 0)
        {
            if (SafeId(action.Ids[0]) is not { } sceneId || SceneMarker(document, sceneId) is not { } scene) return Step.Fail(TimelineDropReason.TargetGone);
            frame = scene.Frame;
        }

        string target = action.Ids.Count > 0 ? SafeId(action.Ids[0])! : "film";
        Marker marker = new(TimelineItemIds.ItemIdOf(key), frame, DirectionMarkerPrefix + target, null, CleanText(action.Text), null);
        return Step.Ok(document with { Markers = [.. document.Markers, marker] });
    }

    /// <summary>PlaceSceneVoice [sceneId, lineId]: the line's file at its scene, as long as it was measured; the scene becomes as long as it is spoken.</summary>
    private Step CompilePlaceSceneVoice(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count < 2 || SafeId(action.Ids[0]) is not { } sceneId || SafeId(action.Ids[1]) is not { } lineId
            || SceneMarker(document, sceneId) is not { } scene) return Step.Fail(TimelineDropReason.TargetGone);
        if (anchors.Asset(lineId) is not { DurationSec: > 0 } asset) return Step.Fail(TimelineDropReason.VoiceLineUnregistered);

        long length = (long)Math.Ceiling(asset.DurationSec!.Value * Fps(document));
        // The clip never runs past its file (the validator floors the file's length); the scene keeps the staged timing's ceiling.
        long clipLength = Math.Max(1, (long)Math.Floor(asset.DurationSec!.Value * Fps(document)));
        MediaClip clip = new(TimelineItemIds.ItemIdOf(key), Truncate(lineId, 40), scene.Frame, scene.Frame + clipLength, asset.Ref);
        if (PlaceFree(document, "Voice", TrackKind.Audio, clip) is not { } placed) return Step.Fail(TimelineDropReason.Overlap);
        Marker resized = scene with { DurationFrames = length };
        return Step.Ok(placed with { Markers = [.. placed.Markers.Select(m => m.Id == scene.Id ? resized : m)] });
    }

    /// <summary>PlaceFilm [renderId, sceneIds...]: one clip of the composition render on the main video track, as long as it probed.</summary>
    private Step CompilePlaceFilm(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors.Asset(action.Ids.FirstOrDefault() ?? "") is not { DurationSec: > 0 } asset) return Step.Fail(TimelineDropReason.TargetGone);

        long length = Math.Max(1, (long)Math.Floor(asset.DurationSec!.Value * Fps(document)));
        MediaClip clip = new(TimelineItemIds.ItemIdOf(key), "Film", 0, length, asset.Ref);
        return PlaceFree(document, VideoTrack, TrackKind.Video, clip) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }
}
