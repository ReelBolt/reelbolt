using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>The graphics and inserts family: rendered graphics as clips over the cut, screen inserts as insert clips.</summary>
public sealed partial class TimelineFold
{
    /// <summary>AddGraphicAsset [placementId]: the rendered graphic over the placement's program range.</summary>
    private Step CompileAddGraphicAsset(EditTimeline document, TimelineAction action, string key)
    {
        if (anchors.Asset(action.Ids.FirstOrDefault() ?? "") is not { } asset) return Step.Fail(TimelineDropReason.PartMissing);
        if (RangeOfIds(document, action.Ids) is not { } range) return Step.Fail(TimelineDropReason.AnchorCutAway);

        MediaOverlay? overlay = anchors.GraphicAsset(action.Ids[0]) is { } placed ? new MediaOverlay("pictureInPicture", Box: placed.Box) : null;
        MediaClip clip = new(ItemIdOf(key), Truncate(action.Ids[0], 40), range.Start, range.End, asset.Ref, Overlay: overlay)
        {
            Intent = new ItemIntent("title", SafeId(action.Ids[0]), Word(action, "kind"))
        };
        return PlaceFree(document, "Graphics", TrackKind.Video, clip) is { } next ? Step.Ok(next) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>
    /// PinScreen [regionId]: the insert clip the compile composited, over its program window and with its tracked quad, its matte, its static
    /// mesh and its reflections from the compile's kept record. The sound its content carries is an audio clip of the same file at the same
    /// window. A plate guard shows its solid fill instead of a file. An insert whose content file the anchors do not hold drops by name.
    /// </summary>
    private Step CompilePinScreen(EditTimeline document, TimelineAction action, string key)
    {
        string id = action.Ids.FirstOrDefault() ?? "";
        if (anchors.Insert(id) is not { } kept) return Step.Fail(TimelineDropReason.PartMissing);
        AnchorAsset? asset = kept.Fill is null ? anchors.Asset(id) : null;
        if (kept.Fill is null && asset is null) return Step.Fail(TimelineDropReason.PartMissing);
        if (kept.Keys.Count == 0) return Step.Fail(TimelineDropReason.PartMissing);

        double fps = Fps(document);
        long start = (long)Math.Ceiling((kept.StartSec * fps) - 1e-6);
        long end = (long)Math.Floor((kept.EndSec * fps) + 1e-6);
        if (Find(document, VideoTrack) is not null && ProgramEnd(document) is > 0 and var programEnd) end = Math.Min(end, programEnd);
        if (end <= start) return Step.Fail(TimelineDropReason.AnchorCutAway);

        List<Keyframe<QuadCorners>> keys = [.. kept.Keys
            .OrderBy(k => k.Frame)
            .Select(k => new Keyframe<QuadCorners>(start + k.Frame, Corners(k), InterpKind.Linear))
            .GroupBy(k => k.Frame)
            .Select(g => g.First())];
        if (keys.Count == 0) return Step.Fail(TimelineDropReason.PartMissing);

        ChromaKeyer? matte = kept.MatteColor is { Length: > 0 } color ? new ChromaKeyer(color, kept.MatteSimilarity, kept.MatteBlend, 0, kept.MatteDominance) : null;
        InsertSurface? surface = kept.Mesh is { } mesh
            ? new InsertSurface("mesh", mesh.Columns, mesh.Rows, mesh.Points,
                mesh.Frames is { Count: > 0 } frames ? [.. frames.Select(f => new InsertSurfaceFrame(f.Frame, f.Points))] : null)
            : null;
        if (surface is not null && !InsertLayerBuilder.IsViableMesh(surface)) return Step.Fail(TimelineDropReason.PartMissing);
        InsertReflections? reflections = kept.ReflectionStrength > 0 || kept.ReflectionBlur > 0
            ? new InsertReflections(kept.ReflectionStrength, kept.ReflectionBlur)
            : null;
        InsertContentFitShape? contentFit = kept.ContentFit is { } fit
            ? new InsertContentFitShape(fit.TargetWidth, fit.TargetHeight, fit.Word, fit.Overscan)
            : null;

        InsertClip insert = new(ItemIdOf(key), Truncate(id, 40), start, end, asset?.Ref, new Keyframed<QuadCorners>(keys[0].Value, keys), true, null, matte, surface, reflections, ContentFit: contentFit, ContentDips: kept.ContentDips, ContentFill: kept.Fill)
        {
            Intent = new ItemIntent("note", SafeId(id), Word(action, "surface", surface is null ? "flat" : "curved"))
        };
        if (PlaceFree(document, "Inserts", TrackKind.Video, insert) is not { } placed) return Step.Fail(TimelineDropReason.Overlap);

        if (asset is null || kept.AudioPlaySec <= 0) return Step.Ok(placed);
        long soundEnd = Math.Min(end, start + (long)Math.Round(kept.AudioPlaySec * fps, MidpointRounding.AwayFromZero));
        if (soundEnd <= start) return Step.Ok(placed);
        long fade = (long)Math.Round(kept.AudioFadeOutSec * fps, MidpointRounding.AwayFromZero);
        MediaClip sound = new(ItemIdOf(key, 1000), Truncate(id, 40), start, soundEnd, asset.Ref,
            GainDb: kept.AudioGainDb != 0 ? new Keyframed<double>(kept.AudioGainDb) : null, FadeOutFrames: fade);
        return PlaceFree(placed, InsertSoundTrack, TrackKind.Audio, sound) is { } withSound ? Step.Ok(withSound) : Step.Fail(TimelineDropReason.Overlap);
    }

    /// <summary>The audio track the inserts' own sound is placed on.</summary>
    internal const string InsertSoundTrack = "Insert Sound";

    /// <summary>One kept corner row as the timeline's quad corners (top-left, top-right, bottom-right, bottom-left).</summary>
    private static QuadCorners Corners(AnchorInsertCorner k) =>
        new(new QuadPoint(k.X0, k.Y0), new QuadPoint(k.X1, k.Y1), new QuadPoint(k.X3, k.Y3), new QuadPoint(k.X2, k.Y2));
}
