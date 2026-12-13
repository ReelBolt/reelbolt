using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Proposals;

namespace ReelBolt.Shared.Editing;

/// <summary>The outcome of one op: the new document and the program that undoes it, or a typed refusal.</summary>
public sealed record OpApplyResult(EditTimeline? Document, IReadOnlyList<JsonObject>? Inverse, PrimitiveRefusal? Refusal)
{
    /// <summary>True when the op applied.</summary>
    public bool Applied => Refusal is null;

    internal static OpApplyResult Ok(EditTimeline document, IReadOnlyList<JsonObject> inverse) => new(document, inverse, null);

    internal static OpApplyResult Refused(PrimitiveRefusal refusal) => new(null, null, refusal);
}

/// <summary>The outcome of a batch: the final document and each step's inverse program, or a typed refusal.</summary>
public sealed record OpBatchResult(EditTimeline? Document, IReadOnlyList<IReadOnlyList<JsonObject>>? Inverses, PrimitiveRefusal? Refusal)
{
    /// <summary>True when every op applied.</summary>
    public bool Applied => Refusal is null;

    /// <summary>The whole undo program: each step's inverse, in reverse order.</summary>
    public IReadOnlyList<JsonObject> UndoProgram =>
        Inverses is null
            ? []
            : Inverses.Reverse().SelectMany(step => step).ToList();

    internal static OpBatchResult Ok(EditTimeline document, IReadOnlyList<IReadOnlyList<JsonObject>> inverses) => new(document, inverses, null);

    internal static OpBatchResult Refused(PrimitiveRefusal refusal) => new(null, null, refusal);
}

/// <summary>
/// C# port of the browser's closed op engine (<c>web/lib/editing/engine/apply.ts</c>): the ops the staged
/// MCP tools emit today, executed on the timeline's JSON so every field the engine does not touch is carried through.
/// Refusals are typed, never thrown. The structural extract op is delegated to <see cref="TimelinePrimitives"/>.
/// </summary>
public sealed class EditTimelineOpsApplier
{
    private const int MaxReverseFrames = 1800;
    private const int MaxKeyframes = EditTimelineValidator.MaxKeyframes;
    private const int MaxEffects = EditTimelineValidator.MaxEffects;
    private const int MaxRegionEffects = EditTimelineValidator.MaxRegionEffects;
    private const int MaxGradeNodes = EditTimelineValidator.MaxGradeNodes;
    private const int MaxCurvePoints = EditTimelineValidator.MaxCurvePoints;
    private const int MaxInsertPlates = EditTimelineValidator.MaxInsertPlates;
    private const double MaxBlurAmount = EditTimelineValidator.MaxBlurAmount;

    private static readonly string[] TransformParams = ["positionX", "positionY", "scale", "scaleY", "rotation", "opacity"];

    private static readonly string[] InterpKinds =
    [
        "linear", "easeInQuad", "easeOutQuad", "easeInOutQuad", "easeInCubic", "easeOutCubic", "easeInOutCubic", "step",
    ];

    private static readonly string[] KeyframeInterpKinds = [.. InterpKinds, "smoothstep"];

    private static readonly string[] PictureOnlyItemTypes = ["titleClip", "caption", "generatorClip", "insertClip", "adjustmentClip"];

    private static readonly string[] SourceOffsetItemTypes = ["mediaClip", "compoundClip", "multicamClip"];

    private static readonly string[] ItemTypes =
    [
        "mediaClip", "titleClip", "generatorClip", "insertClip", "caption", "transition", "compoundClip", "multicamClip", "adjustmentClip",
    ];

    private static readonly Regex LinkIdPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.Compiled);

    private static readonly Regex HexColor = new("^#[0-9a-fA-F]{6}$", RegexOptions.Compiled);

    private static readonly HashSet<string> RequiredPropertyKeys = new(StringComparer.Ordinal)
    {
        "name", "transitionType", "generatorType", "assetRef", "sequenceId", "activeAngleId", "angles",
    };

    private static readonly HashSet<string> BandEditKeys = new(StringComparer.Ordinal) { "template", "position", "fontSize", "transform" };

    private static readonly string[] BandRestoreOrder = ["fontSize", "transform", "template", "position", "box", "band", "subtext", "fadeMs"];

    private static readonly HashSet<string> BandFieldKeys = new(StringComparer.Ordinal) { "band", "subtext", "fadeMs", "template", "position", "transform" };

    private static readonly HashSet<string> MediaDepthKeys = new(StringComparer.Ordinal) { "fadeInFrames", "fadeOutFrames", "reverse", "hold", "gainDb", "transform" };

    private static readonly Dictionary<string, string[]> Allowlist = new(StringComparer.Ordinal)
    {
        ["mediaClip"] = ["name", "enabled", "playbackRate", "sourceIn", "gainDb", "transform", "crop", "reverse", "sourceRotation", "hold", "fadeInFrames", "fadeOutFrames", "assetRef", "grade", "mask", "keyer", "effects", "regionEffects", "stabilize", "reframe", "retimeQuality", "cornerPin", "channelMap", "linkId", "inputProfile", "blendMode", "intent", "speedRamp", "whips", "border", "purpose", "overlay", "audio"],
        ["titleClip"] = ["name", "enabled", "text", "fontSize", "fontFamily", "color", "template", "position", "transform", "intent", "box", "sizePolicy", "legibilityFloor", "band", "subtext", "fadeMs"],
        ["generatorClip"] = ["name", "enabled", "generatorType", "generatorConfig", "intent", "opacity", "purpose"],
        ["insertClip"] = ["name", "enabled", "matte", "quad", "intent", "surface", "reflections", "plates"],
        ["caption"] = ["name", "enabled", "text", "language", "look", "position", "intent"],
        ["transition"] = ["name", "enabled", "transitionType", "easing", "intent", "audioRamp"],
        ["compoundClip"] = ["name", "enabled", "sourceIn", "sequenceId", "intent"],
        ["multicamClip"] = ["name", "enabled", "sourceIn", "gainDb", "activeAngleId", "cuts", "angles", "audioSource", "intent"],
        ["adjustmentClip"] = ["name", "enabled", "grade", "effects", "intent"],
    };

    private static readonly Dictionary<string, (double Min, double Max, bool ExclusiveMin)> KeyframeRanges = new(StringComparer.Ordinal)
    {
        ["gainDb"] = (-60, 20, false),
        ["positionX"] = (-2, 2, false),
        ["positionY"] = (-2, 2, false),
        ["scale"] = (0, 8, true),
        ["scaleY"] = (0, 8, true),
        ["rotation"] = (-360, 360, false),
        ["opacity"] = (0, 1, false),
    };

    private readonly TimelinePrimitives _primitives = new();

    /// <summary>Applies one op to a document; the input is never written to. Refusals are typed, never thrown.</summary>
    public OpApplyResult Apply(EditTimeline document, JsonObject op)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(op);
        try
        {
            JsonObject before = ToNode(document);
            string opType = Str(op, "type") ?? "op";
            (JsonObject after, List<JsonObject> inverse) = ApplyWithTransitions(before, op);
            VerifyInverse(before, after, inverse, opType);
            EditTimeline edited = FromNode(after);
            AssertStructure(edited, opType);
            return OpApplyResult.Ok(edited, inverse);
        }
        catch (OpsRefusalException refusal)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (TimelinePrimitiveException refusal)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (OverflowException e)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Overflow, $"a frame computation overflowed: {e.Message}", "op"));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or InvalidCastException or NullReferenceException or ArgumentException)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.InvalidItem, $"malformed input: {e.Message}", Str(op, "type") ?? "op"));
        }
        catch (Exception e)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Internal, $"unexpected failure: {e.GetType().Name}", Str(op, "type") ?? "op"));
        }
    }

    /// <summary>Applies a program left to right on one working copy; all or nothing.</summary>
    public OpBatchResult ApplyBatch(EditTimeline document, IReadOnlyList<JsonObject> ops)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(ops);
        if (ops.Count == 0) return OpBatchResult.Ok(document, []);

        string opType = "batch";
        try
        {
            JsonObject work = ToNode(document);
            List<IReadOnlyList<JsonObject>> inverses = [];
            foreach (JsonObject op in ops)
            {
                opType = Str(op, "type") ?? "op";
                (JsonObject next, List<JsonObject> inverse) = ApplyWithTransitions(work, op);
                next = ToNode(FromNode(next));
                VerifyInverse(work, next, inverse, opType);
                work = next;
                AssertStructure(FromNode(work), opType);
                inverses.Add(inverse);
            }

            return OpBatchResult.Ok(FromNode(work), inverses);
        }
        catch (OpsRefusalException refusal)
        {
            return OpBatchResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (TimelinePrimitiveException refusal)
        {
            return OpBatchResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (OverflowException e)
        {
            return OpBatchResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Overflow, $"a frame computation overflowed: {e.Message}", opType));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or InvalidCastException or NullReferenceException or ArgumentException)
        {
            return OpBatchResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.InvalidItem, $"malformed input: {e.Message}", opType));
        }
        catch (Exception e)
        {
            return OpBatchResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Internal, $"unexpected failure: {e.GetType().Name}", opType));
        }
    }

    /// <summary>
    /// Compiles a group of source-second cuts into the browser's ripple cut program (blade at each edge,
    /// extract the middle) and returns the resulting document plus that program's inverse.
    /// </summary>
    public OpApplyResult ApplyCuts(EditTimeline document, IReadOnlyList<EditProposalCut> cuts, double fps, Func<Guid> newItemId) =>
        ApplyCuts(document, cuts, fps, newItemId, out _);

    /// <summary>
    /// As <see cref="ApplyCuts(EditTimeline, IReadOnlyList{EditProposalCut}, double, Func{Guid})"/>, also returning the ripple-cut program
    /// it compiled and applied, for the caller's op log.
    /// </summary>
    public OpApplyResult ApplyCuts(
        EditTimeline document, IReadOnlyList<EditProposalCut> cuts, double fps, Func<Guid> newItemId, out List<JsonObject> program)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(newItemId);
        program = [];
        try
        {
            program = CompileCuts(ToNode(document), cuts, fps, newItemId);
            OpBatchResult replayed = ApplyBatch(document, program);
            return replayed.Applied
                ? OpApplyResult.Ok(replayed.Document!, replayed.UndoProgram)
                : OpApplyResult.Refused(replayed.Refusal!);
        }
        catch (OpsRefusalException refusal)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (TimelinePrimitiveException refusal)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (OverflowException e)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Overflow, $"a frame computation overflowed: {e.Message}", "cuts"));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or InvalidCastException or NullReferenceException or ArgumentException)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.InvalidItem, $"malformed input: {e.Message}", "cuts"));
        }
        catch (Exception e)
        {
            return OpApplyResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Internal, $"unexpected failure: {e.GetType().Name}", "cuts"));
        }
    }

    private List<JsonObject> CompileCuts(JsonObject doc, IReadOnlyList<EditProposalCut> cuts, double fps, Func<Guid> newItemId)
    {
        List<JsonObject> program = [];
        JsonObject live = (JsonObject)doc.DeepClone();
        List<(string TrackId, EditProposalCut Cut)> resolved = [];
        foreach (EditProposalCut cut in cuts)
        {
            (JsonObject Track, JsonObject Clip)? found = FindClipAnywhere(live, cut.ItemId.ToString());
            if (found is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the clip it cuts is no longer on the timeline.", "cuts");
            if (found.Value.Clip["reverse"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.True) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the clip it cuts is reversed or a freeze frame.", "cuts");
            if (found.Value.Clip["hold"] is JsonValue hv && hv.GetValueKind() == JsonValueKind.True) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the clip it cuts is reversed or a freeze frame.", "cuts");
            resolved.Add((Str(found.Value.Track, "id")!, cut));
        }

        foreach (JsonNode? trackNode in doc["tracks"]!.AsArray())
        {
            JsonObject track = trackNode!.AsObject();
            string trackId = Str(track, "id")!;
            List<(long Start, long End)> spans = [];
            foreach ((string TrackId, EditProposalCut Cut) entry in resolved.Where(r => r.TrackId == trackId))
            {
                EditProposalCut cut = entry.Cut;
                JsonObject? clip = FindClipOnTrack(live, trackId, cut.ItemId.ToString());
                if (clip is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the clip it cuts is no longer on the timeline.", "cuts");
                double rate = RateOf(clip);
                long sourceIn = clip["sourceIn"] is JsonValue si && si.GetValueKind() == JsonValueKind.Number ? (long)Num(si) : 0;
                long recordIn = Frame(clip, "recordIn");
                long recordOut = Frame(clip, "recordOut");
                long duration = recordOut - recordIn;
                long sourceEnd = sourceIn + (long)Math.Round(duration * rate, MidpointRounding.AwayFromZero);
                long silenceStart = (long)Math.Round(cut.StartSec * fps, MidpointRounding.AwayFromZero);
                long silenceEnd = (long)Math.Round(cut.EndSec * fps, MidpointRounding.AwayFromZero);
                if (silenceEnd <= sourceIn || silenceStart >= sourceEnd) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the part it cuts is no longer in the clip.", "cuts");

                if (silenceStart < sourceIn - 1 || silenceEnd > sourceEnd + 1)
                {
                    bool split = Items(track)
                        .Select(i => i!.AsObject())
                        .Where(i => Str(i, "type") == "mediaClip" && !SameId(i["id"], cut.ItemId.ToString()))
                        .Any(i =>
                        {
                            long siblingIn = i["sourceIn"] is JsonValue s && s.GetValueKind() == JsonValueKind.Number ? (long)Num(s) : 0;
                            long siblingEnd = siblingIn + (long)Math.Round((Frame(i, "recordOut") - Frame(i, "recordIn")) * RateOf(i), MidpointRounding.AwayFromZero);
                            return SameAsset(i, clip) && RateOf(i) == rate && siblingIn < silenceEnd && siblingEnd > silenceStart
                                && (siblingIn >= sourceEnd - 1 || siblingEnd <= sourceIn + 1);
                        });
                    if (split) throw Refuse(PrimitiveRefusalReason.InvalidItem, "the part it cuts is no longer all in one clip.", "cuts");
                }

                long startFrame = silenceStart <= sourceIn + 1 ? recordIn : recordIn + Math.Max(0, (long)Math.Ceiling((silenceStart - sourceIn) / rate));
                long endFrame = silenceEnd >= sourceEnd - 1 ? recordOut : recordIn + Math.Min(duration, (long)Math.Floor((silenceEnd - sourceIn) / rate));
                if (endFrame > startFrame) spans.Add((startFrame, endFrame));
            }

            if (spans.Count == 0) continue;
            List<(long Start, long End)> merged = NormalizeSpans(spans);
            program.AddRange(CompileRippleCut(live, trackId, merged, newItemId));
        }

        return program;
    }

    private static (JsonObject Track, JsonObject Clip)? FindClipAnywhere(JsonObject doc, string itemId)
    {
        foreach (JsonNode? trackNode in doc["tracks"]!.AsArray())
        {
            JsonObject track = trackNode!.AsObject();
            JsonObject? clip = Items(track).Select(i => i!.AsObject()).FirstOrDefault(i => SameId(i["id"], itemId));
            if (clip is not null) return (track, clip);
        }

        return null;
    }

    private static double RateOf(JsonObject clip) =>
        clip["playbackRate"] is JsonValue pr && pr.GetValueKind() == JsonValueKind.Number && Num(pr) > 0 ? Num(pr) : 1;

    private static bool SameAsset(JsonObject a, JsonObject b)
    {
        string Key(JsonObject o)
        {
            JsonObject? asset = o["assetRef"] as JsonObject;
            return asset is null
                ? string.Empty
                : $"{Str(asset, "kind")}|{Str(asset, "projectFileId")}|{Str(asset, "stepResultId")}";
        }

        return Key(a) == Key(b);
    }

    private static List<(long Start, long End)> NormalizeSpans(IEnumerable<(long Start, long End)> spans)
    {
        List<(long Start, long End)> sorted = spans.Where(s => s.End > s.Start).OrderBy(s => s.Start).ToList();
        List<(long Start, long End)> merged = [];
        foreach ((long start, long end) in sorted)
        {
            if (merged.Count > 0 && start <= merged[^1].End) merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
            else merged.Add((start, end));
        }

        return merged;
    }

    private List<JsonObject> CompileRippleCut(JsonObject live, string trackId, IReadOnlyList<(long Start, long End)> spans, Func<Guid> newItemId)
    {
        List<JsonObject> ops = [];
        foreach ((long start, long end) in spans.OrderByDescending(s => s.Start))
        {
            JsonObject? liveTrack = TrackById(live, trackId);
            if (liveTrack is null) break;
            List<(long RecordIn, long RecordOut, string Id)> clips = Items(liveTrack)
                .Select(i => i!.AsObject())
                .Where(i => Str(i, "type") == "mediaClip" && Frame(i, "recordIn") < end && Frame(i, "recordOut") > start)
                .Select(i => (RecordIn: Frame(i, "recordIn"), RecordOut: Frame(i, "recordOut"), Id: Str(i, "id")!))
                .OrderByDescending(c => c.RecordIn)
                .ToList();

            foreach ((long clipIn, long clipOut, string id) in clips)
            {
                long cutStart = Math.Max(clipIn, start);
                long cutEnd = Math.Min(clipOut, end);
                if (cutEnd <= cutStart) continue;

                string removedId = id;
                if (cutEnd < clipOut)
                {
                    JsonObject blade = BladeOp(removedId, cutEnd, newItemId().ToString());
                    ops.Add(blade);
                    (live, _) = ApplyOp(live, blade);
                }

                if (cutStart > clipIn)
                {
                    string headId = newItemId().ToString();
                    JsonObject blade = BladeOp(removedId, cutStart, headId);
                    ops.Add(blade);
                    (live, _) = ApplyOp(live, blade);
                    removedId = headId;
                }

                JsonObject extract = new() { ["type"] = "extract", ["itemId"] = removedId };
                ops.Add(extract);
                (live, _) = ApplyOp(live, extract);
            }
        }

        return ops;
    }

    private static JsonObject? FindClipOnTrack(JsonObject doc, string trackId, string itemId)
    {
        JsonObject? track = TrackById(doc, trackId);
        return track is null ? null : Items(track).Select(i => i!.AsObject()).FirstOrDefault(i => SameId(i["id"], itemId));
    }

    private static JsonObject BladeOp(string itemId, long atFrame, string newItemId) => new()
    {
        ["type"] = "blade",
        ["itemId"] = itemId,
        ["atFrame"] = atFrame,
        ["newItemId"] = newItemId,
    };

    private (JsonObject Doc, List<JsonObject> Inverse) ApplyWithTransitions(JsonObject before, JsonObject op)
    {
        string type = Str(op, "type") ?? throw Refuse(PrimitiveRefusalReason.UnknownOp, "an op must carry a type", "op");
        if (type is "extract" or "insert")
        {
            (JsonObject doc, List<JsonObject> inverse) = ApplyOp(before, op);
            AssertTransitionsFlushAfter(before, doc, type);
            return (doc, inverse);
        }

        (JsonObject first, List<JsonObject> firstInverse) = ApplyOp((JsonObject)before.DeepClone(), op);
        string? subject = Str(op, "itemId");
        List<string> unseated = UnseatedBy(before, first, subject);
        if (unseated.Count == 0)
        {
            AssertTransitionsFlushAfter(before, first, type);
            return (first, firstInverse);
        }

        JsonObject without = (JsonObject)before.DeepClone();
        List<(string TrackId, JsonObject Transition)> removed = [];
        foreach (string id in unseated)
        {
            (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(without, id, type);
            items.RemoveAt(index);
            removed.Add((Str(track, "id")!, (JsonObject)item.DeepClone()));
        }

        (JsonObject rerun, List<JsonObject> rerunInverse) = ApplyOp(without, op);
        List<JsonObject> putBack = [];
        foreach ((string trackId, JsonObject transition) in removed)
        {
            JsonObject? host = TrackById(rerun, trackId);
            int at = host is null ? 0 : CanonicalIndex(Items(host), Frame(transition, "recordIn"));
            putBack.Add(new JsonObject { ["type"] = "insert", ["trackId"] = trackId, ["index"] = at, ["item"] = transition.DeepClone() });
        }

        AssertTransitionsFlushAfter(before, rerun, type);
        return (rerun, [.. rerunInverse, .. putBack]);
    }

    private void VerifyInverse(JsonObject before, JsonObject after, IReadOnlyList<JsonObject> inverse, string op)
    {
        if (JsonNode.DeepEquals(after, before)) return;
        JsonObject replayed = (JsonObject)after.DeepClone();
        foreach (JsonObject step in inverse) (replayed, _) = ApplyWithTransitions(replayed, step);
        if (!JsonNode.DeepEquals(replayed, before))
        {
            throw Refuse(PrimitiveRefusalReason.InexactInverse, "the op's inverse program does not restore the input document exactly", op);
        }
    }

    private (JsonObject Doc, List<JsonObject> Inverse) ApplyOp(JsonObject doc, JsonObject op)
    {
        string type = Str(op, "type") ?? throw Refuse(PrimitiveRefusalReason.UnknownOp, "an op must carry a type", "op");
        return type switch
        {
            "extract" => ApplyExtract(doc, op),
            "insert" => ApplyInsert(doc, op),
            "overwrite" => ApplyOverwrite(doc, op),
            "lift" => ApplyLift(doc, op),
            "trim" => ApplyTrim(doc, op),
            "blade" => ApplyBlade(doc, op),
            "setProperty" => ApplySetProperty(doc, op),
            "addMarker" => ApplyAddMarker(doc, op),
            "setMarker" => ApplySetMarker(doc, op),
            "removeMarker" => ApplyRemoveMarker(doc, op),
            "placeOnTop" => ApplyPlaceOnTop(doc, op),
            "addTrack" => ApplyAddTrack(doc, op),
            "removeTrack" => ApplyRemoveTrack(doc, op),
            "setColorGroup" => ApplySetColorGroup(doc, op),
            "deleteGap" => ApplyDeleteGap(doc, op),
            "closeGaps" => ApplyCloseGaps(doc, op),
            "move" => ApplyMove(doc, op),
            "append" => ApplyAppend(doc, op),
            "replace" => ApplyReplace(doc, op),
            "fitToFill" => ApplyFitToFill(doc, op),
            "join" => ApplyJoin(doc, op),
            "nudge" => ApplyNudge(doc, op),
            "moveTrack" => ApplyMoveTrack(doc, op),
            "setTrackProperty" => ApplySetTrackProperty(doc, op),
            "setTimelineSettings" => ApplySetTimelineSettings(doc, op),
            "setInOut" => ApplySetInOut(doc, op),
            "setKeyframe" => ApplySetKeyframe(doc, op),
            "removeKeyframe" => ApplyRemoveKeyframe(doc, op),
            "moveKeyframe" => ApplyMoveKeyframe(doc, op),
            "retime" => ApplyRetime(doc, op),
            "addTransition" => ApplyAddTransition(doc, op),
            "removeTransition" => ApplyRemoveTransition(doc, op),
            "setSequence" => ApplySetSequence(doc, op),
            "setBus" => ApplySetBus(doc, op),
            _ => throw Refuse(PrimitiveRefusalReason.UnsupportedOp, $"unsupported edit op '{type}'", type),
        };
    }

    private (JsonObject, List<JsonObject>) ApplyExtract(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "extract");
        (JsonObject track, JsonArray _, int __, JsonObject item) = RequireItem(doc, itemId, "extract");
        string trackId = Str(track, "id")!;
        long recordIn = Frame(item, "recordIn");
        JsonObject original = (JsonObject)item.DeepClone();

        PrimitiveResult result = _primitives.RippleRemove(FromNode(doc), itemId);
        if (!result.Applied) throw Refuse(result.Refusal!.Reason, result.Refusal.Message, result.Refusal.Op);
        JsonObject after = ToNode(result.Edit!.Document);

        JsonObject? host = TrackById(after, trackId);
        int at = host is null ? 0 : CanonicalIndex(Items(host), recordIn);
        return (after, [new JsonObject { ["type"] = "insert", ["trackId"] = trackId, ["index"] = at, ["item"] = original }]);
    }

    private (JsonObject, List<JsonObject>) ApplyInsert(JsonObject doc, JsonObject op)
    {
        string trackId = RequireString(op, "trackId", "insert");
        if (op["item"] is not JsonObject itemNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "insert.item must be an object", "insert");
        JsonObject item = (JsonObject)itemNode.DeepClone();
        string itemId = CanonicalId(RequireString(item, "id", "insert"));
        item["id"] = itemId;
        (JsonObject track, JsonArray items, int _, JsonObject _) = RequireItemTrack(doc, trackId, "insert");
        _ = track;
        int canonical = CanonicalIndex(items, Frame(item, "recordIn"));
        JsonObject? following = canonical < items.Count ? items[canonical]!.AsObject() : null;
        long ripple = following is null ? 0 : Math.Max(0, Frame(item, "recordOut") - Frame(following, "recordIn"));

        PrimitiveResult result = _primitives.InsertClip(FromNode(doc), trackId, item);
        if (!result.Applied) throw Refuse(result.Refusal!.Reason, result.Refusal.Message, result.Refusal.Op);
        JsonObject after = ToNode(result.Edit!.Document);
        JsonObject inverse = ripple == 0
            ? new JsonObject { ["type"] = "lift", ["itemId"] = itemId }
            : new JsonObject { ["type"] = "extract", ["itemId"] = itemId };
        return (after, [inverse]);
    }

    private static (JsonObject, List<JsonObject>) ApplyOverwrite(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "overwrite");
        if (op["item"] is not JsonObject replacementNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "overwrite.item must be an object", "overwrite");
        JsonObject replacement = (JsonObject)replacementNode.DeepClone();
        if (!SameId(replacement["id"], itemId)) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"overwrite must keep the item id: addressed '{itemId}', got '{Str(replacement, "id")}'", "overwrite");

        (JsonObject track, JsonArray items, int index, JsonObject original) = RequireItem(doc, itemId, "overwrite");
        AssertItemShape(replacement, "overwrite.item", "overwrite");
        AssertItemFitsTrack(replacement, track, "overwrite", "overwrite.item");
        JsonObject? previous = index > 0 ? items[index - 1]!.AsObject() : null;
        JsonObject? following = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        if (previous is not null && Frame(previous, "recordOut") > Frame(replacement, "recordIn")) throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the new span starts at {Frame(replacement, "recordIn")}, overlapping the previous item which ends at {Frame(previous, "recordOut")}", "overwrite");
        if (following is not null && Frame(replacement, "recordOut") > Frame(following, "recordIn")) throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the new span ends at {Frame(replacement, "recordOut")}, overlapping the following item which starts at {Frame(following, "recordIn")}", "overwrite");

        items[index] = replacement;
        return (doc, [new JsonObject { ["type"] = "overwrite", ["itemId"] = itemId, ["item"] = original.DeepClone() }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyLift(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "lift");
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, itemId, "lift");
        items.RemoveAt(index);
        int at = CanonicalIndex(items, Frame(item, "recordIn"));
        return (doc, [new JsonObject { ["type"] = "insert", ["trackId"] = Str(track, "id")!, ["index"] = at, ["item"] = item.DeepClone() }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyTrim(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "trim");
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, itemId, "trim");
        if (Str(item, "type") == "multicamClip")
        {
            throw Refuse(PrimitiveRefusalReason.UnsupportedOp, "trim on a multicamClip is not supported: its angle cuts are not translated here", "trim");
        }

        string edge = RequireString(op, "edge", "trim");
        string mode = RequireString(op, "mode", "trim");
        if (edge is not ("in" or "out")) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"edge must be 'in' or 'out', found '{edge}'", "trim");
        if (!IsInteger(op["deltaFrames"])) throw Refuse(PrimitiveRefusalReason.InvalidDelta, $"deltaFrames must be an integer, found {op["deltaFrames"]?.ToJsonString() ?? "absent"}", "trim");
        long deltaFrames = Frame(op, "deltaFrames");

        JsonObject? previous = index > 0 ? items[index - 1]!.AsObject() : null;
        JsonObject? following = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        long? sourceIn = SourceOffset(item);

        double low = double.NegativeInfinity;
        double high = double.PositiveInfinity;
        void AtLeast(double value) => low = Math.Max(low, value);
        void AtMost(double value) => high = Math.Min(high, value);
        void DurationBounds(JsonObject target, int sign)
        {
            double length = DurationOf(target);
            double min = MinDurationOf(target) - length;
            double max = MaxDurationOf(target) - length;
            if (sign == 1)
            {
                AtLeast(min);
                AtMost(max);
            }
            else
            {
                AtMost(-min);
                AtLeast(-max);
            }
        }

        switch (mode)
        {
            case "ripple":
                if (edge == "out")
                {
                    DurationBounds(item, 1);
                    EdgeSourceBound(item, "out", AtLeast, AtMost);
                }
                else
                {
                    DurationBounds(item, -1);
                    EdgeSourceBound(item, "in", AtLeast, AtMost);
                }

                break;

            case "roll":
                if (edge == "out")
                {
                    if (following is null) throw Refuse(PrimitiveRefusalReason.MissingNeighbour, "roll on the out edge needs a following item", "trim");
                    DurationBounds(item, 1);
                    EdgeSourceBound(item, "out", AtLeast, AtMost);
                    DurationBounds(following, -1);
                    EdgeSourceBound(following, "in", AtLeast, AtMost);
                }
                else
                {
                    if (previous is null) throw Refuse(PrimitiveRefusalReason.MissingNeighbour, "roll on the in edge needs a preceding item", "trim");
                    DurationBounds(item, -1);
                    EdgeSourceBound(item, "in", AtLeast, AtMost);
                    DurationBounds(previous, 1);
                    EdgeSourceBound(previous, "out", AtLeast, AtMost);
                }

                break;

            case "slip":
                if (sourceIn is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, "slip changes only sourceIn, and this item carries none (only a mediaClip has a source offset)", "trim");
                AtLeast(-FramesWithin(sourceIn.Value, SourceRate(item)));
                break;

            case "slide":
                if (edge == "out")
                {
                    if (following is null) throw Refuse(PrimitiveRefusalReason.MissingNeighbour, "slide on the out edge needs a following item", "trim");
                    AtLeast(-Frame(item, "recordIn"));
                    if (previous is not null) AtLeast(Frame(previous, "recordOut") - Frame(item, "recordIn"));
                    DurationBounds(following, -1);
                    EdgeSourceBound(following, "in", AtLeast, AtMost);
                }
                else
                {
                    if (previous is null) throw Refuse(PrimitiveRefusalReason.MissingNeighbour, "slide on the in edge needs a preceding item", "trim");
                    DurationBounds(previous, 1);
                    EdgeSourceBound(previous, "out", AtLeast, AtMost);
                    if (following is not null) AtMost(Frame(following, "recordIn") - Frame(item, "recordOut"));
                }

                JsonObject? untouched = edge == "out" ? previous : following;
                bool flushSide = edge == "out"
                    ? untouched is not null && Frame(untouched, "recordOut") == Frame(item, "recordIn")
                    : untouched is not null && Frame(untouched, "recordIn") == Frame(item, "recordOut");
                if (Str(item, "type") == "transition" && untouched is not null && flushSide)
                {
                    AtLeast(0);
                    AtMost(0);
                }

                break;

            default:
                throw Refuse(PrimitiveRefusalReason.UnsupportedOp, $"unsupported trim mode '{mode}'", "trim");
        }

        if (low > high) throw Refuse(PrimitiveRefusalReason.EmptyTrimRange, $"no delta satisfies this {mode} trim on the {edge} edge (allowed range is empty)", "trim");
        double clamped = Math.Clamp((double)deltaFrames, low, high);
        long effective = clamped >= (double)long.MaxValue ? long.MaxValue
            : clamped <= (double)long.MinValue ? long.MinValue
            : (long)clamped;
        if (effective == 0) effective = 0;

        switch (mode)
        {
            case "ripple":
                if (edge == "out")
                {
                    MoveEdge(item, "out", effective);
                    ShiftRange(items, index + 1, effective);
                }
                else
                {
                    MoveEdge(item, "in", effective);
                    ShiftItem(item, -effective);
                    ShiftRange(items, index + 1, -effective);
                }

                break;

            case "roll":
                if (edge == "out")
                {
                    MoveEdge(item, "out", effective);
                    MoveEdge(following!, "in", effective);
                }
                else
                {
                    MoveEdge(item, "in", effective);
                    MoveEdge(previous!, "out", effective);
                }

                break;

            case "slip":
                WriteSourceOffset(item, sourceIn!.Value + SourceStep(effective, SourceRate(item)));
                break;

            case "slide":
                ShiftItem(item, effective);
                if (edge == "out") MoveEdge(following!, "in", effective);
                else MoveEdge(previous!, "out", effective);
                break;
        }

        return (doc, [new JsonObject { ["type"] = "trim", ["itemId"] = itemId, ["edge"] = edge, ["mode"] = mode, ["deltaFrames"] = effective == 0 ? 0L : -effective }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyBlade(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "blade");
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, itemId, "blade");
        _ = track;
        if (!IsInteger(op["atFrame"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"atFrame must be an integer, found {op["atFrame"]?.ToJsonString() ?? "absent"}", "blade");
        long atFrame = Frame(op, "atFrame");
        if (atFrame <= Frame(item, "recordIn") || atFrame >= Frame(item, "recordOut"))
        {
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"atFrame {atFrame} is not strictly inside the item's span [{Frame(item, "recordIn")}, {Frame(item, "recordOut")})", "blade");
        }

        string itemType = Str(item, "type") ?? "";
        if (itemType == "transition")
        {
            throw Refuse(PrimitiveRefusalReason.UnsupportedOp, "blade on a transition is not supported: its inverse would leave the halves off their cuts", "blade");
        }

        if (itemType == "multicamClip")
        {
            throw Refuse(PrimitiveRefusalReason.UnsupportedOp, "blade on a multicamClip is not supported: its angle cuts are not split or re-seated here", "blade");
        }

        bool transitionAdjacent =
            (index > 0 && Str(items[index - 1]!.AsObject(), "type") == "transition")
            || (index + 1 < items.Count && Str(items[index + 1]!.AsObject(), "type") == "transition");
        if (transitionAdjacent)
        {
            throw Refuse(PrimitiveRefusalReason.UnsupportedOp, "blade next to a transition is not supported: the browser's inverse re-seats the transition (join/restoreTrack), which this applier does not port", "blade");
        }

        string newItemId = CanonicalId(RequireString(op, "newItemId", "blade"));
        RequireFreshItemId(doc, newItemId, "blade");

        JsonObject originalLeft = (JsonObject)item.DeepClone();
        (JsonObject left, JsonObject right) = BladeHalves(item, atFrame, newItemId);
        items[index] = left;
        items.Insert(index + 1, right);

        List<JsonObject> inverse =
        [
            new JsonObject { ["type"] = "lift", ["itemId"] = newItemId },
            new JsonObject { ["type"] = "overwrite", ["itemId"] = itemId, ["item"] = originalLeft },
        ];

        int groupIndex = Str(item, "type") == "mediaClip" ? ColorGroupIndexOf(doc, itemId) : -1;
        if (groupIndex >= 0)
        {
            JsonObject group = doc["colorGroups"]!.AsArray()[groupIndex]!.AsObject();
            JsonObject previous = (JsonObject)group.DeepClone();
            JsonArray clipIds = group["clipIds"]!.AsArray();
            int at = clipIds.Count;
            for (int i = 0; i < clipIds.Count; i++)
            {
                if (StrFromNode(clipIds[i]) == itemId)
                {
                    at = i;
                    break;
                }
            }

            clipIds.Insert(at + 1, JsonValue.Create(newItemId));
            inverse.Insert(0, new JsonObject { ["type"] = "setColorGroup", ["groupId"] = Str(group, "id")!, ["group"] = previous });
        }

        return (doc, inverse);
    }

    private static (JsonObject Left, JsonObject Right) BladeHalves(JsonObject item, long atFrame, string newItemId)
    {
        JsonObject left = (JsonObject)item.DeepClone();
        JsonObject right = (JsonObject)item.DeepClone();
        long head = atFrame - Frame(item, "recordIn");
        long tail = Frame(item, "recordOut") - atFrame;
        left["recordOut"] = atFrame;
        right["id"] = newItemId;
        right["recordIn"] = atFrame;

        long? sourceIn = SourceOffset(item) ?? (SourceOffsetItemTypes.Contains(Str(item, "type") ?? "") ? 0 : null);
        if (sourceIn is not null && !IsHeld(item))
        {
            double rate = SourceRate(item);
            if (IsReversed(item))
            {
                long step = SourceStep(tail, rate);
                if (step != 0) WriteSourceOffset(left, sourceIn.Value + step);
            }
            else
            {
                long step = SourceStep(head, rate);
                if (step != 0 || SourceOffset(item) is not null) WriteSourceOffset(right, sourceIn.Value + step);
            }
        }

        if (Str(item, "type") == "mediaClip")
        {
            if (left.ContainsKey("fadeOutFrames")) left["fadeOutFrames"] = 0L;
            if (right.ContainsKey("fadeInFrames")) right["fadeInFrames"] = 0L;
            if (left.ContainsKey("fadeInFrames")) left["fadeInFrames"] = Math.Min(Frame(left, "fadeInFrames"), head);
            if (right.ContainsKey("fadeOutFrames")) right["fadeOutFrames"] = Math.Min(Frame(right, "fadeOutFrames"), tail);
        }

        return (left, right);
    }

    private static int ColorGroupIndexOf(JsonObject doc, string clipId)
    {
        if (doc["colorGroups"] is not JsonArray groups) return -1;
        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i] is JsonObject group && group["clipIds"] is JsonArray ids && ids.Any(n => SameId(n, clipId))) return i;
        }

        return -1;
    }

    private static (JsonObject, List<JsonObject>) ApplySetProperty(JsonObject doc, JsonObject op)
    {
        string itemId = RequireString(op, "itemId", "setProperty");
        string key = RequireString(op, "key", "setProperty");
        (JsonObject host, JsonArray _, int __, JsonObject item) = RequireItem(doc, itemId, "setProperty");
        string type = Str(item, "type") ?? "";

        if (!Allowlist.TryGetValue(type, out string[]? allowed) || !allowed.Contains(key))
        {
            throw Refuse(PrimitiveRefusalReason.PropertyNotSettable, $"key '{key}' is not settable on a {type} (allowed: {string.Join(", ", allowed ?? [])})", "setProperty");
        }

        bool hasValue = op.ContainsKey("value");
        JsonNode? value = op["value"];
        if (hasValue) AssertPropertyValue(key, value, "setProperty");

        if (type == "titleClip" && item["band"] is JsonObject && BandEditKeys.Contains(key))
        {
            JsonObject snapshot = (JsonObject)item.DeepClone();
            BandTitleEdit.TryApply(item, key, hasValue ? value : null);
            List<JsonObject> bandInverse = [];
            foreach (string restoreKey in BandRestoreOrder)
            {
                bool had = snapshot.ContainsKey(restoreKey);
                bool has = item.ContainsKey(restoreKey);
                if (had == has && JsonNode.DeepEquals(snapshot[restoreKey], item[restoreKey])) continue;
                JsonObject inv = new() { ["type"] = "setProperty", ["itemId"] = itemId, ["key"] = restoreKey };
                if (had) inv["value"] = snapshot[restoreKey]?.DeepClone();
                bandInverse.Add(inv);
            }

            return (doc, bandInverse);
        }

        if (!hasValue && RequiredPropertyKeys.Contains(key))
        {
            throw Refuse(PrimitiveRefusalReason.RequiredPropertyCleared, $"key '{key}' is required by the document invariants and cannot be cleared; set a value instead of undefined", "setProperty");
        }

        if (type == "mediaClip" && key is "speedRamp" or "hold" or "playbackRate")
        {
            bool hold = key == "hold" ? value is JsonValue hv && hv.GetValueKind() == JsonValueKind.True : item["hold"] is JsonValue ih && ih.GetValueKind() == JsonValueKind.True;
            JsonNode? ramp = key == "speedRamp" ? value : item["speedRamp"];
            JsonNode? rate = key == "playbackRate" ? value : item["playbackRate"];
            string? problem = SpeedRampProblem(ramp, "speedRamp", hold, rate, "item");
            if (problem is not null) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"item '{itemId}'.{problem}", "setProperty");
        }

        if (key == "blendMode" && Str(host, "kind") == "audio" && hasValue && StrFromNode(value) != "normal")
        {
            throw Refuse(PrimitiveRefusalReason.BlendModeOnAudioTrack, $"item '{itemId}'.blendMode '{StrFromNode(value)}' is only allowed on a clip on a video track", "setProperty");
        }

        if (type == "mediaClip"
            && ((key == "stabilize" && value is JsonValue sv && sv.GetValueKind() == JsonValueKind.True && (item["regionEffects"] as JsonArray)?.Count > 0)
                || (key == "regionEffects" && value is JsonArray re && re.Count > 0 && item["stabilize"] is JsonValue st && st.GetValueKind() == JsonValueKind.True)))
        {
            throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"item '{itemId}' cannot be stabilised and carry region effects", "setProperty");
        }

        bool hadKey = item.ContainsKey(key);
        JsonNode? previous = hadKey ? item[key]?.DeepClone() : null;

        WriteField(item, key, hasValue ? value?.DeepClone() : null, hasValue);

        if (type == "titleClip" && BandFieldKeys.Contains(key))
        {
            string? problem = BandTitleEdit.StoredProblem(item);
            if (problem is not null) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"item '{itemId}'.{problem}", "setProperty");
        }

        if (type == "mediaClip" && MediaDepthKeys.Contains(key)) AssertMediaDepth(item, $"item '{itemId}'", "setProperty");

        JsonObject inverse = new() { ["type"] = "setProperty", ["itemId"] = itemId, ["key"] = key };
        if (hadKey) inverse["value"] = previous;
        return (doc, [inverse]);
    }

    private static (JsonObject, List<JsonObject>) ApplyAddMarker(JsonObject doc, JsonObject op)
    {
        if (op["marker"] is not JsonObject markerNode) throw Refuse(PrimitiveRefusalReason.InvalidMarker, "addMarker.marker must be an object", "addMarker");
        JsonObject marker = (JsonObject)markerNode.DeepClone();
        AssertMarkerShape(marker, "addMarker.marker", "addMarker");
        string markerId = CanonicalId(Str(marker, "id")!);
        marker["id"] = markerId;
        JsonArray markers = doc["markers"]!.AsArray();
        if (markers.Any(m => SameId(m?.AsObject()?["id"], markerId))) throw Refuse(PrimitiveRefusalReason.MarkerIdInUse, $"marker id '{markerId}' is already in use", "addMarker");

        long frame = Frame(marker, "frame");
        int index = MarkerInsertionIndex(markers.Select(m => m!.AsObject()).ToList(), frame);
        if (op["index"] is not null)
        {
            if (!IsInteger(op["index"])) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be an integer within 0..{markers.Count}, found {op["index"]?.ToJsonString()}", "addMarker");
            long requestedLong = Frame(op, "index");
            if (requestedLong < 0 || requestedLong > markers.Count) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be an integer within 0..{markers.Count}, found {requestedLong}", "addMarker");
            int requested = (int)requestedLong;
            JsonObject? before = requested > 0 ? markers[requested - 1]!.AsObject() : null;
            JsonObject? after = requested < markers.Count ? markers[requested]!.AsObject() : null;
            if (before is not null && Frame(before, "frame") > frame) throw Refuse(PrimitiveRefusalReason.MarkerOrder, $"index {requested} would put frame {frame} after frame {Frame(before, "frame")}, breaking the frame ordering", "addMarker");
            if (after is not null && frame > Frame(after, "frame")) throw Refuse(PrimitiveRefusalReason.MarkerOrder, $"index {requested} would put frame {frame} before frame {Frame(after, "frame")}, breaking the frame ordering", "addMarker");
            index = requested;
        }

        markers.Insert(index, marker);
        return (doc, [new JsonObject { ["type"] = "removeMarker", ["markerId"] = markerId }]);
    }

    private static (JsonObject, List<JsonObject>) ApplySetMarker(JsonObject doc, JsonObject op)
    {
        string markerId = RequireString(op, "markerId", "setMarker");
        JsonArray markers = doc["markers"]!.AsArray();
        int index = -1;
        for (int i = 0; i < markers.Count; i++) if (SameId(markers[i]?.AsObject()?["id"], markerId)) { index = i; break; }
        if (index < 0) throw Refuse(PrimitiveRefusalReason.UnknownMarker, $"unknown marker id '{markerId}'", "setMarker");

        JsonObject marker = markers[index]!.AsObject();
        string canonicalMarkerId = Str(marker, "id")!;
        JsonObject patch = op["patch"] as JsonObject ?? [];
        if (patch.ContainsKey("id") && !SameId(patch["id"], markerId)) throw Refuse(PrimitiveRefusalReason.InvalidMarker, "setMarker must keep the marker id", "setMarker");
        if (patch.ContainsKey("frame"))
        {
            if (!IsInteger(patch["frame"]) || Frame(patch, "frame") < 0) throw Refuse(PrimitiveRefusalReason.InvalidMarker, "a marker frame must be a non-negative integer", "setMarker");
            long frame = Frame(patch, "frame");
            long previousFrame = index > 0 ? Frame(markers[index - 1]!.AsObject(), "frame") : long.MinValue;
            long followingFrame = index + 1 < markers.Count ? Frame(markers[index + 1]!.AsObject(), "frame") : long.MaxValue;
            if (frame < previousFrame || frame > followingFrame)
            {
                throw Refuse(PrimitiveRefusalReason.MarkerOrder, $"frame {frame} would break the marker frame ordering (allowed {previousFrame}..{followingFrame}); removeMarker + addMarker moves a marker past its neighbours", "setMarker");
            }
        }

        JsonObject inversePatch = [];
        foreach ((string patchKey, JsonNode? _) in patch) inversePatch[patchKey] = marker.ContainsKey(patchKey) ? marker[patchKey]?.DeepClone() : null;
        foreach ((string patchKey, JsonNode? patchValue) in patch) WriteField(marker, patchKey, patchValue?.DeepClone(), true);

        AssertMarkerShape(marker, $"markers[{index}]", "setMarker");
        return (doc, [new JsonObject { ["type"] = "setMarker", ["markerId"] = canonicalMarkerId, ["patch"] = inversePatch }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyRemoveMarker(JsonObject doc, JsonObject op)
    {
        string markerId = RequireString(op, "markerId", "removeMarker");
        JsonArray markers = doc["markers"]!.AsArray();
        int index = -1;
        for (int i = 0; i < markers.Count; i++) if (SameId(markers[i]?.AsObject()?["id"], markerId)) { index = i; break; }
        if (index < 0) throw Refuse(PrimitiveRefusalReason.UnknownMarker, $"unknown marker id '{markerId}'", "removeMarker");
        JsonObject removed = (JsonObject)markers[index]!.DeepClone();
        markers.RemoveAt(index);
        return (doc, [new JsonObject { ["type"] = "addMarker", ["marker"] = removed, ["index"] = (long)index }]);
    }

    private static int MarkerInsertionIndex(IReadOnlyList<JsonObject> markers, long frame)
    {
        int index = 0;
        while (index < markers.Count && Frame(markers[index], "frame") <= frame) index++;
        return index;
    }

    private static (JsonObject, List<JsonObject>) ApplyPlaceOnTop(JsonObject doc, JsonObject op)
    {
        string trackId = RequireString(op, "trackId", "placeOnTop");
        if (op["item"] is not JsonObject itemNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "placeOnTop.item must be an object", "placeOnTop");
        JsonObject item = (JsonObject)itemNode.DeepClone();
        (JsonObject track, JsonArray items, int _, JsonObject _) = RequireItemTrack(doc, trackId, "placeOnTop");
        AssertItemShape(item, "placeOnTop.item", "placeOnTop");
        AssertItemFitsTrack(item, track, "placeOnTop", "placeOnTop.item");
        string itemId = CanonicalId(Str(item, "id")!);
        item["id"] = itemId;
        RequireFreshItemId(doc, itemId, "placeOnTop");

        int index = CanonicalIndex(items, Frame(item, "recordIn"));
        long recordIn = Frame(item, "recordIn");
        long recordOut = Frame(item, "recordOut");
        JsonObject? previous = index > 0 ? items[index - 1]!.AsObject() : null;
        JsonObject? following = items.Skip(index).FirstOrDefault()?.AsObject();
        if (previous is not null && Frame(previous, "recordOut") > recordIn) throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the span starts at {recordIn}, overlapping the previous item which ends at {Frame(previous, "recordOut")}", "placeOnTop");
        if (following is not null && recordOut > Frame(following, "recordIn")) throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the span ends at {recordOut}, overlapping the following item which starts at {Frame(following, "recordIn")}", "placeOnTop");

        items.Insert(index, item);
        return (doc, [new JsonObject { ["type"] = "lift", ["itemId"] = itemId }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyAddTrack(JsonObject doc, JsonObject op)
    {
        JsonArray tracks = doc["tracks"]!.AsArray();
        if (!IsInteger(op["index"])) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be between 0 and {tracks.Count}, found {op["index"]?.ToJsonString() ?? "absent"}", "addTrack");
        long indexLong = Frame(op, "index");
        if (indexLong < 0 || indexLong > tracks.Count) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be between 0 and {tracks.Count}, found {indexLong}", "addTrack");
        int index = (int)indexLong;
        if (op["track"] is not JsonObject trackNode) throw Refuse(PrimitiveRefusalReason.InvalidTrack, "addTrack.track must be an object", "addTrack");
        JsonObject track = (JsonObject)trackNode.DeepClone();
        track["id"] = CanonicalId(Str(track, "id") ?? "");
        AssertTrackShape(doc, track, "addTrack.track", "addTrack");
        tracks.Insert(index, track);
        return (doc, [new JsonObject { ["type"] = "removeTrack", ["trackId"] = Str(track, "id")! }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyRemoveTrack(JsonObject doc, JsonObject op)
    {
        string trackId = RequireString(op, "trackId", "removeTrack");
        JsonObject track = RequireTrack(doc, trackId, "removeTrack");
        JsonArray tracks = doc["tracks"]!.AsArray();
        int index = tracks.IndexOf(track);
        tracks.RemoveAt(index);
        return (doc, [new JsonObject { ["type"] = "addTrack", ["index"] = index, ["track"] = track.DeepClone() }]);
    }

    private static (JsonObject, List<JsonObject>) ApplySetColorGroup(JsonObject doc, JsonObject op)
    {
        string groupId = RequireString(op, "groupId", "setColorGroup");
        if (groupId.Length == 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, "groupId must be a non-empty string", "setColorGroup");
        JsonArray groups = doc["colorGroups"] as JsonArray ?? [];
        int index = FindIndexById(groups, groupId);
        JsonObject? previous = index >= 0 ? (JsonObject)groups[index]!.DeepClone() : null;
        JsonObject inverse = new() { ["type"] = "setColorGroup", ["groupId"] = groupId };

        if (!op.ContainsKey("group") || op["group"] is null)
        {
            if (index < 0) throw Refuse(PrimitiveRefusalReason.UnknownItem, $"no colour group '{groupId}' to remove", "setColorGroup");
            groups.RemoveAt(index);
            if (groups.Count == 0) doc.Remove("colorGroups");
            else doc["colorGroups"] = groups;
            if (previous is not null) inverse["group"] = previous;
            return (doc, [inverse]);
        }

        if (op["group"] is not JsonObject groupNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "setColorGroup.group must be an object", "setColorGroup");
        JsonObject group = (JsonObject)groupNode.DeepClone();
        if (Str(group, "id") != groupId || group["clipIds"] is not JsonArray)
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"group.id must equal groupId '{groupId}' and clipIds must be an array", "setColorGroup");
        if (index >= 0) groups[index] = group;
        else groups.Add(group);
        doc["colorGroups"] = groups;
        if (previous is not null) inverse["group"] = previous;
        return (doc, [inverse]);
    }

    private static int FindIndexById(JsonArray items, string id)
    {
        for (int i = 0; i < items.Count; i++) if (Str(items[i]?.AsObject(), "id") == id) return i;
        return -1;
    }

    private static (JsonObject, List<JsonObject>) ApplyDeleteGap(JsonObject doc, JsonObject op)
    {
        const string name = "deleteGap";
        JsonObject track = RequireTrack(doc, RequireString(op, "trackId", name), name);
        if (!IsInteger(op["atFrame"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"atFrame must be an integer, found {op["atFrame"]?.ToJsonString() ?? "absent"}", name);
        long atFrame = Frame(op, "atFrame");
        JsonArray items = Items(track);
        (long Start, long End)? gap = null;
        if (items.Count > 0)
        {
            long leading = Frame(items[0]!.AsObject(), "recordIn");
            if (leading > 0 && atFrame >= 0 && atFrame < leading) gap = (0, leading);
        }

        for (int i = 0; gap is null && i + 1 < items.Count; i++)
        {
            long start = Frame(items[i]!.AsObject(), "recordOut");
            long end = Frame(items[i + 1]!.AsObject(), "recordIn");
            if (end > start && atFrame >= start && atFrame < end) gap = (start, end);
        }

        if (gap is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"frame {atFrame} is not inside a gap on track '{Str(track, "id")}'", name);
        long length = gap.Value.End - gap.Value.Start;
        JsonObject originalTrack = (JsonObject)track.DeepClone();
        List<(string ItemId, long ToRecordIn)> originals = [];
        for (int i = 0; i < items.Count; i++)
        {
            JsonObject item = items[i]!.AsObject();
            if (Frame(item, "recordIn") < gap.Value.End) continue;
            originals.Add((Str(item, "id")!, Frame(item, "recordIn")));
            ShiftItem(item, -length);
        }

        return (doc, RestoreShifted(doc, track, originalTrack, originals));
    }

    private static (JsonObject, List<JsonObject>) ApplyCloseGaps(JsonObject doc, JsonObject op)
    {
        const string name = "closeGaps";
        JsonObject track = RequireTrack(doc, RequireString(op, "trackId", name), name);
        JsonArray items = Items(track);
        if (items.Count <= 1) return (doc, []);

        JsonObject originalTrack = (JsonObject)track.DeepClone();
        List<(string ItemId, long ToRecordIn)> originals = [];
        long cursor = Frame(items[0]!.AsObject(), "recordOut");
        for (int i = 1; i < items.Count; i++)
        {
            JsonObject item = items[i]!.AsObject();
            if (Frame(item, "recordIn") != cursor)
            {
                originals.Add((Str(item, "id")!, Frame(item, "recordIn")));
                ShiftItem(item, cursor - Frame(item, "recordIn"));
            }

            cursor = Frame(item, "recordOut");
        }

        return (doc, RestoreShifted(doc, track, originalTrack, originals));
    }

    private static List<JsonObject> RestoreShifted(JsonObject doc, JsonObject track, JsonObject originalTrack, List<(string ItemId, long ToRecordIn)> originals)
    {
        HashSet<string> shifted = new(originals.Select(o => CanonicalId(o.ItemId)), StringComparer.Ordinal);
        bool hasTransition = Items(track).Any(i =>
            Str(i?.AsObject(), "type") == "transition" && shifted.Contains(CanonicalId(Str(i!.AsObject(), "id")!)));
        string trackId = Str(track, "id")!;
        if (hasTransition)
        {
            int index = doc["tracks"]!.AsArray().IndexOf(track);
            return
            [
                new JsonObject { ["type"] = "removeTrack", ["trackId"] = trackId },
                new JsonObject { ["type"] = "addTrack", ["index"] = index, ["track"] = originalTrack },
            ];
        }

        List<JsonObject> inverse = [];
        for (int i = originals.Count - 1; i >= 0; i--)
            inverse.Add(new JsonObject { ["type"] = "move", ["itemId"] = originals[i].ItemId, ["toTrackId"] = trackId, ["toRecordIn"] = originals[i].ToRecordIn });
        return inverse;
    }

    private static (JsonObject, List<JsonObject>) ApplyMove(JsonObject doc, JsonObject op)
    {
        const string name = "move";
        (JsonObject fromTrack, JsonArray items, int index, JsonObject item) = RequireItem(doc, RequireString(op, "itemId", name), name);
        JsonObject toTrack = RequireTrack(doc, RequireString(op, "toTrackId", name), name);
        if (!IsInteger(op["toRecordIn"]) || Frame(op, "toRecordIn") < 0)
            throw Refuse(PrimitiveRefusalReason.InvalidDelta, $"toRecordIn must be a non-negative integer, found {op["toRecordIn"]?.ToJsonString() ?? "absent"}", name);
        long toRecordIn = Frame(op, "toRecordIn");
        long duration = DurationOf(item);
        long originalIn = Frame(item, "recordIn");
        string originalTrackId = Str(fromTrack, "id")!;
        items.RemoveAt(index);

        JsonArray target = Items(toTrack);
        int destination = CanonicalIndex(target, toRecordIn);
        JsonObject? previous = destination > 0 ? target[destination - 1]!.AsObject() : null;
        JsonObject? following = destination < target.Count ? target[destination]!.AsObject() : null;
        if (previous is not null && Frame(previous, "recordOut") > toRecordIn)
            throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the destination at {toRecordIn} overlaps the item ending at {Frame(previous, "recordOut")}", name);
        if (following is not null && toRecordIn + duration > Frame(following, "recordIn"))
            throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the destination span [{toRecordIn}, {toRecordIn + duration}) overlaps the item starting at {Frame(following, "recordIn")}", name);

        AssertItemFitsTrack(item, toTrack, name, "move.item");
        ShiftItem(item, toRecordIn - originalIn);
        target.Insert(destination, item);
        return (doc, [new JsonObject { ["type"] = "move", ["itemId"] = Str(item, "id")!, ["toTrackId"] = originalTrackId, ["toRecordIn"] = originalIn }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyAppend(JsonObject doc, JsonObject op)
    {
        const string name = "append";
        (JsonObject track, JsonArray items, int _, JsonObject _) = RequireItemTrack(doc, RequireString(op, "trackId", name), name);
        if (op["item"] is not JsonObject itemNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "append.item must be an object", name);
        JsonObject item = (JsonObject)itemNode.DeepClone();
        item["id"] = CanonicalId(RequireString(item, "id", name));
        AssertItemShape(item, "append.item", name);
        AssertItemFitsTrack(item, track, name, "append.item");
        RequireFreshItemId(doc, Str(item, "id")!, name);

        long duration = DurationOf(item);
        long start = items.Count == 0 ? 0 : Frame(items[^1]!.AsObject(), "recordOut");
        item["recordIn"] = start;
        item["recordOut"] = checked(start + duration);
        items.Add(item);
        return (doc, [new JsonObject { ["type"] = "lift", ["itemId"] = Str(item, "id")! }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyReplace(JsonObject doc, JsonObject op)
    {
        const string name = "replace";
        (JsonObject track, JsonArray items, int index, JsonObject original) = RequireItem(doc, RequireString(op, "itemId", name), name);
        if (op["item"] is not JsonObject replacementNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "replace.item must be an object", name);
        JsonObject replacement = (JsonObject)replacementNode.DeepClone();
        replacement["id"] = original["id"]?.DeepClone();
        replacement["recordIn"] = original["recordIn"]?.DeepClone();
        replacement["recordOut"] = original["recordOut"]?.DeepClone();
        AssertItemShape(replacement, "replace.item", name);
        AssertItemFitsTrack(replacement, track, name, "replace.item");

        JsonObject previous = (JsonObject)original.DeepClone();
        items[index] = replacement;
        return (doc, [new JsonObject { ["type"] = "overwrite", ["itemId"] = Str(original, "id")!, ["item"] = previous }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyFitToFill(JsonObject doc, JsonObject op)
    {
        const string name = "fitToFill";
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, RequireString(op, "itemId", name), name);
        if (!IsInteger(op["recordIn"]) || !IsInteger(op["recordOut"]))
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"the span must use integer frames, found recordIn {op["recordIn"]?.ToJsonString() ?? "absent"} / recordOut {op["recordOut"]?.ToJsonString() ?? "absent"}", name);
        long recordIn = Frame(op, "recordIn");
        long recordOut = Frame(op, "recordOut");
        if (recordIn < 0 || recordOut <= recordIn) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"the span [{recordIn}, {recordOut}) is empty or starts before frame 0", name);
        RequireFreeSpan(items, index, recordIn, recordOut, name, index);

        JsonObject previous = (JsonObject)item.DeepClone();
        long oldDuration = DurationOf(item);
        long newDuration = recordOut - recordIn;
        if (Str(item, "type") == "mediaClip")
        {
            double oldRate = item["playbackRate"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.Number && Num(rv) > 0 ? Num(rv) : 1;
            double newRate = oldDuration * oldRate / newDuration;
            if (!double.IsFinite(newRate) || newRate <= 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"the fitted playback rate {newRate} is not a positive number", name);
            item["playbackRate"] = Math.Clamp(newRate, EditTimelineValidator.MinPlaybackRate, EditTimelineValidator.MaxPlaybackRate);
        }

        item["recordIn"] = recordIn;
        item["recordOut"] = recordOut;
        if (Str(item, "type") == "mediaClip") AssertMediaDepth(item, $"item '{Str(item, "id")}'", name);
        return (doc, [new JsonObject { ["type"] = "overwrite", ["itemId"] = Str(item, "id")!, ["item"] = previous }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyJoin(JsonObject doc, JsonObject op)
    {
        const string name = "join";
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, RequireString(op, "itemId", name), name);
        JsonObject? right = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        if (right is null) throw Refuse(PrimitiveRefusalReason.MissingNeighbour, $"item '{Str(item, "id")}' is the last item on its track; there is nothing to join it with", name);
        if (Frame(right, "recordIn") != Frame(item, "recordOut"))
            throw Refuse(PrimitiveRefusalReason.NotAdjacent, $"the following item starts at {Frame(right, "recordIn")}, not at this item's end {Frame(item, "recordOut")}; close the gap first", name);

        JsonObject merged = (JsonObject)item.DeepClone();
        merged["recordOut"] = Frame(right, "recordOut");
        if (Str(merged, "type") == "mediaClip" && Str(right, "type") == "mediaClip")
        {
            if (right.ContainsKey("fadeOutFrames")) merged["fadeOutFrames"] = right["fadeOutFrames"]?.DeepClone();
            else merged.Remove("fadeOutFrames");
            if (IsReversed(merged) && !IsHeld(merged))
            {
                if (right.ContainsKey("sourceIn")) merged["sourceIn"] = right["sourceIn"]?.DeepClone();
                else merged.Remove("sourceIn");
            }
        }

        if (Str(merged, "type") == "multicamClip" && Str(right, "type") == "multicamClip"
            && merged["cuts"] is JsonArray leftCuts && right["cuts"] is JsonArray rightCuts)
        {
            JsonArray combined = [.. leftCuts.Select(c => c?.DeepClone())];
            if (Str(right, "activeAngleId") != ActiveAngleAt(merged, Frame(item, "recordOut")))
                combined.Add(new JsonObject { ["atFrame"] = Frame(item, "recordOut"), ["angleId"] = Str(right, "activeAngleId") });
            foreach (JsonNode? cut in rightCuts) combined.Add(cut?.DeepClone());
            merged["cuts"] = combined;
        }

        (JsonObject expectedLeft, JsonObject expectedRight) = BladeHalves(merged, Frame(item, "recordOut"), Str(right, "id")!);
        if (!JsonNode.DeepEquals(expectedLeft, item) || !JsonNode.DeepEquals(expectedRight, right))
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"item '{Str(right, "id")}' is not a continuation of '{Str(item, "id")}' (a field other than the span differs), so joining them could not be undone exactly", name);

        int leftGroup = ColorGroupIndexOf(doc, Str(item, "id")!);
        int rightGroup = ColorGroupIndexOf(doc, Str(right, "id")!);
        bool bladeShaped;
        if (Str(item, "type") == "mediaClip")
        {
            JsonArray? members = leftGroup >= 0 ? doc["colorGroups"]![leftGroup]!["clipIds"] as JsonArray : null;
            bladeShaped = leftGroup == rightGroup && (leftGroup < 0 || IndexOfId(members!, Str(right, "id")!) == IndexOfId(members!, Str(item, "id")!) + 1);
        }
        else
        {
            bladeShaped = rightGroup < 0;
        }

        if (!bladeShaped) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"'{Str(item, "id")}' and '{Str(right, "id")}' are not in the same colour group, so joining them could not be undone exactly", name);

        long joinFrame = Frame(item, "recordOut");
        items[index] = merged;
        items.RemoveAt(index + 1);
        if (leftGroup >= 0 && Str(item, "type") == "mediaClip")
        {
            JsonArray members = doc["colorGroups"]![leftGroup]!["clipIds"]!.AsArray();
            int at = IndexOfId(members, Str(right, "id")!);
            if (at >= 0) members.RemoveAt(at);
        }

        return (doc, [new JsonObject { ["type"] = "blade", ["itemId"] = Str(item, "id")!, ["atFrame"] = joinFrame, ["newItemId"] = Str(right, "id")! }]);
    }

    private static string? ActiveAngleAt(JsonObject clip, long frame)
    {
        string? live = Str(clip, "activeAngleId");
        if (clip["cuts"] is JsonArray cuts)
            foreach (JsonNode? node in cuts)
                if (node is JsonObject cut && IsInteger(cut["atFrame"]) && Frame(cut, "atFrame") <= frame) live = Str(cut, "angleId");
        return live;
    }

    private static int IndexOfId(JsonArray items, string id)
    {
        for (int i = 0; i < items.Count; i++) if (SameId(items[i], id)) return i;
        return -1;
    }

    private static (JsonObject, List<JsonObject>) ApplyNudge(JsonObject doc, JsonObject op)
    {
        const string name = "nudge";
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, RequireString(op, "itemId", name), name);
        _ = track;
        if (!IsInteger(op["deltaFrames"]) || Frame(op, "deltaFrames") == 0)
            throw Refuse(PrimitiveRefusalReason.InvalidDelta, $"deltaFrames must be a non-zero integer, found {op["deltaFrames"]?.ToJsonString() ?? "absent"}", name);
        long delta = Frame(op, "deltaFrames");
        long recordIn = checked(Frame(item, "recordIn") + delta);
        long recordOut = checked(Frame(item, "recordOut") + delta);
        if (recordIn < 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"nudging by {delta} would start the item at {recordIn}, before frame 0", name);
        RequireFreeSpan(items, index, recordIn, recordOut, name, index);
        ShiftItem(item, delta);
        return (doc, [new JsonObject { ["type"] = "nudge", ["itemId"] = Str(item, "id")!, ["deltaFrames"] = -delta }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyMoveTrack(JsonObject doc, JsonObject op)
    {
        const string name = "moveTrack";
        JsonObject track = RequireTrack(doc, RequireString(op, "trackId", name), name);
        JsonArray tracks = doc["tracks"]!.AsArray();
        int from = tracks.IndexOf(track);
        if (!IsInteger(op["toIndex"])) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"toIndex must be between 0 and {tracks.Count - 1}, found {op["toIndex"]?.ToJsonString() ?? "absent"}", name);
        long toIndexLong = Frame(op, "toIndex");
        if (toIndexLong < 0 || toIndexLong >= tracks.Count) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"toIndex must be between 0 and {tracks.Count - 1}, found {toIndexLong}", name);
        int toIndex = (int)toIndexLong;
        if (toIndex == from) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"track '{Str(track, "id")}' is already at index {from}", name);
        tracks.RemoveAt(from);
        tracks.Insert(toIndex, track);
        return (doc, [new JsonObject { ["type"] = "moveTrack", ["trackId"] = Str(track, "id")!, ["toIndex"] = from }]);
    }

    private static (JsonObject, List<JsonObject>) ApplySetTrackProperty(JsonObject doc, JsonObject op)
    {
        const string name = "setTrackProperty";
        string key = RequireString(op, "key", name);
        bool hasValue = op.ContainsKey("value");
        JsonNode? value = hasValue ? op["value"] : null;
        if (!TrackPropertyLegal(key, value, hasValue))
            throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"'{value?.ToJsonString() ?? "absent"}' is not a legal value for track property '{key}'", name);
        (JsonObject track, int index) = key == "locked" ? FindTrack(doc, RequireString(op, "trackId", name), name) : (RequireTrack(doc, RequireString(op, "trackId", name), name), 0);
        _ = index;
        bool hadKey = track.ContainsKey(key);
        JsonNode? previous = hadKey ? track[key]?.DeepClone() : null;
        WriteField(track, key, hasValue ? value?.DeepClone() : null, hasValue);
        JsonObject inverse = new() { ["type"] = "setTrackProperty", ["trackId"] = Str(track, "id")!, ["key"] = key };
        if (hadKey) inverse["value"] = previous;
        return (doc, [inverse]);
    }

    private static bool TrackPropertyLegal(string key, JsonNode? value, bool hasValue)
    {
        switch (key)
        {
            case "name":
                return hasValue && value?.GetValueKind() == JsonValueKind.String;
            case "color":
            case "busId":
                return !hasValue || value is null || value.GetValueKind() is JsonValueKind.Null or JsonValueKind.String;
            case "height":
                return hasValue && value is JsonValue h && h.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(h)) && Num(h) > 0;
            case "locked":
            case "enabled":
            case "mute":
            case "solo":
                return hasValue && value?.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
            case "gainDb":
            case "duck":
                return !hasValue || value is null || value.GetValueKind() == JsonValueKind.Null || IsKeyframedNumber(value, "gainDb");
            case "pan":
                return !hasValue || (value is JsonValue p && p.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(p)) && Num(p) >= -1 && Num(p) <= 1);
            case "eq":
            case "dynamics":
            case "denoise":
            case "leveler":
                return !hasValue || value is null || value.GetValueKind() == JsonValueKind.Null || value is JsonObject;
            default:
                return false;
        }
    }

    private static (JsonObject Track, int Index) FindTrack(JsonObject doc, string trackId, string op)
    {
        JsonArray tracks = doc["tracks"]!.AsArray();
        for (int i = 0; i < tracks.Count; i++)
            if (SameId(tracks[i]!.AsObject()["id"], trackId)) return (tracks[i]!.AsObject(), i);
        throw Refuse(PrimitiveRefusalReason.UnknownTrack, $"unknown track id '{trackId}'", op);
    }

    private static (JsonObject, List<JsonObject>) ApplySetTimelineSettings(JsonObject doc, JsonObject op)
    {
        const string name = "setTimelineSettings";
        if (op["patch"] is not JsonObject patch) throw Refuse(PrimitiveRefusalReason.InvalidItem, "patch must be an object", name);
        if (patch.Count == 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, "patch names no settings key", name);
        JsonObject settings = doc["settings"]!.AsObject();
        JsonObject previous = new();
        foreach ((string key, JsonNode? value) in patch)
        {
            if (key is not ("width" or "height" or "rate" or "sampleRate" or "pixelAspect" or "aspectPolicy" or "startTimecodeFrames" or "program"))
                throw Refuse(PrimitiveRefusalReason.InvalidItem, $"'{key}' is not a timeline setting", name);
            if (!SettingLegal(key, value))
                throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{key} is not a legal timeline setting value", name);
            if (settings.ContainsKey(key)) previous[key] = settings[key]?.DeepClone();
            settings[key] = value?.DeepClone();
        }

        return (doc, [new JsonObject { ["type"] = "setTimelineSettings", ["patch"] = previous }]);
    }

    private static bool SettingLegal(string key, JsonNode? value)
    {
        switch (key)
        {
            case "width":
            case "height":
            case "sampleRate":
                return value is JsonValue v && v.GetValueKind() == JsonValueKind.Number && IsInteger(value) && Num(v) > 0;
            case "startTimecodeFrames":
                return value is JsonValue t && t.GetValueKind() == JsonValueKind.Number && IsInteger(value) && Num(t) >= 0;
            case "rate":
            case "pixelAspect":
                return value is JsonObject rational
                    && rational["num"] is not null && rational["den"] is not null
                    && IsInteger(rational["num"]) && IsInteger(rational["den"])
                    && Num(rational["num"]!) > 0 && Num(rational["den"]!) > 0;
            case "aspectPolicy":
                return value?.GetValueKind() == JsonValueKind.String && StrFromNode(value) is "fit" or "fill" or "stretch";
            case "program":
                return value is null || value.GetValueKind() == JsonValueKind.Null || value is JsonObject;
            default:
                return false;
        }
    }

    private static (JsonObject, List<JsonObject>) ApplySetInOut(JsonObject doc, JsonObject op)
    {
        const string name = "setInOut";
        bool hasKey = op.ContainsKey("inOut");
        bool isNull = hasKey && (op["inOut"] is null || op["inOut"]!.GetValueKind() == JsonValueKind.Null);
        if (!isNull && hasKey)
        {
            if (op["inOut"] is not JsonObject range
                || !IsInteger(range["inFrame"]) || !IsInteger(range["outFrame"])
                || Num(range["inFrame"]!) < 0 || Num(range["outFrame"]!) <= Num(range["inFrame"]!))
                throw Refuse(PrimitiveRefusalReason.InvalidItem, "inOut must be null or { inFrame >= 0, outFrame > inFrame } in integer frames", name);
        }

        bool hadPrevious = doc.ContainsKey("inOut");
        JsonNode? previous = hadPrevious ? doc["inOut"]?.DeepClone() : null;
        if (!hasKey || isNull) doc.Remove("inOut");
        else doc["inOut"] = op["inOut"]!.DeepClone();
        JsonObject inverse = new() { ["type"] = "setInOut" };
        if (hadPrevious) inverse["inOut"] = previous is null || previous.GetValueKind() == JsonValueKind.Null ? null : previous;
        return (doc, [inverse]);
    }

    private sealed record ChannelSite(JsonObject Holder, string Key, string? TrackId, string? ItemId, bool IsTransform, bool HadTransform, JsonNode? PreviousTransform);

    private static ChannelSite ResolveChannel(JsonObject doc, JsonObject target, string param, string op, bool create)
    {
        if (target.ContainsKey("trackId"))
        {
            if (param != "gainDb") throw Refuse(PrimitiveRefusalReason.UnknownChannel, $"a track carries only the 'gainDb' channel, not '{param}'", op);
            JsonObject track = RequireTrack(doc, RequireString(target, "trackId", op), op);
            return new ChannelSite(track, "gainDb", Str(track, "id"), null, false, false, null);
        }

        if (!target.ContainsKey("itemId")) throw Refuse(PrimitiveRefusalReason.InvalidItem, "target must name an itemId or a trackId", op);
        string itemId = RequireString(target, "itemId", op);
        (JsonObject _, JsonArray __, int ___, JsonObject item) = RequireItem(doc, itemId, op);
        if (Str(item, "type") != "mediaClip") throw Refuse(PrimitiveRefusalReason.NotAMediaClip, $"only a mediaClip carries keyframed channels; '{itemId}' is a {Str(item, "type")}", op);
        if (param == "gainDb") return new ChannelSite(item, "gainDb", null, Str(item, "id"), false, false, null);
        if (!TransformParams.Contains(param)) throw Refuse(PrimitiveRefusalReason.UnknownChannel, $"'{param}' is not a keyframed channel", op);

        bool hadTransformKey = item.ContainsKey("transform");
        bool hasTransformObject = item["transform"] is JsonObject;
        JsonNode? previousTransform = item["transform"]?.DeepClone();
        if (!hasTransformObject)
        {
            if (!create) throw Refuse(PrimitiveRefusalReason.ChannelNotKeyframed, $"item '{Str(item, "id")}' has no transform, so no '{param}' keyframes", op);
            item["transform"] = new JsonObject();
        }

        return new ChannelSite(item["transform"]!.AsObject(), param, null, Str(item, "id"), true, hadTransformKey, previousTransform);
    }

    private static double KeyframeIdentity(string param) => param is "scale" or "scaleY" or "opacity" ? 1 : 0;

    private static (JsonObject, List<JsonObject>) ApplySetKeyframe(JsonObject doc, JsonObject op)
    {
        const string name = "setKeyframe";
        if (!IsInteger(op["frame"]) || Frame(op, "frame") < 0) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"frame must be a non-negative integer, found {op["frame"]?.ToJsonString() ?? "absent"}", name);
        string param = RequireString(op, "param", name);
        if (!KeyframeRanges.TryGetValue(param, out (double Min, double Max, bool ExclusiveMin) range)) throw Refuse(PrimitiveRefusalReason.UnknownChannel, $"'{param}' is not a keyframed channel", name);
        if (op["value"] is not JsonValue valueNode || valueNode.GetValueKind() != JsonValueKind.Number || !double.IsFinite(Num(valueNode)))
            throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"value must be a finite number, found {op["value"]?.ToJsonString() ?? "absent"}", name);
        double value = Num(valueNode);
        bool inRange = (range.ExclusiveMin ? value > range.Min : value >= range.Min) && value <= range.Max;
        if (!inRange) throw Refuse(PrimitiveRefusalReason.ValueOutOfRange, $"value {value} is outside the '{param}' range", name);
        string interp = RequireString(op, "interp", name);
        if (!InterpKinds.Contains(interp)) throw Refuse(PrimitiveRefusalReason.UnknownInterpolation, $"interp must be one of {string.Join(", ", InterpKinds)}", name);
        if (op["target"] is not JsonObject target) throw Refuse(PrimitiveRefusalReason.InvalidItem, "setKeyframe.target must be an object", name);

        long frame = Frame(op, "frame");
        ChannelSite site = ResolveChannel(doc, target, param, name, create: true);
        bool hadContainer = site.Holder[site.Key] is JsonObject;
        bool hadKey = site.Holder.ContainsKey(site.Key);
        JsonNode? previousContainer = site.Holder[site.Key]?.DeepClone();
        JsonArray? keys = site.Holder[site.Key] is JsonObject container && container["keys"] is JsonArray existingKeys ? existingKeys : null;
        JsonObject key = new() { ["frame"] = frame, ["value"] = value, ["interp"] = interp };

        if (keys is null)
        {
            if (previousContainer is not null && previousContainer.GetValueKind() is not (JsonValueKind.Null) && previousContainer is not JsonObject)
                throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"'{site.Key}' holds something that is not a keyframed value", name);
            JsonObject nextContainer = hadContainer ? (JsonObject)site.Holder[site.Key]!.DeepClone() : new JsonObject();
            if (nextContainer["value"] is not JsonValue staticValue || staticValue.GetValueKind() != JsonValueKind.Number)
                nextContainer["value"] = KeyframeIdentity(param);
            nextContainer["keys"] = new JsonArray(key);
            site.Holder[site.Key] = nextContainer;

            bool hasPrevious = site.IsTransform ? site.HadTransform : hadKey;
            JsonNode? previous = site.IsTransform ? site.PreviousTransform : previousContainer;
            JsonObject restore;
            if (site.TrackId is not null)
                restore = new JsonObject { ["type"] = "setTrackProperty", ["trackId"] = site.TrackId, ["key"] = "gainDb" };
            else
                restore = new JsonObject { ["type"] = "setProperty", ["itemId"] = site.ItemId!, ["key"] = site.IsTransform ? "transform" : "gainDb" };
            if (hasPrevious) restore["value"] = previous?.DeepClone();
            return (doc, [restore]);
        }

        int at = -1;
        for (int i = 0; i < keys.Count; i++) if (IsInteger(keys[i]?.AsObject()?["frame"]) && Frame(keys[i]!.AsObject(), "frame") == frame) { at = i; break; }
        if (keys.Count >= MaxKeyframes && at < 0) throw Refuse(PrimitiveRefusalReason.TooManyKeyframes, $"a channel carries at most {MaxKeyframes} keyframes", name);
        if (at >= 0)
        {
            JsonObject previousKey = (JsonObject)keys[at]!.DeepClone();
            keys[at] = key;
            return (doc, [new JsonObject
            {
                ["type"] = "setKeyframe",
                ["target"] = target.DeepClone(),
                ["param"] = param,
                ["frame"] = Frame(previousKey, "frame"),
                ["value"] = previousKey["value"]?.DeepClone(),
                ["interp"] = Str(previousKey, "interp"),
            }]);
        }

        int insertAt = 0;
        while (insertAt < keys.Count && Frame(keys[insertAt]!.AsObject(), "frame") < frame) insertAt++;
        keys.Insert(insertAt, key);
        return (doc, [new JsonObject { ["type"] = "removeKeyframe", ["target"] = target.DeepClone(), ["param"] = param, ["frame"] = frame }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyRemoveKeyframe(JsonObject doc, JsonObject op)
    {
        const string name = "removeKeyframe";
        string param = RequireString(op, "param", name);
        if (op["target"] is not JsonObject target) throw Refuse(PrimitiveRefusalReason.InvalidItem, "removeKeyframe.target must be an object", name);
        ChannelSite site = ResolveChannel(doc, target, param, name, create: false);
        JsonArray? keys = site.Holder[site.Key] is JsonObject container && container["keys"] is JsonArray existingKeys ? existingKeys : null;
        if (!IsInteger(op["frame"])) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"frame must be an integer, found {op["frame"]?.ToJsonString() ?? "absent"}", name);
        long frame = Frame(op, "frame");
        int at = -1;
        if (keys is not null)
            for (int i = 0; i < keys.Count; i++) if (IsInteger(keys[i]?.AsObject()?["frame"]) && Frame(keys[i]!.AsObject(), "frame") == frame) { at = i; break; }
        if (keys is null || at < 0) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"'{param}' has no keyframe at frame {frame}", name);
        JsonObject removed = (JsonObject)keys[at]!.DeepClone();
        keys.RemoveAt(at);
        return (doc, [new JsonObject
        {
            ["type"] = "setKeyframe",
            ["target"] = target.DeepClone(),
            ["param"] = param,
            ["frame"] = Frame(removed, "frame"),
            ["value"] = removed["value"]?.DeepClone(),
            ["interp"] = Str(removed, "interp"),
        }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyMoveKeyframe(JsonObject doc, JsonObject op)
    {
        const string name = "moveKeyframe";
        if (!IsInteger(op["toFrame"]) || Frame(op, "toFrame") < 0) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"toFrame must be a non-negative integer, found {op["toFrame"]?.ToJsonString() ?? "absent"}", name);
        if (!IsInteger(op["frame"])) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"frame must be an integer, found {op["frame"]?.ToJsonString() ?? "absent"}", name);
        long frame = Frame(op, "frame");
        long toFrame = Frame(op, "toFrame");
        if (toFrame == frame) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, "toFrame must differ from frame", name);
        string param = RequireString(op, "param", name);
        if (op["target"] is not JsonObject target) throw Refuse(PrimitiveRefusalReason.InvalidItem, "moveKeyframe.target must be an object", name);
        ChannelSite site = ResolveChannel(doc, target, param, name, create: false);
        JsonArray? keys = site.Holder[site.Key] is JsonObject container && container["keys"] is JsonArray existingKeys ? existingKeys : null;
        int at = -1;
        bool occupied = false;
        if (keys is not null)
            for (int i = 0; i < keys.Count; i++)
            {
                JsonObject key = keys[i]!.AsObject();
                if (Frame(key, "frame") == frame) at = i;
                if (Frame(key, "frame") == toFrame) occupied = true;
            }

        if (keys is null || at < 0) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"'{param}' has no keyframe at frame {frame}", name);
        if (occupied) throw Refuse(PrimitiveRefusalReason.InvalidKeyframe, $"'{param}' already has a keyframe at frame {toFrame}", name);
        JsonObject moved = (JsonObject)keys[at]!.DeepClone();
        keys.RemoveAt(at);
        moved["frame"] = toFrame;
        int insertAt = 0;
        while (insertAt < keys.Count && Frame(keys[insertAt]!.AsObject(), "frame") < toFrame) insertAt++;
        keys.Insert(insertAt, moved);
        return (doc, [new JsonObject { ["type"] = "moveKeyframe", ["target"] = target.DeepClone(), ["param"] = param, ["frame"] = toFrame, ["toFrame"] = frame }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyRetime(JsonObject doc, JsonObject op)
    {
        const string name = "retime";
        (JsonObject track, JsonArray items, int index, JsonObject item) = RequireItem(doc, RequireString(op, "itemId", name), name);
        _ = track;
        if (Str(item, "type") != "mediaClip") throw Refuse(PrimitiveRefusalReason.NotAMediaClip, $"only a mediaClip can be retimed; '{Str(item, "id")}' is a {Str(item, "type")}", name);
        if (op["playbackRate"] is not JsonValue rateNode || rateNode.GetValueKind() != JsonValueKind.Number || !double.IsFinite(Num(rateNode)) || Num(rateNode) < EditTimelineValidator.MinPlaybackRate || Num(rateNode) > EditTimelineValidator.MaxPlaybackRate)
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"playbackRate must be in [{EditTimelineValidator.MinPlaybackRate}, {EditTimelineValidator.MaxPlaybackRate}] (greater than zero), found {op["playbackRate"]?.ToJsonString() ?? "absent"}", name);
        if (!IsInteger(op["recordOut"]) || Frame(op, "recordOut") <= Frame(item, "recordIn"))
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"recordOut must be an integer after recordIn {Frame(item, "recordIn")}, found {op["recordOut"]?.ToJsonString() ?? "absent"}", name);
        double previousRate = item["playbackRate"] is JsonValue pr && pr.GetValueKind() == JsonValueKind.Number ? Num(pr) : 1;
        long previousOut = Frame(item, "recordOut");
        long delta = Frame(op, "recordOut") - previousOut;
        if (delta > 0 && IsReversed(item) && Frame(op, "recordOut") - Frame(item, "recordIn") > MaxReverseFrames)
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"a reversed clip may span at most {MaxReverseFrames} frames", name);
        item["recordOut"] = Frame(op, "recordOut");
        item["playbackRate"] = Num(rateNode);
        AssertMediaDepth(item, $"item '{Str(item, "id")}'", name);
        ShiftRange(items, index + 1, delta);
        return (doc, [new JsonObject { ["type"] = "retime", ["itemId"] = Str(item, "id")!, ["playbackRate"] = previousRate, ["recordOut"] = previousOut }]);
    }

    private static (JsonObject, List<JsonObject>) ApplyAddTransition(JsonObject doc, JsonObject op)
    {
        const string name = "addTransition";
        (JsonObject track, JsonArray items, int index, JsonObject outgoing) = RequireItem(doc, RequireString(op, "afterItemId", name), name);
        if (Str(outgoing, "type") != "mediaClip") throw Refuse(PrimitiveRefusalReason.NotAMediaClip, $"a transition joins two media clips; '{Str(outgoing, "id")}' is a {Str(outgoing, "type")}", name);
        JsonObject? incoming = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        if (incoming is null || Str(incoming, "type") != "mediaClip") throw Refuse(PrimitiveRefusalReason.NotFollowedByMediaClip, $"'{Str(outgoing, "id")}' is not followed by a media clip", name);
        if (Frame(incoming, "recordIn") != Frame(outgoing, "recordOut"))
            throw Refuse(PrimitiveRefusalReason.NotAdjacent, $"the two clips are not adjacent (gap or transition between {Frame(outgoing, "recordOut")} and {Frame(incoming, "recordIn")})", name);
        if (!IsInteger(op["framesBefore"]) || !IsInteger(op["framesAfter"]))
            throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, "framesBefore and framesAfter must be non-negative integers summing to at least 1", name);
        long framesBefore = Frame(op, "framesBefore");
        long framesAfter = Frame(op, "framesAfter");
        if (framesBefore < 0 || framesAfter < 0 || framesBefore + framesAfter < 1)
            throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, "framesBefore and framesAfter must be non-negative integers summing to at least 1", name);
        if (framesBefore >= DurationOf(outgoing)) throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, $"framesBefore {framesBefore} would consume the whole outgoing clip ({DurationOf(outgoing)} frames)", name);
        if (framesAfter >= DurationOf(incoming)) throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, $"framesAfter {framesAfter} would consume the whole incoming clip ({DurationOf(incoming)} frames)", name);
        if (op["transition"] is not JsonObject transitionNode) throw Refuse(PrimitiveRefusalReason.InvalidTransition, "transition must carry a non-empty id", name);
        JsonObject transition = (JsonObject)transitionNode.DeepClone();
        if (string.IsNullOrEmpty(Str(transition, "id")) || Str(transition, "id") is null)
            throw Refuse(PrimitiveRefusalReason.InvalidTransition, "transition must carry a non-empty id", name);
        if (Str(transition, "name") is null) throw Refuse(PrimitiveRefusalReason.InvalidTransition, "transition.name must be a string", name);
        if (!EditTimelineValidator.TransitionTypes.Contains(Str(transition, "transitionType") ?? ""))
            throw Refuse(PrimitiveRefusalReason.InvalidTransition, $"transitionType '{Str(transition, "transitionType")}' is not in the catalogue", name);
        if (transition["easing"] is { } easing && easing.GetValueKind() != JsonValueKind.Null && !InterpKinds.Contains(StrFromNode(easing) ?? ""))
            throw Refuse(PrimitiveRefusalReason.UnknownInterpolation, $"easing '{StrFromNode(easing)}' is not an interpolation kind", name);
        string transitionId = CanonicalId(Str(transition, "id")!);
        RequireFreshItemId(doc, transitionId, name);

        double rate = SourceRate(incoming);
        bool hadSourceIn = SourceOffset(incoming) is not null;
        long incomingSourceIn = SourceOffset(incoming) ?? 0;
        long handleNeeded = (long)Math.Round(framesBefore * rate, MidpointRounding.AwayFromZero);
        if (!IsReversed(incoming) && incomingSourceIn < handleNeeded)
            throw Refuse(PrimitiveRefusalReason.InsufficientHandles, $"insufficient_handles: the incoming clip has {incomingSourceIn} source frames before its start, the transition needs {handleNeeded}", name);

        long cut = Frame(outgoing, "recordOut");
        outgoing["recordOut"] = cut - framesBefore;
        incoming["recordIn"] = cut + framesAfter;
        long advance = (long)Math.Round(framesAfter * rate, MidpointRounding.AwayFromZero);
        if (!IsReversed(incoming) && advance != 0) WriteSourceOffset(incoming, incomingSourceIn + advance);

        transition["id"] = transitionId;
        transition["type"] = "transition";
        transition["recordIn"] = cut - framesBefore;
        transition["recordOut"] = cut + framesAfter;
        items.Insert(index + 1, transition);

        List<JsonObject> inverse = [new JsonObject { ["type"] = "removeTransition", ["transitionId"] = transitionId, ["cutFrame"] = cut }];
        if (!hadSourceIn && !IsReversed(incoming) && advance != 0)
            inverse.Add(new JsonObject { ["type"] = "setProperty", ["itemId"] = Str(incoming, "id")!, ["key"] = "sourceIn" });
        _ = track;
        return (doc, inverse);
    }

    private static (JsonObject, List<JsonObject>) ApplyRemoveTransition(JsonObject doc, JsonObject op)
    {
        const string name = "removeTransition";
        (JsonObject track, JsonArray items, int index, JsonObject transition) = RequireItem(doc, RequireString(op, "transitionId", name), name);
        _ = track;
        if (Str(transition, "type") != "transition") throw Refuse(PrimitiveRefusalReason.InvalidTransition, $"'{Str(transition, "id")}' is a {Str(transition, "type")}, not a transition", name);
        JsonObject? outgoing = index > 0 ? items[index - 1]!.AsObject() : null;
        JsonObject? incoming = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        if (outgoing is null || incoming is null || Str(outgoing, "type") != "mediaClip" || Str(incoming, "type") != "mediaClip")
            throw Refuse(PrimitiveRefusalReason.NotAdjacent, "the transition is not between two media clips", name);
        if (Frame(outgoing, "recordOut") != Frame(transition, "recordIn") || Frame(incoming, "recordIn") != Frame(transition, "recordOut"))
            throw Refuse(PrimitiveRefusalReason.TransitionOffCut, "the transition does not sit exactly between its neighbours", name);
        if (!IsInteger(op["cutFrame"])) throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, $"cutFrame must be an integer inside the transition span [{Frame(transition, "recordIn")}, {Frame(transition, "recordOut")}]", name);
        long cutFrame = Frame(op, "cutFrame");
        if (cutFrame < Frame(transition, "recordIn") || cutFrame > Frame(transition, "recordOut"))
            throw Refuse(PrimitiveRefusalReason.InvalidTransitionFrames, $"cutFrame must be an integer inside the transition span [{Frame(transition, "recordIn")}, {Frame(transition, "recordOut")}]", name);

        double rate = SourceRate(incoming);
        long framesAfter = Frame(transition, "recordOut") - cutFrame;
        long framesBefore = cutFrame - Frame(transition, "recordIn");
        long incomingSourceIn = SourceOffset(incoming) ?? 0;
        long pullBack = (long)Math.Round(framesAfter * rate, MidpointRounding.AwayFromZero);
        if (!IsReversed(incoming) && incomingSourceIn - pullBack < 0)
            throw Refuse(PrimitiveRefusalReason.InsufficientHandles, "removing the transition at this cut would move the incoming clip before source frame 0", name);

        JsonObject removed = (JsonObject)transition.DeepClone();
        items.RemoveAt(index);
        outgoing["recordOut"] = cutFrame;
        incoming["recordIn"] = cutFrame;
        if (!IsReversed(incoming) && pullBack != 0) WriteSourceOffset(incoming, incomingSourceIn - pullBack);

        removed.Remove("recordIn");
        removed.Remove("recordOut");
        return (doc, [new JsonObject
        {
            ["type"] = "addTransition",
            ["afterItemId"] = Str(outgoing, "id")!,
            ["transition"] = removed,
            ["framesBefore"] = framesBefore,
            ["framesAfter"] = framesAfter,
        }]);
    }

    private static (JsonObject, List<JsonObject>) ApplySetSequence(JsonObject doc, JsonObject op)
    {
        const string name = "setSequence";
        string sequenceId = RequireString(op, "sequenceId", name);
        if (sequenceId.Length == 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, "sequenceId must be a non-empty string", name);
        JsonArray sequences = doc["sequences"] as JsonArray ?? [];
        int index = FindIndexById(sequences, sequenceId);
        JsonObject? previous = index >= 0 ? (JsonObject)sequences[index]!.DeepClone() : null;
        bool remove = !op.ContainsKey("sequence") || op["sequence"] is null;

        if (remove)
        {
            if (index < 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"no sequence '{sequenceId}' to remove", name);
            if (SequencePlayed(doc, sequences, sequenceId, index)) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"sequence '{sequenceId}' is still played by a compound clip", name);
            sequences.RemoveAt(index);
            if (sequences.Count == 0) doc.Remove("sequences");
            else doc["sequences"] = sequences;
            JsonObject inverse = new() { ["type"] = "setSequence", ["sequenceId"] = sequenceId, ["index"] = index };
            if (previous is not null) inverse["sequence"] = previous;
            return (doc, [inverse]);
        }

        if (op["sequence"] is not JsonObject sequenceNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "setSequence.sequence must be an object", name);
        JsonObject sequence = (JsonObject)sequenceNode.DeepClone();
        if (Str(sequence, "id") != sequenceId) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"sequence.id must equal sequenceId '{sequenceId}'", name);
        if (index >= 0) sequences[index] = sequence;
        else sequences.Insert(SpliceIndex(op, sequences.Count, name), sequence);
        doc["sequences"] = sequences;
        JsonObject result = new() { ["type"] = "setSequence", ["sequenceId"] = sequenceId };
        if (previous is not null) result["sequence"] = previous;
        return (doc, [result]);
    }

    private static bool SequencePlayed(JsonObject doc, JsonArray sequences, string sequenceId, int skipIndex)
    {
        IEnumerable<JsonArray> lists = [doc["tracks"]!.AsArray()];
        for (int i = 0; i < sequences.Count; i++)
        {
            if (i == skipIndex) continue;
            if (sequences[i] is JsonObject sequence && sequence["tracks"] is JsonArray tracks) lists = lists.Append(tracks);
        }

        return lists.Any(tracks => tracks.Any(t => t is JsonObject track && Items(track).Any(i =>
            Str(i?.AsObject(), "type") == "compoundClip" && Str(i!.AsObject(), "sequenceId") == sequenceId)));
    }

    private static (JsonObject, List<JsonObject>) ApplySetBus(JsonObject doc, JsonObject op)
    {
        const string name = "setBus";
        string busId = RequireString(op, "busId", name);
        if (busId.Length == 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, "busId must be a non-empty string", name);
        JsonArray buses = doc["buses"] as JsonArray ?? [];
        int index = FindIndexById(buses, busId);
        JsonObject? previous = index >= 0 ? (JsonObject)buses[index]!.DeepClone() : null;
        bool remove = !op.ContainsKey("bus") || op["bus"] is null;

        if (remove)
        {
            if (index < 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"no bus '{busId}' to remove", name);
            buses.RemoveAt(index);
            if (buses.Count == 0) doc.Remove("buses");
            else doc["buses"] = buses;
            JsonObject inverse = new() { ["type"] = "setBus", ["busId"] = busId, ["index"] = index };
            if (previous is not null) inverse["bus"] = previous;
            return (doc, [inverse]);
        }

        if (op["bus"] is not JsonObject busNode) throw Refuse(PrimitiveRefusalReason.InvalidItem, "setBus.bus must be an object", name);
        JsonObject bus = (JsonObject)busNode.DeepClone();
        if (Str(bus, "id") != busId) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"bus.id must equal busId '{busId}'", name);
        if (index >= 0) buses[index] = bus;
        else buses.Insert(SpliceIndex(op, buses.Count, name), bus);
        doc["buses"] = buses;
        JsonObject result = new() { ["type"] = "setBus", ["busId"] = busId };
        if (previous is not null) result["bus"] = previous;
        return (doc, [result]);
    }

    private static int SpliceIndex(JsonObject op, int count, string name)
    {
        if (!op.ContainsKey("index") || op["index"] is null) return count;
        if (!IsInteger(op["index"])) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be between 0 and {count}, found {op["index"]?.ToJsonString() ?? "absent"}", name);
        long index = Frame(op, "index");
        if (index < 0 || index > count) throw Refuse(PrimitiveRefusalReason.InvalidIndex, $"index must be between 0 and {count}, found {index}", name);
        return (int)index;
    }

    private static void RequireFreeSpan(JsonArray items, int index, long recordIn, long recordOut, string op, int? skipIndex = null)
    {
        JsonObject? previous = index > 0 ? items[index - 1]!.AsObject() : null;
        JsonObject? following = null;
        for (int i = index; i < items.Count; i++)
        {
            if (skipIndex is { } skip && i == skip) continue;
            following = items[i]!.AsObject();
            break;
        }

        if (previous is not null && Frame(previous, "recordOut") > recordIn)
            throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the span starts at {recordIn}, overlapping the previous item which ends at {Frame(previous, "recordOut")}", op);
        if (following is not null && recordOut > Frame(following, "recordIn"))
            throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"the span ends at {recordOut}, overlapping the following item which starts at {Frame(following, "recordIn")}", op);
    }

    private static Dictionary<string, bool> Seats(JsonObject doc)
    {
        Dictionary<string, bool> seats = new(StringComparer.Ordinal);
        foreach (JsonNode? trackNode in doc["tracks"]!.AsArray())
        {
            JsonArray items = Items(trackNode!.AsObject());
            for (int i = 0; i < items.Count; i++)
            {
                JsonObject item = items[i]!.AsObject();
                if (Str(item, "type") != "transition") continue;
                bool flushBefore = i == 0 || Frame(items[i - 1]!.AsObject(), "recordOut") == Frame(item, "recordIn");
                bool flushAfter = i + 1 >= items.Count || Frame(items[i + 1]!.AsObject(), "recordIn") == Frame(item, "recordOut");
                seats[Str(item, "id")!] = flushBefore && flushAfter;
            }
        }

        return seats;
    }

    private static List<string> UnseatedBy(JsonObject before, JsonObject after, string? subject)
    {
        Dictionary<string, bool> was = Seats(before);
        if (was.Count == 0) return [];
        Dictionary<string, bool> now = Seats(after);
        List<string> unseated = [];
        foreach ((string id, bool flush) in was)
        {
            if (id == subject) continue;
            if (now.TryGetValue(id, out bool next) && flush && !next) unseated.Add(id);
        }

        return unseated;
    }

    private static void AssertTransitionsFlushAfter(JsonObject before, JsonObject after, string op)
    {
        Dictionary<string, bool> now = Seats(after);
        if (now.Count == 0) return;
        Dictionary<string, bool> was = Seats(before);
        foreach ((string id, bool flush) in now)
        {
            if (flush) continue;
            if (was.TryGetValue(id, out bool wasFlush) && !wasFlush) continue;
            throw Refuse(PrimitiveRefusalReason.TransitionOffCut, $"transition '{id}' would no longer sit exactly at the boundary between its neighbours", op);
        }
    }

    private static long DurationOf(JsonObject item) => Frame(item, "recordOut") - Frame(item, "recordIn");

    private static long? SourceOffset(JsonObject item)
    {
        if (!SourceOffsetItemTypes.Contains(Str(item, "type") ?? "")) return null;
        return item["sourceIn"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? (long)Num(v) : null;
    }

    private static void WriteSourceOffset(JsonObject item, long value) => item["sourceIn"] = value;

    private static double SourceRate(JsonObject item)
    {
        if (Str(item, "type") != "mediaClip") return 1;
        if (item["playbackRate"] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return 1;
        double rate = Num(v);
        if (!double.IsFinite(rate) || rate <= 0) return 1;
        return Math.Min(10, Math.Max(0.1, rate));
    }

    private static bool IsReversed(JsonObject item) => Str(item, "type") == "mediaClip" && item["reverse"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static bool IsHeld(JsonObject item) => Str(item, "type") == "mediaClip" && item["hold"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    private static long SourceStep(long frames, double rate)
    {
        double magnitude = Math.Abs((double)frames) * rate;
        long step = checked((long)(Math.Sign(frames) * Math.Round(magnitude, MidpointRounding.AwayFromZero)));
        return step == 0 ? 0 : step;
    }

    private static long FramesWithin(long budget, double rate)
    {
        if (budget < 0 || !double.IsFinite(rate) || rate <= 0) return 0;
        double frames = Math.Floor((budget + 0.5) / rate) + 1;
        if (!double.IsFinite(frames)) return 0;
        long count = (long)frames;
        for (int step = 0; step < 4 && count > 0 && SourceStep(count, rate) > budget; step++) count--;
        while (count > 0 && SourceStep(count, rate) > budget) count /= 2;
        return Math.Max(0, count);
    }

    private static long SourceShiftForEdge(JsonObject item, string edge, long delta)
    {
        if (IsHeld(item)) return 0;
        double rate = SourceRate(item);
        if (IsReversed(item)) return edge == "out" ? -SourceStep(delta, rate) : 0;
        return edge == "in" ? SourceStep(delta, rate) : 0;
    }

    private static void EdgeSourceBound(JsonObject item, string edge, Action<double> atLeast, Action<double> atMost)
    {
        long? sourceIn = SourceOffset(item);
        if (sourceIn is null || IsHeld(item)) return;
        double rate = SourceRate(item);
        if (IsReversed(item))
        {
            if (edge == "out") atMost(FramesWithin(sourceIn.Value, rate));
        }
        else if (edge == "in")
        {
            atLeast(-FramesWithin(sourceIn.Value, rate));
        }
    }

    private static void MoveEdge(JsonObject item, string edge, long delta)
    {
        if (delta == 0) return;
        if (edge == "in") item["recordIn"] = checked(Frame(item, "recordIn") + delta);
        else item["recordOut"] = checked(Frame(item, "recordOut") + delta);
        long? sourceIn = SourceOffset(item);
        long shift = SourceShiftForEdge(item, edge, delta);
        if (sourceIn is not null && shift != 0) WriteSourceOffset(item, sourceIn.Value + shift);
    }

    private static long MinDurationOf(JsonObject item)
    {
        if (Str(item, "type") != "mediaClip") return 1;
        long fades = checked((item["fadeInFrames"] is JsonValue fi && fi.GetValueKind() == JsonValueKind.Number ? (long)Num(fi) : 0)
            + (item["fadeOutFrames"] is JsonValue fo && fo.GetValueKind() == JsonValueKind.Number ? (long)Num(fo) : 0));
        return Math.Max(1, fades);
    }

    private static long MaxDurationOf(JsonObject item) => IsReversed(item) ? MaxReverseFrames : long.MaxValue;

    private static void ShiftItem(JsonObject item, long delta)
    {
        item["recordIn"] = checked(Frame(item, "recordIn") + delta);
        item["recordOut"] = checked(Frame(item, "recordOut") + delta);
        if (delta == 0) return;
        ShiftChannelKeys(item["gainDb"], delta);
        ShiftChannelKeys(item["quad"], delta);
        if (item["transform"] is JsonObject transform)
        {
            foreach (string param in TransformParams) ShiftChannelKeys(transform[param], delta);
        }

        string kind = Str(item, "type") ?? "";
        if (kind == "generatorClip") ShiftChannelKeys(item["opacity"], delta);
        if (kind == "insertClip" && item["plates"] is JsonArray plates)
        {
            foreach (JsonNode? plate in plates) if (plate is JsonObject p) ShiftChannelKeys(p["quad"], delta);
        }
    }

    private static void ShiftRange(JsonArray items, int from, long delta)
    {
        for (int i = from; i < items.Count; i++) ShiftItem(items[i]!.AsObject(), delta);
    }

    private static void ShiftChannelKeys(JsonNode? channel, long delta)
    {
        if (channel is not JsonObject obj || obj["keys"] is not JsonArray keys) return;
        foreach (JsonNode? key in keys)
        {
            if (key is JsonObject k && k["frame"] is JsonValue f && f.GetValueKind() == JsonValueKind.Number) k["frame"] = checked(Frame(k, "frame") + delta);
        }
    }

    private static void AssertItemShape(JsonObject item, string path, string op)
    {
        if (string.IsNullOrEmpty(Str(item, "id"))) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.id must be a non-empty string", op);
        if (Str(item, "name") is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.name must be a string", op);
        if (!IsInteger(item["recordIn"]) || !IsInteger(item["recordOut"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path} must use integer frames", op);
        long recordIn = Frame(item, "recordIn");
        long recordOut = Frame(item, "recordOut");
        if (recordIn < 0) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.recordIn must be >= 0, found {recordIn}", op);
        if (recordIn >= recordOut) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.recordOut ({recordOut}) must be greater than recordIn ({recordIn})", op);
        if (item["sourceIn"] is { } sourceIn && sourceIn.GetValueKind() != JsonValueKind.Null && !(IsInteger(sourceIn) && (long)Num(sourceIn) >= 0))
        {
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.sourceIn must be a non-negative integer, found {sourceIn.ToJsonString()}", op);
        }

        string type = Str(item, "type") ?? "";
        if (!ItemTypes.Contains(type)) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.type '{type}' is not an item kind", op);

        if (type == "mediaClip")
        {
            if (item["assetRef"] is not JsonObject) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.assetRef is required on a mediaClip", op);
            if (item["playbackRate"] is { } rate && rate.GetValueKind() != JsonValueKind.Null && !(rate is JsonValue rv && rv.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(rv)) && Num(rv) >= EditTimelineValidator.MinPlaybackRate && Num(rv) <= EditTimelineValidator.MaxPlaybackRate))
            {
                throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.playbackRate must be in [{EditTimelineValidator.MinPlaybackRate}, {EditTimelineValidator.MaxPlaybackRate}] (greater than zero)", op);
            }

            AssertMediaDepth(item, path, op);
        }

        if (type == "titleClip") AssertTransformChannels(item["transform"], path, op);
        if ((type is "caption" or "titleClip") && item["position"] is { } position && position.GetValueKind() != JsonValueKind.Null && !EditTimelineValidator.TextPositions.Contains(StrFromNode(position) ?? ""))
        {
            throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.position is not on the text-position pad", op);
        }
    }

    private static void AssertItemFitsTrack(JsonObject item, JsonObject track, string op, string path)
    {
        if (Str(track, "kind") != "audio") return;
        string type = Str(item, "type") ?? "";
        if (PictureOnlyItemTypes.Contains(type)) throw Refuse(PrimitiveRefusalReason.PictureOnlyOnAudioTrack, $"{path}: a {type} is picture only and cannot sit on an audio track", op);
        if (type == "mediaClip" && Str(item, "blendMode") is { } blend && blend != "normal")
        {
            throw Refuse(PrimitiveRefusalReason.BlendModeOnAudioTrack, $"{path}.blendMode '{blend}' is only allowed on a clip on a video track", op);
        }
    }

    private static void AssertMediaDepth(JsonObject clip, string path, string op)
    {
        long duration = DurationOf(clip);
        static bool Fade(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Math.Floor(Num(v)) == Num(v) && Num(v) >= 0;
        if (clip.ContainsKey("fadeInFrames") && !Fade(clip["fadeInFrames"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeInFrames must be a non-negative integer", op);
        if (clip.ContainsKey("fadeOutFrames") && !Fade(clip["fadeOutFrames"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeOutFrames must be a non-negative integer", op);
        long fades = (clip["fadeInFrames"] is JsonValue fi && fi.GetValueKind() == JsonValueKind.Number ? (long)Num(fi) : 0)
            + (clip["fadeOutFrames"] is JsonValue fo && fo.GetValueKind() == JsonValueKind.Number ? (long)Num(fo) : 0);
        if (fades > duration) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeInFrames: the fades ({fades} frames) are longer than the clip ({duration} frames)", op);
        bool reverse = clip["reverse"] is JsonValue r && r.GetValueKind() == JsonValueKind.True;
        bool hold = clip["hold"] is JsonValue h && h.GetValueKind() == JsonValueKind.True;
        if (reverse && hold) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.reverse: a clip cannot be both reversed and held", op);
        if (reverse && duration > MaxReverseFrames) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.reverse: a reversed clip may span at most {MaxReverseFrames} frames, found {duration}", op);
        AssertChannelValue(clip["gainDb"], $"{path}.gainDb", op);
        AssertTransformChannels(clip["transform"], path, op);
    }

    private static void AssertTransformChannels(JsonNode? transform, string path, string op)
    {
        if (transform is not JsonObject t) return;
        foreach (string param in TransformParams) AssertChannelValue(t[param], $"{path}.transform.{param}", op);
        foreach (string param in new[] { "scale", "scaleY" })
        {
            if (t[param] is not JsonObject channel) continue;
            static bool Bad(JsonNode? v) => !(v is JsonValue n && n.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(n)) && Num(n) > 0 && Num(n) <= 8);
            if (channel["value"] is { } value && value.GetValueKind() != JsonValueKind.Null && !(value is JsonValue z && z.GetValueKind() == JsonValueKind.Number && Num(z) == 0) && Bad(value))
            {
                throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.transform.{param}.value must be a finite number in (0, 8]", op);
            }

            if (channel["keys"] is JsonArray keys)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i] is JsonObject key && Bad(key["value"])) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.transform.{param}.keys[{i}].value must be a finite number in (0, 8]", op);
                }
            }
        }
    }

    private static void AssertChannelValue(JsonNode? channel, string path, string op)
    {
        if (channel is JsonObject o && o.ContainsKey("value") && o["value"] is null) throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{path}.value must be a number or absent, not null", op);
    }

    private static void AssertMarkerShape(JsonObject marker, string path, string op)
    {
        if (string.IsNullOrEmpty(Str(marker, "id"))) throw Refuse(PrimitiveRefusalReason.InvalidMarker, $"{path}.id must be a non-empty string", op);
        if (!IsInteger(marker["frame"]) || Frame(marker, "frame") < 0) throw Refuse(PrimitiveRefusalReason.InvalidMarker, $"{path}.frame must be a non-negative integer", op);
        if (Str(marker, "name") is null) throw Refuse(PrimitiveRefusalReason.InvalidMarker, $"{path}.name must be a string", op);
    }

    private static void AssertTrackShape(JsonObject doc, JsonObject track, string path, string op)
    {
        if (string.IsNullOrEmpty(Str(track, "id"))) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.id must be a non-empty string", op);
        if (doc["tracks"]!.AsArray().Any(t => SameId(t?.AsObject()?["id"], Str(track, "id") ?? ""))) throw Refuse(PrimitiveRefusalReason.TrackIdInUse, $"track id '{Str(track, "id")}' is already in use", op);
        if (StrFromNode(track["kind"]) is not ("video" or "audio")) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.kind must be 'video' or 'audio', found {track["kind"]?.ToJsonString()}", op);
        if (Str(track, "name") is null) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.name must be a string", op);
        if (!(track["height"] is JsonValue hv && hv.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(hv)) && Num(hv) > 0)) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.height must be a positive number", op);
        foreach (string flag in new[] { "locked", "enabled", "mute", "solo" })
        {
            if (track[flag] is not JsonValue fv || fv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.{flag} must be a boolean", op);
        }

        if (track["items"] is not JsonArray items) throw Refuse(PrimitiveRefusalReason.InvalidTrack, $"{path}.items must be an array", op);
        HashSet<string> seen = new(StringComparer.Ordinal);
        JsonObject? previous = null;
        for (int i = 0; i < items.Count; i++)
        {
            JsonObject item = items[i]!.AsObject();
            string itemPath = $"{path}.items[{i}]";
            AssertItemShape(item, itemPath, op);
            AssertItemFitsTrack(item, track, op, itemPath);
            string id = CanonicalId(Str(item, "id")!);
            if (!seen.Add(id)) throw Refuse(PrimitiveRefusalReason.ItemIdInUse, $"{itemPath}.id duplicates item id '{id}'", op);
            RequireFreshItemId(doc, id, op);
            if (previous is not null && Frame(previous, "recordOut") > Frame(item, "recordIn")) throw Refuse(PrimitiveRefusalReason.SpanOccupied, $"{itemPath}.recordIn ({Frame(item, "recordIn")}) overlaps the previous item, which ends at {Frame(previous, "recordOut")}", op);
            previous = item;
        }
    }

    private static void AssertPropertyValue(string key, JsonNode? value, string op)
    {
        static void Fail(string key, string expected, JsonNode? value, string op) =>
            throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be {expected}, found {value?.ToJsonString() ?? "undefined"}", op);

        if (value is null || value.GetValueKind() == JsonValueKind.Null)
        {
            if (key is "name" or "text" or "fontFamily" or "color" or "language" or "enabled" or "reverse" or "hold" or "stabilize"
                or "playbackRate" or "fontSize" or "fadeInFrames" or "fadeOutFrames" or "sourceIn" or "transitionType" or "easing"
                or "generatorType" or "channelMap" or "blendMode" or "retimeQuality" or "sequenceId" or "activeAngleId" or "angles")
            {
                Fail(key, "a value", value, op);
            }

            return;
        }

        JsonValueKind kind = value.GetValueKind();
        switch (key)
        {
            case "name":
            case "text":
            case "fontFamily":
            case "color":
            case "language":
                if (kind != JsonValueKind.String) Fail(key, "a string", value, op);
                return;
            case "enabled":
            case "reverse":
            case "hold":
            case "stabilize":
                if (kind is not (JsonValueKind.True or JsonValueKind.False)) Fail(key, "a boolean", value, op);
                return;
            case "playbackRate":
                if (kind != JsonValueKind.Number || !double.IsFinite(Num(value)) || Num(value) < EditTimelineValidator.MinPlaybackRate || Num(value) > EditTimelineValidator.MaxPlaybackRate) Fail(key, $"a number in [{EditTimelineValidator.MinPlaybackRate}, {EditTimelineValidator.MaxPlaybackRate}] (greater than zero)", value, op);
                return;
            case "fontSize":
                if (kind != JsonValueKind.Number || !double.IsFinite(Num(value))) Fail(key, "a finite number", value, op);
                return;
            case "gainDb":
                if (!IsKeyframedNumber(value, "gainDb")) Fail(key, "null or a keyframed number within [-60, 20] dB with strictly increasing integer frames", value, op);
                return;
            case "transform":
                if (value is not JsonObject transform) Fail(key, "null or a transform object", value, op);
                foreach ((string channelKey, JsonNode? channel) in (JsonObject)value)
                {
                    if (!TransformParams.Contains(channelKey)) Fail(key, $"a transform with only the channels {string.Join(", ", TransformParams)}", value, op);
                    if (channel is null || channel.GetValueKind() == JsonValueKind.Null) continue;
                    if (!IsKeyframedNumber(channel, channelKey)) Fail(key, $"a transform whose '{channelKey}' is a keyframed number inside its range", value, op);
                }

                return;
            case "crop":
                AssertCrop(value, key, op);
                return;
            case "fadeInFrames":
            case "fadeOutFrames":
                if (!IsInteger(value) || (long)Num(value) < 0) Fail(key, "a non-negative integer frame count", value, op);
                return;
            case "sourceIn":
                if (!IsInteger(value) || (long)Num(value) < 0) Fail(key, "a non-negative integer source frame", value, op);
                return;
            case "transitionType":
                if (kind != JsonValueKind.String || !EditTimelineValidator.TransitionTypes.Contains(StrFromNode(value) ?? "")) Fail(key, "a transition type from the catalogue", value, op);
                return;
            case "easing":
                if (kind != JsonValueKind.String || !InterpKinds.Contains(StrFromNode(value) ?? "")) Fail(key, "an interpolation kind", value, op);
                return;
            case "generatorType":
                if (kind != JsonValueKind.String || !EditTimelineValidator.GeneratorTypes.Contains(StrFromNode(value) ?? "")) Fail(key, "a generator type from the catalogue", value, op);
                return;
            case "generatorConfig":
                if (value is not JsonObject) Fail(key, "null or a config object", value, op);
                if (((JsonObject)value)["color"] is { } colour && colour.GetValueKind() != JsonValueKind.Null && (colour.GetValueKind() != JsonValueKind.String || !HexColor.IsMatch(StrFromNode(colour) ?? ""))) Fail(key, "a config whose color is #RRGGBB", value, op);
                return;
            case "assetRef":
                if (!IsAssetRef(value)) Fail(key, "an asset reference ({ kind: 'projectFile', projectFileId } or { kind: 'stepResult', stepResultId })", value, op);
                return;
            case "grade":
                if (value is not JsonObject grade || !IsGradeStack(grade)) Fail(key, "null or a grade stack", value, op);
                return;
            case "mask":
                if (!IsClipMask(value)) Fail(key, "null or a mask", value, op);
                return;
            case "keyer":
            case "matte":
                if (!IsChromaKeyer(value)) Fail(key, "null or a keyer", value, op);
                return;
            case "effects":
                if (value is not JsonArray effects || !IsEffects(effects)) Fail(key, "null or a list of effects", value, op);
                return;
            case "regionEffects":
                if (value is not JsonArray regionEffects || !IsRegionEffects(regionEffects)) Fail(key, "null or a list of region effects", value, op);
                return;
            case "reframe":
                if (!IsReframe(value)) Fail(key, "null or a subject point", value, op);
                return;
            case "sourceRotation":
                if (kind != JsonValueKind.Number || !(Num(value) == 0 || Num(value) == 90 || Num(value) == 180 || Num(value) == 270)) Fail(key, "null, 0, 90, 180 or 270", value, op);
                return;
            case "retimeQuality":
                if (kind != JsonValueKind.String || !EditTimelineValidator.RetimeQualities.Contains(StrFromNode(value) ?? "")) Fail(key, "frame or opticalFlow", value, op);
                return;
            case "cornerPin":
                if (!IsQuadCorners(value)) Fail(key, "null or four corners", value, op);
                return;
            case "quad":
                if (!IsKeyframedQuad(value)) Fail(key, "null or a keyframed quad", value, op);
                return;
            case "template":
                if (kind != JsonValueKind.String || !EditTimelineValidator.TitleTemplates.Contains(StrFromNode(value) ?? "")) Fail(key, "null or a title template from the catalogue", value, op);
                return;
            case "look":
                if (kind != JsonValueKind.String || !EditTimelineValidator.CaptionLooks.Contains(StrFromNode(value) ?? "")) Fail(key, "null or a caption look from the catalogue", value, op);
                return;
            case "band":
                if (value is not JsonObject) Fail(key, "null or a band object", value, op);
                return;
            case "subtext":
                if (kind != JsonValueKind.String) Fail(key, "null or a string", value, op);
                return;
            case "fadeMs":
                if (kind != JsonValueKind.Number || !double.IsFinite(Num(value))) Fail(key, "null or a finite number", value, op);
                return;
            case "position":
                if (kind != JsonValueKind.String || !EditTimelineValidator.TextPositions.Contains(StrFromNode(value) ?? "")) Fail(key, "null or a spot on the 3x3 text pad", value, op);
                return;
            case "channelMap":
                if (kind != JsonValueKind.String || !EditTimelineValidator.ChannelMaps.Contains(StrFromNode(value) ?? "")) Fail(key, "a channel map from the catalogue", value, op);
                return;
            case "audio":
                if (kind != JsonValueKind.String || !EditTimelineValidator.AudioWords.Contains(StrFromNode(value) ?? "")) Fail(key, "a clip-audio word from the catalogue", value, op);
                return;
            case "blendMode":
                if (kind != JsonValueKind.String || !BlendModes.IsKnown(StrFromNode(value))) Fail(key, "a blend mode from the catalogue", value, op);
                return;
            case "intent":
            case "speedRamp":
            case "whips":
            case "border":
            case "box":
            case "sizePolicy":
            case "legibilityFloor":
            case "opacity":
            case "surface":
            case "reflections":
            case "purpose":
            case "overlay":
            case "plates":
            case "audioRamp":
                {
                    string? problem = key switch
                    {
                        "intent" => IntentProblem(value, key),
                        "speedRamp" => SpeedRampProblem(value, key, false, null, key),
                        "whips" => WhipsProblem(value, key),
                        "border" => BorderProblem(value, key),
                        "box" => TitleBoxProblem(value, key),
                        "sizePolicy" => SizePolicyProblem(value, key),
                        "legibilityFloor" => LegibilityFloorProblem(value, key),
                        "opacity" => KeyframedProblem(value, key, 0, 1, MaxKeyframes),
                        "surface" => SurfaceProblem(value, key),
                        "purpose" => EditTimelineValidator.PurposeWords.Contains(StrFromNode(value) ?? "") ? null : $"{key} '{StrFromNode(value)}' is not in the purpose catalogue",
                        "overlay" => OverlayProblem(value, key),
                        "plates" => PlatesProblem(value, key),
                        "audioRamp" => EditTimelineValidator.SeamAudioWords.Contains(StrFromNode(value) ?? "") ? null : $"{key} '{StrFromNode(value)}' is not in the seam-audio catalogue",
                        _ => ReflectionsProblem(value, key),
                    };
                    if (problem is not null) Fail(key, problem, value, op);
                    return;
                }

            case "linkId":
                if (kind != JsonValueKind.String || !LinkIdPattern.IsMatch(StrFromNode(value) ?? "")) Fail(key, "null or 1-64 letters, digits, '-' or '_'", value, op);
                return;
            case "inputProfile":
                if (kind != JsonValueKind.String || !CameraProfiles.IsKnown(StrFromNode(value))) Fail(key, "null or a camera profile from the catalogue", value, op);
                return;
            case "audioSource":
                if (kind != JsonValueKind.String || string.IsNullOrEmpty(StrFromNode(value))) Fail(key, "null, 'program', 'none' or an angle id", value, op);
                return;
            case "sequenceId":
            case "activeAngleId":
                if (kind != JsonValueKind.String || string.IsNullOrEmpty(StrFromNode(value))) Fail(key, "a non-empty id", value, op);
                return;
            case "cuts":
                if (value is not JsonArray) Fail(key, "an array of angle cuts or null", value, op);
                return;
            case "angles":
                if (value is not JsonArray angles || angles.Count == 0) Fail(key, "a non-empty array of angles", value, op);
                return;
        }
    }

    private static void AssertCrop(JsonNode? value, string key, string op)
    {
        if (value is not JsonObject crop) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be null or a crop object", op);
        double Edge(string name)
        {
            if (crop[name] is null) return 0;
            if (crop[name] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !double.IsFinite(Num(v)) || Num(v) < 0 || Num(v) >= 1)
            {
                throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be a crop whose '{name}' is a fraction in [0, 1)", op);
            }

            return Num(v);
        }

        foreach ((string name, JsonNode? _) in crop)
        {
            if (name is not ("left" or "top" or "right" or "bottom")) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be a crop with only left/top/right/bottom", op);
        }

        if (Edge("left") + Edge("right") >= 1 || Edge("top") + Edge("bottom") >= 1) throw Refuse(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be a crop that leaves some picture", op);
    }

    private static bool IsKeyframedNumber(JsonNode? value, string param)
    {
        if (value is not JsonObject keyframed) return false;
        (double min, double max, bool exclusiveMin) = KeyframeRanges.TryGetValue(param, out var range) ? range : (-60, 20, false);
        bool InRange(double v) => double.IsFinite(v) && (exclusiveMin ? v > min : v >= min) && v <= max;

        if (keyframed["value"] is { } staticValue)
        {
            if (staticValue.GetValueKind() == JsonValueKind.Null) return false;
            if (staticValue.GetValueKind() != JsonValueKind.Number) return false;
            double v = Num(staticValue);
            if (!(exclusiveMin && v == 0) && !InRange(v)) return false;
        }

        if (keyframed["keys"] is { } keysNode && keysNode.GetValueKind() != JsonValueKind.Null)
        {
            if (keysNode is not JsonArray keys || keys.Count > MaxKeyframes) return false;
            double previous = double.NegativeInfinity;
            foreach (JsonNode? node in keys)
            {
                if (node is not JsonObject key || !IsInteger(key["frame"]) || key["value"] is not { } valueNode || valueNode.GetValueKind() != JsonValueKind.Number || !InRange(Num(valueNode)))
                {
                    return false;
                }

                if (key["interp"] is { } interp && (interp.GetValueKind() != JsonValueKind.String || !KeyframeInterpKinds.Contains(StrFromNode(interp) ?? ""))) return false;
                double frame = Num(key["frame"]!);
                if (frame <= previous) return false;
                previous = frame;
            }
        }

        return true;
    }

    private static bool IsAssetRef(JsonNode? value)
    {
        if (value is not JsonObject reference) return false;
        bool Id(string name) => reference[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String && (StrFromNode(reference[name]) ?? "").Trim().Length > 0;
        static bool IsAbsent(JsonObject o, string name) => !o.ContainsKey(name) || o[name] is null || o[name]!.GetValueKind() == JsonValueKind.Null;
        return StrFromNode(reference["kind"]) switch
        {
            "projectFile" => Id("projectFileId") && IsAbsent(reference, "stepResultId"),
            "stepResult" => Id("stepResultId") && IsAbsent(reference, "projectFileId"),
            _ => false,
        };
    }

    private static bool IsGradeStack(JsonObject stack)
    {
        if (stack["enabled"] is { } enabled && enabled.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
        if (stack["nodes"] is null || stack["nodes"]!.GetValueKind() == JsonValueKind.Null) return true;
        if (stack["nodes"] is not JsonArray nodes || nodes.Count > MaxGradeNodes) return false;
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (JsonNode? node in nodes)
        {
            if (node is not JsonObject n) return false;
            string? id = Str(n, "id");
            if (string.IsNullOrEmpty(id) || !ids.Add(id)) return false;
            if (n["name"] is { } name && name.GetValueKind() != JsonValueKind.String) return false;
            if (n["enabled"] is { } e && e.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (n["primaries"] is JsonObject p)
            {
                foreach (string wheel in new[] { "lift", "gamma", "gain", "offset" })
                {
                    if (p[wheel] is { } w && w.GetValueKind() != JsonValueKind.Null && !IsWheel(w)) return false;
                }
            }

            if (n["curves"] is JsonObject curves)
            {
                foreach (string channel in new[] { "y", "r", "g", "b" })
                {
                    if (curves[channel] is { } c && c.GetValueKind() != JsonValueKind.Null && !IsCurve(c)) return false;
                }
            }
        }

        return true;
    }

    private static bool IsWheel(JsonNode value)
    {
        if (value is not JsonObject wheel) return false;
        foreach ((string key, JsonNode? channel) in wheel)
        {
            if (key is not ("r" or "g" or "b" or "master")) return false;
            if (channel is not null && channel.GetValueKind() != JsonValueKind.Null && !InRange(channel, -1, 1)) return false;
        }

        return true;
    }

    private static bool IsCurve(JsonNode value)
    {
        if (value.GetValueKind() == JsonValueKind.Null) return true;
        if (value is not JsonArray points || points.Count > MaxCurvePoints) return false;
        double previous = double.NegativeInfinity;
        foreach (JsonNode? point in points)
        {
            if (point is not JsonObject p || !InRange(p["x"], 0, 1) || !InRange(p["y"], 0, 1) || Num(p["x"]!) <= previous) return false;
            previous = Num(p["x"]!);
        }

        return true;
    }

    private static bool IsClipMask(JsonNode value)
    {
        if (value is not JsonObject mask) return false;
        if (StrFromNode(mask["kind"]) == "segmentation")
        {
            if (mask["analysisStepResultId"] is not JsonValue id || id.GetValueKind() != JsonValueKind.String || !Guid.TryParse(StrFromNode(mask["analysisStepResultId"]), out _)) return false;
            if (mask["trackIds"] is not JsonArray ids || ids.Count < 1 || ids.Count > 16 || ids.Any(n => !Regex.IsMatch(StrFromNode(n) ?? "", @"^g\d{1,6}$"))) return false;
            if (ids.Select(n => StrFromNode(n) ?? "").Distinct().Count() != ids.Count) return false;
            if (mask["invert"] is not JsonValue inv || inv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (!InRange(mask["featherPx"], 0, 64)) return false;
            return true;
        }

        if (mask["kind"] is { } kind && (kind.GetValueKind() != JsonValueKind.String || !EditTimelineValidator.MaskKinds.Contains(StrFromNode(kind) ?? ""))) return false;
        foreach (string edge in new[] { "x", "y", "w", "h" }) if (mask[edge] is { } v && v.GetValueKind() != JsonValueKind.Null && !InRange(v, 0, 1)) return false;
        if (mask["feather"] is { } feather && feather.GetValueKind() != JsonValueKind.Null && !InRange(feather, 0, 0.5)) return false;
        if (mask["invert"] is { } invert && invert.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
        return true;
    }

    private static bool IsChromaKeyer(JsonNode value)
    {
        if (value is not JsonObject keyer) return false;
        if (keyer["color"] is { } colour && colour.GetValueKind() != JsonValueKind.Null && (colour.GetValueKind() != JsonValueKind.String || !HexColor.IsMatch(StrFromNode(colour) ?? ""))) return false;
        if (keyer["similarity"] is { } similarity && similarity.GetValueKind() != JsonValueKind.Null && !(similarity.GetValueKind() == JsonValueKind.Number && Num(similarity) > 0 && Num(similarity) <= 1)) return false;
        if (keyer["blend"] is { } blend && blend.GetValueKind() != JsonValueKind.Null && !InRange(blend, 0, 1)) return false;
        if (keyer["spill"] is { } spill && spill.GetValueKind() != JsonValueKind.Null && !InRange(spill, 0, 1)) return false;
        if (keyer["plateDominance"] is { } dominance && dominance.GetValueKind() != JsonValueKind.Null && !(IsInteger(dominance) && Num(dominance) >= 0 && Num(dominance) <= 255)) return false;
        return true;
    }

    private static bool IsEffects(JsonArray effects)
    {
        if (effects.Count > MaxEffects) return false;
        foreach (JsonNode? node in effects)
        {
            if (node is not JsonObject effect) return false;
            string? type = Str(effect, "type");
            if (type is null || !EditTimelineValidator.EffectTypes.Contains(type)) return false;
            if (effect["amount"] is { } amount && amount.GetValueKind() != JsonValueKind.Null && !InRange(amount, 0, type == "blur" ? MaxBlurAmount : 1)) return false;
            if (effect["enabled"] is { } enabled && enabled.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
        }

        return true;
    }

    private static bool IsRegionEffects(JsonArray effects)
    {
        if (effects.Count > MaxRegionEffects) return false;
        foreach (JsonNode? node in effects)
        {
            if (node is not JsonObject effect) return false;
            string? word = Str(effect, "effect");
            if (word is null || !EditTimelineValidator.RegionEffectWords.Contains(word)) return false;
            if (!InRange(effect["strength"], 0, 2)) return false;
            if (effect["opacity"] is { } opacity && opacity.GetValueKind() != JsonValueKind.Null && !InRange(opacity, 0, 1)) return false;
            if (effect["enabled"] is not JsonValue enabled || enabled.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
            if (effect["mask"] is not { } mask || !IsClipMask(mask)) return false;
        }

        return true;
    }

    private static bool IsReframe(JsonNode value)
    {
        if (value is not JsonObject reframe) return false;
        return (reframe["x"] is null || reframe["x"]!.GetValueKind() == JsonValueKind.Null || InRange(reframe["x"], 0, 1))
            && (reframe["y"] is null || reframe["y"]!.GetValueKind() == JsonValueKind.Null || InRange(reframe["y"], 0, 1));
    }

    private static bool IsQuadCorners(JsonNode? value)
    {
        if (value is not JsonObject quad) return false;
        foreach (string corner in new[] { "topLeft", "topRight", "bottomRight", "bottomLeft" })
        {
            if (quad[corner] is not JsonObject point || !InRange(point["x"], -1, 2) || !InRange(point["y"], -1, 2)) return false;
        }

        return true;
    }

    private static bool IsKeyframedQuad(JsonNode value)
    {
        if (value is not JsonObject keyframed) return false;
        if (keyframed["value"] is { } staticValue && staticValue.GetValueKind() != JsonValueKind.Null && !IsQuadCorners(staticValue)) return false;
        if (keyframed["keys"] is null || keyframed["keys"]!.GetValueKind() == JsonValueKind.Null) return true;
        if (keyframed["keys"] is not JsonArray keys || keys.Count > MaxKeyframes) return false;
        double previous = double.NegativeInfinity;
        foreach (JsonNode? node in keys)
        {
            if (node is not JsonObject key || !IsInteger(key["frame"]) || !IsQuadCorners(key["value"])) return false;
            if (key["interp"] is { } interp && (interp.GetValueKind() != JsonValueKind.String || !KeyframeInterpKinds.Contains(StrFromNode(interp) ?? ""))) return false;
            double frame = Num(key["frame"]!);
            if (frame <= previous) return false;
            previous = frame;
        }

        return true;
    }

    private static string? IntentProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject intent) return $"{path} must be an object";
        string? kind = Str(intent, "kind");
        if (kind is null || !EditTimelineValidator.IntentKinds.Contains(kind)) return $"{path}.kind '{kind}' is not in the intent catalogue";
        if (Has(intent, "anchorId") && !LinkIdPattern.IsMatch(Str(intent, "anchorId") ?? "")) return $"{path}.anchorId must be 1-64 letters, digits, '-' or '_'";
        if (Has(intent, "text") && (Str(intent, "text") is not { } text || text.Length > 500 || OverlayTextSanitizer.Sanitize(text, int.MaxValue).Length != text.Length)) return $"{path}.text must be at most 500 characters with no control or bidi characters";
        return null;
    }

    private static string? SpeedRampProblem(JsonNode? value, string path, bool hold, JsonNode? playbackRate, string rateOwnerPath)
    {
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return null;
        if (value is not JsonObject ramp) return $"{path} must be an object";
        if (!InRange(ramp["fromRate"], 0.1, 16)) return $"{path}.fromRate must be in [0.1, 16]";
        if (!InRange(ramp["toRate"], 0.1, 16)) return $"{path}.toRate must be in [0.1, 16]";
        if (ramp["easing"] is { } easing && (easing.GetValueKind() != JsonValueKind.String || !EditTimelineValidator.RampEasings.Contains(StrFromNode(easing) ?? ""))) return $"{path}.easing '{StrFromNode(ramp["easing"])}' is not in the ramp-easing catalogue";
        if (hold) return $"{path} a held clip cannot carry a speed ramp";
        if (playbackRate is null || playbackRate.GetValueKind() == JsonValueKind.Null) return null;
        double rate = playbackRate.GetValueKind() == JsonValueKind.Number ? Num(playbackRate) : 1;
        double from = Num(ramp["fromRate"]!);
        double to = Num(ramp["toRate"]!);
        double weight = Str(ramp, "easing") == "easeIn" ? 1.0 / 3 : Str(ramp, "easing") == "easeOut" ? 2.0 / 3 : 0.5;
        double mean = from + ((to - from) * weight);
        if (!double.IsFinite(rate) || Math.Abs(rate - mean) > 0.01) return $"{rateOwnerPath}.playbackRate must equal the speed ramp's average rate {Math.Round(mean, 3)} (within 0.01)";
        return null;
    }

    private static string? WhipsProblem(JsonNode? value, string path)
    {
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return null;
        if (value is not JsonArray whips) return $"{path} must be an array of whips";
        if (whips.Count > 2) return $"{path} at most 2 whips may be applied (one per side), found {whips.Count}";
        HashSet<string> seenSides = new(StringComparer.Ordinal);
        for (int i = 0; i < whips.Count; i++)
        {
            if (whips[i] is not JsonObject whip) return $"{path}[{i}] whip must not be null";
            string? side = Str(whip, "side");
            if (side is not null && !seenSides.Add(side)) return $"{path} a clip may carry at most one whip per side";
            if (side is not ("in" or "out")) return $"{path}[{i}].side whip side '{StrFromNode(whip["side"])}' must be in or out";
            if (!IsInteger(whip["frames"]) || !InRange(whip["frames"], 1, 120)) return $"{path}[{i}].frames whip frames must be in [1, 120], found {whip["frames"]?.ToJsonString() ?? "undefined"}";
            if (!InRange(whip["fromOffset"], -4, 4) || !InRange(whip["toOffset"], -4, 4)) return $"{path}[{i}].fromOffset whip offsets must be finite and within ±4, found {whip["fromOffset"]?.ToJsonString() ?? "undefined"} and {whip["toOffset"]?.ToJsonString() ?? "undefined"}";
            if (!InRange(whip["blurSigma"], 0, 128)) return $"{path}[{i}].blurSigma whip blurSigma must be in [0, 128], found {whip["blurSigma"]?.ToJsonString() ?? "undefined"}";
            if (Str(whip, "easing") != "linear") return $"{path}[{i}].easing whip easing '{StrFromNode(whip["easing"])}' must be linear";
        }
        return null;
    }

    private static string? BorderProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject border) return $"{path} must be an object";
        if (!InRange(border["width"], 0, 0.1)) return $"{path}.width must be in [0, 0.1]";
        if (border["radius"] is { } radius && radius.GetValueKind() != JsonValueKind.Null && !InRange(radius, 0, 0.5)) return $"{path}.radius must be in [0, 0.5]";
        if (border["color"] is { } colour && colour.GetValueKind() != JsonValueKind.Null && (colour.GetValueKind() != JsonValueKind.String || !HexColor.IsMatch(StrFromNode(colour) ?? ""))) return $"{path}.color must be a #RRGGBB string";
        return null;
    }

    private static string? TitleBoxProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject box) return $"{path} must be an object";
        if (box["opacity"] is { } opacity && opacity.GetValueKind() != JsonValueKind.Null && !InRange(opacity, 0, 1)) return $"{path}.opacity must be in [0, 1]";
        if (box["padding"] is { } padding && padding.GetValueKind() != JsonValueKind.Null && !InRange(padding, 0, 0.2)) return $"{path}.padding must be in [0, 0.2]";
        if (box["color"] is { } colour && colour.GetValueKind() != JsonValueKind.Null && (colour.GetValueKind() != JsonValueKind.String || !HexColor.IsMatch(StrFromNode(colour) ?? ""))) return $"{path}.color must be a #RRGGBB string";
        if (Has(box, "widthPct") && !(IsInteger(box["widthPct"]) && InRange(box["widthPct"], 30, 100))) return $"{path}.widthPct must be between 30 and 100";
        if (Has(box, "heightPct") && !(IsInteger(box["heightPct"]) && InRange(box["heightPct"], 6, 40))) return $"{path}.heightPct must be between 6 and 40";
        return null;
    }

    private static string? SizePolicyProblem(JsonNode? value, string path) =>
        value is null || value.GetValueKind() == JsonValueKind.Null || EditTimelineValidator.TitleSizePolicies.Contains(StrFromNode(value) ?? "") ? null : $"{path} '{StrFromNode(value)}' is not in the size-policy catalogue";

    private static string? LegibilityFloorProblem(JsonNode? value, string path) =>
        value is null || value.GetValueKind() == JsonValueKind.Null || InRange(value, 0, 0.2) ? null : $"{path} must be in [0, 0.2]";

    private static string? ReflectionsProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject reflections) return $"{path} must be an object";
        if (reflections["strength"] is { } strength && strength.GetValueKind() != JsonValueKind.Null && !InRange(strength, 0, 1)) return $"{path}.strength must be in [0, 1]";
        if (reflections["blur"] is { } blur && blur.GetValueKind() != JsonValueKind.Null && !InRange(blur, 0, 1)) return $"{path}.blur must be in [0, 1]";
        return null;
    }

    private static string? SurfaceProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject surface) return $"{path} must be an object";
        string kind = surface["kind"] is null ? "flat" : StrFromNode(surface["kind"]) ?? "";
        if (!EditTimelineValidator.SurfaceKinds.Contains(kind)) return $"{path}.kind '{kind}' is not in the surface catalogue";
        if (Has(surface, "columns") && !IsInteger(surface["columns"])) return $"{path}.columns must be an integer";
        if (Has(surface, "rows") && !IsInteger(surface["rows"])) return $"{path}.rows must be an integer";
        long columns = surface["columns"] is { } c && c.GetValueKind() == JsonValueKind.Number ? (long)Num(c) : 0;
        long rows = surface["rows"] is { } r && r.GetValueKind() == JsonValueKind.Number ? (long)Num(r) : 0;
        JsonArray? points = surface["points"] as JsonArray;
        if (kind == "flat") return points is { Count: > 0 } || columns != 0 || rows != 0 ? $"{path} a flat surface carries no mesh points" : null;
        if (columns < 2 || columns > 16 || rows < 2 || rows > 16) return $"{path}.columns a mesh needs columns and rows in [2, 16]";
        if (points is null || points.Count != columns * rows) return $"{path}.points a mesh needs exactly columns x rows ({columns * rows}) points";
        for (int i = 0; i < points.Count; i++)
        {
            if (points[i] is not JsonObject p || !InRange(p["x"], -1, 2) || !InRange(p["y"], -1, 2)) return $"{path}.points[{i}] mesh points must be finite and in [-1, 2]";
        }

        return null;
    }

    private static string? OverlayProblem(JsonNode? value, string path)
    {
        if (value is not JsonObject overlay) return $"{path} must be an object";
        if (!EditTimelineValidator.OverlayForms.Contains(Str(overlay, "form") ?? "")) return $"{path}.form '{Str(overlay, "form")}' is not in the overlay catalogue";
        if (Has(overlay, "anchor") && !EditTimelineValidator.TextPositions.Contains(Str(overlay, "anchor") ?? "")) return $"{path}.anchor '{Str(overlay, "anchor")}' is not on the position pad";
        if (Has(overlay, "audio") && !EditTimelineValidator.OverlayAudioWords.Contains(Str(overlay, "audio") ?? "")) return $"{path}.audio '{Str(overlay, "audio")}' is not in the overlay-audio catalogue";
        if (Has(overlay, "size") && !(InRange(overlay["size"], 0, 1) && Num(overlay["size"]!) > 0)) return $"{path}.size must be in (0, 1]";
        if (Has(overlay, "opacity") && !InRange(overlay["opacity"], 0, 1)) return $"{path}.opacity must be in [0, 1]";
        if (Has(overlay, "safeMargin") && !InRange(overlay["safeMargin"], 0, 0.15)) return $"{path}.safeMargin must be in [0, 0.15]";
        return null;
    }

    private static string? PlatesProblem(JsonNode? value, string path)
    {
        if (value is not JsonArray plates) return $"{path} must be an array";
        if (plates.Count > MaxInsertPlates) return $"{path} an insert carries at most {MaxInsertPlates} extra plates";
        for (int i = 0; i < plates.Count; i++)
        {
            if (plates[i] is not JsonObject plate) return $"{path}[{i}] plate must not be null";
            if (Has(plate, "assetRef") && !IsAssetRef(plate["assetRef"])) return $"{path}[{i}].assetRef must be a project file or step result reference";
            if (plate["quad"] is null || plate["quad"]!.GetValueKind() == JsonValueKind.Null || !IsKeyframedQuad(plate["quad"]!)) return $"{path}[{i}].quad.keys a plate needs a tracked quad with at least one keyframe";
        }

        return null;
    }

    private static string? KeyframedProblem(JsonNode? value, string path, double min, double max, int maxKeys)
    {
        if (value is not JsonObject channel) return $"{path} must be an object";
        if (Has(channel, "value") && !InRange(channel["value"], min, max)) return $"{path}.value must be in [{min}, {max}]";
        if (!Has(channel, "keys")) return null;
        if (channel["keys"] is not JsonArray keys) return $"{path}.keys must be an array";
        if (keys.Count > maxKeys) return $"{path}.keys a keyframed value must carry at most {maxKeys} keyframes";
        double previous = double.NegativeInfinity;
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is not JsonObject key || !InRange(key["value"], min, max)) return $"{path}.keys[{i}].value must be in [{min}, {max}]";
            if (!IsInteger(key["frame"]) || Num(key["frame"]!) <= previous) return $"{path}.keys[{i}].frame keyframes must be strictly increasing integers";
            if (key["interp"] is { } interp && (interp.GetValueKind() != JsonValueKind.String || !KeyframeInterpKinds.Contains(StrFromNode(interp) ?? ""))) return $"{path}.keys[{i}].interp is not an interpolation kind";
            previous = Num(key["frame"]!);
        }

        return null;
    }

    private static JsonObject RequireTrack(JsonObject doc, string trackId, string op, string? unknownDetail = null)
    {
        JsonObject? track = doc["tracks"]!.AsArray().Select(n => n!.AsObject()).FirstOrDefault(t => SameId(t["id"], trackId));
        if (track is null) throw Refuse(PrimitiveRefusalReason.UnknownTrack, unknownDetail ?? $"unknown track id '{trackId}'", op);
        if (track["locked"] is JsonValue l && l.GetValueKind() == JsonValueKind.True) throw Refuse(PrimitiveRefusalReason.TrackLocked, $"track '{trackId}' is locked", op);
        return track;
    }

    private static (JsonObject Track, JsonArray Items, int Index, JsonObject Item) RequireItemTrack(JsonObject doc, string trackId, string op)
    {
        JsonObject track = RequireTrack(doc, trackId, op,
            $"unknown track id '{trackId}': no track on this timeline carries that id, so the item cannot land there; create it with an addTrack op first, then add the item to that track id");
        return (track, Items(track), -1, track);
    }

    private static (JsonObject Track, JsonArray Items, int Index, JsonObject Item) RequireItem(JsonObject doc, string itemId, string op)
    {
        foreach (JsonNode? node in doc["tracks"]!.AsArray())
        {
            JsonObject track = node!.AsObject();
            JsonArray items = Items(track);
            for (int i = 0; i < items.Count; i++)
            {
                if (!SameId(items[i]!.AsObject()["id"], itemId)) continue;
                if (track["locked"] is JsonValue l && l.GetValueKind() == JsonValueKind.True) throw Refuse(PrimitiveRefusalReason.TrackLocked, $"track '{Str(track, "id")}' is locked", op);
                return (track, items, i, items[i]!.AsObject());
            }
        }

        throw Refuse(PrimitiveRefusalReason.UnknownItem, $"unknown item id '{itemId}'", op);
    }

    private static void RequireFreshItemId(JsonObject doc, string itemId, string op)
    {
        IEnumerable<JsonNode?> tracks = doc["tracks"]!.AsArray().AsEnumerable();
        if (doc["sequences"] is JsonArray sequences) tracks = tracks.Concat(sequences.SelectMany(s => s!["tracks"]!.AsArray()));
        if (tracks.Any(t => Items(t!.AsObject()).Any(i => SameId(i!.AsObject()["id"], itemId))))
        {
            throw Refuse(PrimitiveRefusalReason.ItemIdInUse, $"item id '{itemId}' is already in use", op);
        }
    }

    private static JsonObject? TrackById(JsonObject doc, string trackId) =>
        doc["tracks"]!.AsArray().Select(n => n!.AsObject()).FirstOrDefault(t => SameId(t["id"], trackId));

    private static JsonArray Items(JsonObject track) => track["items"]!.AsArray();

    private static int CanonicalIndex(JsonArray items, long recordIn)
    {
        int index = 0;
        while (index < items.Count && Frame(items[index]!.AsObject(), "recordIn") < recordIn) index++;
        return index;
    }

    private static void AssertStructure(EditTimeline document, string op)
    {
        ValidationResult result = EditTimelineValidator.ValidateStructure(document);
        if (result.IsValid) return;
        (string path, string message) = result.Violations[0];
        throw Refuse(PrimitiveRefusalReason.InvalidItem, $"the op would leave a structurally invalid document at {path}: {message}", op);
    }

    private static JsonObject ToNode(EditTimeline timeline)
    {
        JsonObject node = JsonNode.Parse(JsonSerializer.Serialize(timeline, EditTimelineJson.Options))!.AsObject();
        foreach (string key in new[] { "inOut", "colorGroups", "sequences", "buses", "annotations", "seed" })
            if (node[key] is null) node.Remove(key);
        return node;
    }

    private static EditTimeline FromNode(JsonObject doc) => JsonSerializer.Deserialize<EditTimeline>(doc.ToJsonString(), EditTimelineJson.BodyOptions)!;

    private static string RequireString(JsonObject obj, string key, string op) =>
        Str(obj, key) ?? throw Refuse(PrimitiveRefusalReason.InvalidItem, $"{op}.{key} must be a string", op);

    private static string? Str(JsonObject? obj, string key) => obj?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static string? StrFromNode(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static bool SameId(JsonNode? node, string raw) =>
        Guid.TryParse(raw, out Guid id) ? Guid.TryParse(StrFromNode(node), out Guid other) && id == other : StrFromNode(node) == raw;

    private static string CanonicalId(string raw) => Guid.TryParse(raw, out Guid id) ? id.ToString() : raw;

    private static bool Has(JsonObject obj, string key) => obj.ContainsKey(key) && obj[key] is not null;

    private static long Frame(JsonObject obj, string key) => Lng(obj[key]!);

    private static double Num(JsonNode node) => double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    private static long Lng(JsonNode node)
    {
        string text = node.ToJsonString();
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long whole)
            ? whole
            : checked((long)double.Parse(text, CultureInfo.InvariantCulture));
    }

    private static bool IsInteger(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        double d = Num(v);
        return double.IsFinite(d) && Math.Floor(d) == d;
    }

    private static bool InRange(JsonNode? node, double min, double max) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && double.IsFinite(Num(v)) && Num(v) >= min && Num(v) <= max;

    private static void WriteField(JsonObject target, string key, JsonNode? value, bool hasValue)
    {
        if (!hasValue) target.Remove(key);
        else target[key] = value;
    }

    private static OpsRefusalException Refuse(PrimitiveRefusalReason reason, string message, string op) => new(reason, message, op);
}

internal sealed class OpsRefusalException(PrimitiveRefusalReason reason, string message, string op) : Exception(message)
{
    public PrimitiveRefusalReason Reason { get; } = reason;

    public string Op { get; } = op;
}
