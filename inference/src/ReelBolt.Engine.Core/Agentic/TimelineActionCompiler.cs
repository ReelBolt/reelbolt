using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using static ReelBolt.Engine.Agentic.TimelineCompileKit;

namespace ReelBolt.Engine.Agentic;

/// <summary>Compiles one timeline action into the staged ops of a review group, or the reason it cannot be placed.</summary>
public static class TimelineActionCompiler
{
    public static (EditProposalGroup? Group, string? Why) CompilePlaceMusic(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        string track = action.Ids.Count > 0 ? action.Ids[0] : "";
        string anchorAlias = action.Ids.Count > 1 ? action.Ids[1] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out ViewMoment? moment))
            return (null, $"PlaceMusic: '{anchorAlias}' is not an offered item");
        Guid? file = null;
        if (view.FileAliases.TryGetValue(track, out Guid offered))
            file = offered;
        else if (view.ItemAliases.TryGetValue(track, out Guid sourceId) && TryLocate(document, sourceId, out Item source)
            && source is MediaClip { AssetRef: { Kind: AssetRefKind.ProjectFile, ProjectFileId: { } projectFile } })
            file = projectFile;
        if (file is not { } fileId)
            return (null, $"PlaceMusic: '{track}' is not an offered sound file");

        long start = moment?.Frame ?? Math.Max(anchor.RecordIn, view.InFrame);
        long end = ProgramEnd(document);
        if (end <= start)
            return (null, $"PlaceMusic: no room for music at '{anchorAlias}'");
        double baseDb = WordOf(action, "intensity") switch { "quiet" => -18, "feature" => -6, _ => -12 };
        double duck = WordOf(action, "ducking") switch { "light" => 2, "normal" => 4, "heavy" => 6, _ => 0 };
        double gainDb = baseDb - duck;
        Keyframed<double> gain = new(gainDb, [
            new Keyframe<double>(start, gainDb, InterpKind.Linear),
            new Keyframe<double>(end, gainDb, InterpKind.Linear)]);
        string fit = WordOf(action, "fit") ?? "looptofit";
        MediaClip clip = new(Guid.NewGuid(), "Music", start, end, new AssetRef(AssetRefKind.ProjectFile, fileId), 0, 1.0, true, StagedBy(action), gain)
        {
            Intent = new ItemIntent("duck", track, fit)
        };
        List<JsonObject> ops = [TrackOp(document, TrackKind.Audio, "Music", out Guid trackId), PlaceOp(trackId, clip)];
        return (StagedGroup($"Music from {anchorAlias} to the end of the timeline", ops, [anchor.Id, clip.Id], false, action.Reason), null);
    }

    public static (EditProposalGroup? Group, string? Why) CompileAddGraphicAsset(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        string assetAlias = action.Ids.Count > 0 ? action.Ids[0] : "";
        string anchorAlias = action.Ids.Count > 1 ? action.Ids[1] : "";
        if (!view.ItemAliases.TryGetValue(assetAlias, out Guid sourceId) || !TryLocate(document, sourceId, out Item source))
            return (null, $"AddGraphicAsset: '{assetAlias}' is not an offered item");
        if (source is not MediaClip sourceClip || sourceClip.AssetRef.Kind != AssetRefKind.ProjectFile)
            return (null, $"AddGraphicAsset: '{assetAlias}' is not a project file");
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out ViewMoment? moment))
            return (null, $"AddGraphicAsset: '{anchorAlias}' is not an offered item");

        long start = moment?.Frame ?? Math.Max(anchor.RecordIn, view.InFrame);
        long end = moment is null ? Math.Min(anchor.RecordOut, view.OutFrame) : view.OutFrame;
        if (end <= start)
            return (null, $"AddGraphicAsset: no room for a graphic at '{anchorAlias}'");
        string kindWord = WordOf(action, "kind") ?? "title";
        MediaClip clip = new(Guid.NewGuid(), "Graphic", start, end, sourceClip.AssetRef, 0, 1.0, true, StagedBy(action))
        {
            Intent = new ItemIntent("title", assetAlias, kindWord)
        };
        List<JsonObject> ops = [TrackOp(document, TrackKind.Video, "Graphics", out Guid trackId), PlaceOp(trackId, clip)];
        return (StagedGroup($"Graphic from {assetAlias} over {anchorAlias}", ops, [anchor.Id, clip.Id], false, action.Reason), null);
    }

    private const double FlashPeakShare = 0.4;

    public static (EditProposalGroup? Group, string? Why) CompileAddMove(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        string anchorAlias = action.Ids.Count > 0 ? action.Ids[0] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out ViewMoment? moment))
            return (null, $"AddMove: '{anchorAlias}' is not an offered item");
        if (anchor is not MediaClip clip)
            return (null, $"AddMove: {anchorAlias} is not a video clip");

        string moveWord = WordOf(action, "move") ?? "punchin";
        EventMoveRequest request = new(
            action.Ids[0],
            moveWord switch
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
            (WordOf(action, "intensity") ?? "normal") switch { "subtle" => EventMoveIntensity.Subtle, "strong" => EventMoveIntensity.Strong, _ => EventMoveIntensity.Normal },
            (WordOf(action, "hold") ?? "medium") switch { "short" => EventMoveHold.Short, "long" => EventMoveHold.Long, _ => EventMoveHold.Medium },
            (WordOf(action, "easing") ?? "easeinout") switch { "linear" => ReframeEasing.Linear, "easein" => ReframeEasing.EaseIn, "easeout" => ReframeEasing.EaseOut, _ => ReframeEasing.EaseInOut });
        ulong seed = EventMoveKeyframes.Seed(action.Ids[0], 0, 0);
        List<ReframeKeyframe> keys = EventMoveKeyframes.Keyframes(request, 0.5, 0.5, seed);
        long start = moment?.Frame ?? clip.RecordIn;
        if (request.Move == EventMoveKind.Shake)
            start = Math.Max(clip.RecordIn, start - (long)Math.Round(EventMoveKeyframes.ShakeLeadSeconds * fps, MidpointRounding.AwayFromZero));

        IReadOnlyList<(long Frame, ReframeKeyframe Key)> placed = ReframePlacement.Place(keys, start, fps, clip.RecordOut);
        if (placed.Count < 2)
            return (null, $"AddMove: no room for a move over {anchorAlias}");

        List<JsonObject> ops =
        [
            .. ReframePlacement.Channels(placed).SelectMany(channel => channel.Keys.Select(spec => StagedOp(new
            {
                type = "setKeyframe",
                target = new { itemId = clip.Id },
                param = channel.Param,
                frame = spec.Frame,
                value = spec.Value,
                interp = spec.Interp,
            })))
        ];
        string label = request.Move switch
        {
            EventMoveKind.PullOut => "camera pull-out",
            EventMoveKind.PanLeft => "camera pan left",
            EventMoveKind.PanRight => "camera pan right",
            EventMoveKind.PanUp => "camera pan up",
            EventMoveKind.PanDown => "camera pan down",
            EventMoveKind.Shake => "camera shake",
            EventMoveKind.PushIn => "camera push-in",
            _ => "camera punch-in"
        };
        return (StagedGroup($"{label} over {anchorAlias}", ops, [clip.Id], EditProposalView.IsUserOwned(clip), action.Reason), null);
    }

    public static (EditProposalGroup? Group, string? Why) CompileAddRamp(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        string anchorAlias = action.Ids.Count > 0 ? action.Ids[0] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return (null, $"AddRamp: '{anchorAlias}' is not an offered item");
        if (anchor is not MediaClip clip)
            return (null, $"AddRamp: {anchorAlias} is not a video clip");

        (double fromRate, double toRate) = WordOf(action, "ramp") switch
        {
            "slowmo" => (0.5, 1.0),
            "speedup" => (1.0, 2.0),
            "freezehit" => (0.1, 0.1),
            "rampin" => (0.5, 1.0),
            "rampout" => (1.0, 0.5),
            _ => (0.5, 1.0)
        };
        double mean = fromRate + ((toRate - fromRate) * 0.5);
        List<JsonObject> ops =
        [
            StagedOp(new { type = "setProperty", itemId = clip.Id, key = "playbackRate", value = mean }),
            StagedOp(new { type = "setProperty", itemId = clip.Id, key = "speedRamp", value = new { fromRate, toRate, easing = "easeInOut" } })
        ];
        return (StagedGroup($"Speed ramp {WordOf(action, "ramp") ?? "slowmo"} over {anchorAlias}", ops, [clip.Id], EditProposalView.IsUserOwned(clip), action.Reason), null);
    }

    public static (EditProposalGroup? Group, string? Why) CompileAddFlash(
        TimelineAction action, EditTimeline document, EditProposalView view, double fps)
    {
        string anchorAlias = action.Ids.Count > 0 ? action.Ids[0] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out ViewMoment? moment))
            return (null, $"AddFlash: '{anchorAlias}' is not an offered item");

        long start = moment?.Frame ?? Math.Max(anchor.RecordIn, view.InFrame);
        double seconds = WordOf(action, "length") switch { "long" => 0.40, "medium" => 0.20, _ => 0.10 };
        double peak = WordOf(action, "intensity") switch { "subtle" => 0.30, "strong" => 0.85, _ => 0.55 };
        long length = Math.Max(1, (long)Math.Round(seconds * fps));
        long peakFrames = Math.Max(1, (long)Math.Ceiling(seconds * FlashPeakShare * fps - 1e-9));
        List<Keyframe<double>> keys = [new(start, peak, InterpKind.Step)];
        if (peakFrames < length)
            keys.Add(new(start + peakFrames, peak / 2, InterpKind.Step));
        string colour = WordOf(action, "colour") ?? "white";
        string hex = colour switch { "warm" => "#FFD699", "cool" => "#AACDFF", _ => "#FFFFFF" };
        GeneratorClip flash = new(Guid.NewGuid(), "Flash", start, start + length, "flash",
            new Dictionary<string, object> { ["color"] = hex }, Opacity: new Keyframed<double>(peak, keys))
        {
            Intent = new ItemIntent("flash", anchorAlias, colour)
        };
        List<JsonObject> ops = [TrackOp(document, TrackKind.Video, "Flash", out Guid trackId), PlaceOp(trackId, flash)];
        return (StagedGroup($"Flash over {anchorAlias}", ops, [anchor.Id, flash.Id], false, action.Reason), null);
    }

    public static (EditProposalGroup? Group, string? Why) CompileApplyRegionEffect(
        TimelineAction action, EditTimeline document, EditProposalView view)
    {
        string anchorAlias = action.Ids.Count > 1 ? action.Ids[1] : "";
        if (!TryAnchor(anchorAlias, view, document, out Item anchor, out _))
            return (null, $"ApplyRegionEffect: '{anchorAlias}' is not an offered item");
        if (anchor is not MediaClip clip)
            return (null, $"ApplyRegionEffect: {anchorAlias} is not a video clip");
        if (action.Ids.Count < 3 || !Guid.TryParse(action.Ids[2], out Guid analysis))
            return (null, "ApplyRegionEffect: no video analysis was resolved for this region");
        string effectWord = WordOf(action, "effect") ?? "";
        if (!EditTimelineValidator.RegionEffectWords.Contains(effectWord))
            return (null, $"ApplyRegionEffect: '{effectWord}' is not an effect word");

        List<RegionClipEffect> effects = clip.RegionEffects?.ToList() ?? [];
        if (effects.Count >= EditTimelineValidator.MaxRegionEffects)
            return (null, $"ApplyRegionEffect: {anchorAlias} already has {EditTimelineValidator.MaxRegionEffects} effects on an object");
        string track = action.Ids[0];
        if (effects.Any(e => e.Mask is { } mask
                && mask.AnalysisStepResultId == analysis
                && string.Equals(e.Effect, effectWord, StringComparison.Ordinal)
                && (mask.TrackIds ?? []).SequenceEqual([track])))
            return (null, $"ApplyRegionEffect: {anchorAlias} already has {effectWord} on {track}");

        effects.Add(new RegionClipEffect(
            effectWord,
            0.6,
            new ShapeMask(ShapeMask.SegmentationKind, Invert: false, AnalysisStepResultId: analysis, TrackIds: [track], FeatherPx: 0),
            Enabled: true));
        JsonArray value = (JsonArray)JsonSerializer.SerializeToNode(effects, EditTimelineJson.Options)!;
        List<JsonObject> ops = [StagedOp(new { type = "setProperty", itemId = clip.Id, key = "regionEffects", value })];
        return (StagedGroup($"Apply {effectWord} to {track} over {anchorAlias}", ops, [clip.Id], EditProposalView.IsUserOwned(clip), action.Reason), null);
    }
}
