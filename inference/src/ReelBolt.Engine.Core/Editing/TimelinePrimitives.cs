using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// Why a primitive refused. The closed set a fold maps to its own drop reasons; append-only, never renumbered.
/// </summary>
public enum PrimitiveRefusalReason
{
    UnknownItem,
    UnknownTrack,
    TrackLocked,
    ItemIdInUse,
    InvalidItem,
    OverlapsPreceding,
    PartialOverlapFollowing,
    PictureOnlyOnAudioTrack,
    BlendModeOnAudioTrack,
    TransitionOffCut,
    PropertyNotSettable,
    PropertyValueInvalid,
    RequiredPropertyCleared,
    NotAMediaClip,
    NotFollowedByMediaClip,
    NotAdjacent,
    InvalidTransitionFrames,
    ConsumesClip,
    InvalidTransition,
    InsufficientHandles,
    InvalidKeyframe,
    UnknownChannel,
    ValueOutOfRange,
    UnknownInterpolation,
    TooManyKeyframes,
    ChannelNotOnTarget,
    ChannelNotKeyframed,

    /// <summary>The item carries something this port does not model (mask, region effects, multicam cuts); the engine may accept it, the primitive declines.</summary>
    UnsupportedItem,

    /// <summary>The key is settable in the engine but this port does not model its value rules; the primitive declines it.</summary>
    UnsupportedProperty,

    /// <summary>A frame computation left the 64-bit range.</summary>
    Overflow,

    /// <summary>An unexpected failure inside the primitive; the caller gets a refusal, never an exception.</summary>
    Internal,

    /// <summary>The op's <c>type</c> is not a member of the closed catalogue.</summary>
    UnknownOp,

    /// <summary>The op is a catalogue member this applier does not execute yet.</summary>
    UnsupportedOp,

    /// <summary>A marker id named by an op is not in the document.</summary>
    UnknownMarker,

    /// <summary>A marker id an op would add is already in use.</summary>
    MarkerIdInUse,

    /// <summary>A marker would violate its own field shape.</summary>
    InvalidMarker,

    /// <summary>A marker frame would break the list's frame ordering.</summary>
    MarkerOrder,

    /// <summary>An index is outside the range its list allows.</summary>
    InvalidIndex,

    /// <summary>A track id an op would add is already in use.</summary>
    TrackIdInUse,

    /// <summary>A track would violate its own field shape.</summary>
    InvalidTrack,

    /// <summary>A trim mode needs a neighbour on the named edge and there is none.</summary>
    MissingNeighbour,

    /// <summary>No delta satisfies the trim's clamps (the allowed range is empty).</summary>
    EmptyTrimRange,

    /// <summary>A span would overlap an item already on the track.</summary>
    SpanOccupied,

    /// <summary>A frame delta must be an integer (or a non-zero integer) and is not.</summary>
    InvalidDelta,

    /// <summary>The op's own inverse program does not restore the input document exactly.</summary>
    InexactInverse,
}

/// <summary>A refusal: the closed <see cref="Reason"/>, a human message (the engine's wording where it has one) and the wire op it belongs to.</summary>
public sealed record PrimitiveRefusal(PrimitiveRefusalReason Reason, string Message, string Op);

/// <summary>The outcome of a primitive: exactly one of <see cref="Edit"/> and <see cref="Refusal"/>. Primitives never throw.</summary>
public sealed record PrimitiveResult(TimelineEdit? Edit, PrimitiveRefusal? Refusal)
{
    /// <summary>True when the primitive applied.</summary>
    public bool Applied => Edit is not null;

    internal static PrimitiveResult Of(TimelineEdit edit) => new(edit, null);

    internal static PrimitiveResult Refused(PrimitiveRefusal refusal) => new(null, refusal);
}

internal sealed class TimelinePrimitiveException(PrimitiveRefusalReason reason, string message, string op) : Exception(message)
{
    public PrimitiveRefusalReason Reason { get; } = reason;

    public string Op { get; } = op;
}

/// <summary>One keyframe to add: the frame (timeline-absolute), the value and the interpolation word.</summary>
public sealed record KeyframeSpec(long Frame, double Value, string Interp);

/// <summary>
/// What one primitive produced: the new document and the real engine ops (the wire shape of
/// <c>web/lib/editing/engine/ops.ts</c>) that, applied by <c>apply.ts</c> to the old document, give exactly it.
/// </summary>
public sealed record TimelineEdit(EditTimeline Document, IReadOnlyList<JsonObject> Ops);

/// <summary>
/// The structural primitives a fold over an edit timeline needs (the batch-level <c>RunTimeline.ITimelineFold</c> is built on these). Each one produces the document and the
/// engine ops <c>apply.ts</c> would; <c>TimelinePrimitivesContractTests</c> pins them to the shared contract corpus.
/// </summary>
public interface ITimelinePrimitives
{
    /// <summary>Ripple-delete one item (the engine's <c>extract</c>).</summary>
    PrimitiveResult RippleRemove(EditTimeline timeline, string itemId);

    /// <summary>Splice an item into a track at its canonical position, rippling what follows (the engine's <c>insert</c>).</summary>
    PrimitiveResult InsertClip(EditTimeline timeline, string trackId, JsonObject item);

    /// <summary>Set one allowlisted scalar property on one item; a null <paramref name="value"/> clears it (the engine's <c>setProperty</c>).</summary>
    PrimitiveResult SetProperty(EditTimeline timeline, string itemId, string key, JsonNode? value);

    /// <summary>Set keyframes on one channel of a media clip (<paramref name="targetIsTrack"/> false) or a track (the engine's <c>setKeyframe</c>, once per key).</summary>
    PrimitiveResult AddKeyframes(EditTimeline timeline, string targetId, bool targetIsTrack, string param, IReadOnlyList<KeyframeSpec> keys);

    /// <summary>Put a transition across the cut after a media clip (the engine's <c>addTransition</c>).</summary>
    PrimitiveResult AddTransition(EditTimeline timeline, string afterItemId, JsonObject transition, long framesBefore, long framesAfter);
}

/// <summary>
/// C# port of the five structural ops a fold needs, mirroring <c>web/lib/editing/engine/apply.ts</c>
/// (<c>applyExtract</c>, <c>applyInsert</c>, <c>applySetProperty</c>, <c>applySetKeyframe</c>, <c>applyAddTransition</c>).
/// It works on the document's JSON so every field the engine does not touch is carried through untouched.
/// Refusals are returned as a typed <see cref="PrimitiveRefusal"/>, never thrown; the whole-document structure re-check the engine runs after an op
/// (multicam and compound shape) is not repeated here, the server validator remains the trust boundary.
/// </summary>
public sealed class TimelinePrimitives : ITimelinePrimitives
{
    private static readonly string[] TransformParams = ["positionX", "positionY", "scale", "scaleY", "rotation", "opacity"];

    private static readonly Dictionary<string, (double Min, double Max, bool ExclusiveMin, double Identity)> KeyframeRanges = new(StringComparer.Ordinal)
    {
        ["gainDb"] = (-60, 20, false, 0),
        ["positionX"] = (-2, 2, false, 0),
        ["positionY"] = (-2, 2, false, 0),
        ["scale"] = (0, 8, true, 1),
        ["scaleY"] = (0, 8, true, 1),
        ["rotation"] = (-360, 360, false, 0),
        ["opacity"] = (0, 1, false, 1),
    };

    private static readonly string[] InterpKinds = ["linear", "easeInQuad", "easeOutQuad", "easeInOutQuad", "easeInCubic", "easeOutCubic", "easeInOutCubic", "step", "smoothstep"];

    private static readonly string[] TransitionTypes =
    [
        "fade", "dissolve", "fadeblack", "fadewhite", "fadegrays", "distance", "pixelize",
        "wipeleft", "wiperight", "wipeup", "wipedown", "wipetl", "wipetr", "wipebl", "wipebr",
        "slideleft", "slideright", "slideup", "slidedown",
        "smoothleft", "smoothright", "smoothup", "smoothdown",
        "circlecrop", "rectcrop", "circleopen", "circleclose",
        "vertopen", "vertclose", "horzopen", "horzclose",
        "diagtl", "diagtr", "diagbl", "diagbr",
        "hlslice", "hrslice", "vuslice", "vdslice",
        "radial", "zoomin", "squeezev", "squeezeh", "hblur",
        "coverleft", "coverright", "coverup", "coverdown", "revealleft", "revealright", "revealup", "revealdown",
        "hlwind", "hrwind", "vuwind", "vdwind",
    ];

    private static readonly string[] PictureOnlyItemTypes = ["titleClip", "caption", "generatorClip", "insertClip", "adjustmentClip"];

    private const int MaxKeyframes = 256;

    private static readonly System.Text.RegularExpressions.Regex LinkIdPattern = new("^[A-Za-z0-9_-]{1,64}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly string[] TextPositions = ["topLeft", "topCenter", "topRight", "middleLeft", "center", "middleRight", "bottomLeft", "bottomCenter", "bottomRight"];

    private static readonly string[] CaptionLooks = ["clean", "bold", "boxed", "outline", "spotlight"];

    private static readonly string[] ChannelMaps = ["stereo", "left", "right", "mono", "swap"];

    private static readonly string[] AudioWords = ["mix", "muted"];

    private static readonly string[] BlendModes = ["normal", "multiply", "screen", "overlay", "softLight", "hardLight", "darken", "lighten", "add", "difference"];

    private static readonly string[] CameraProfiles = ["appleLog", "djiDLog", "djiDLogM", "sonySLog3", "panasonicVLog", "canonCLog3", "arriLogC3", "arriLogC4", "fujiFLog", "fujiFLog2", "nikonNLog", "redLog3G10"];

    /// <summary>The scalar keys <see cref="SetProperty"/> supports, with the item kinds each is allowlisted on (<c>SET_PROPERTY_ALLOWLIST</c>).</summary>
    /// <summary>The engine's <c>SET_PROPERTY_ALLOWLIST</c>.</summary>
    private static readonly Dictionary<string, string[]> Allowlist = new(StringComparer.Ordinal)
    {
        ["mediaClip"] = ["name", "enabled", "playbackRate", "sourceIn", "gainDb", "transform", "crop", "reverse", "sourceRotation", "hold", "fadeInFrames", "fadeOutFrames", "assetRef", "grade", "mask", "keyer", "effects", "regionEffects", "stabilize", "reframe", "retimeQuality", "cornerPin", "channelMap", "linkId", "inputProfile", "blendMode", "audio"],
        ["titleClip"] = ["name", "enabled", "text", "fontSize", "fontFamily", "color", "template", "position", "transform", "band", "subtext", "fadeMs"],
        ["generatorClip"] = ["name", "enabled", "generatorType", "generatorConfig"],
        ["insertClip"] = ["name", "enabled", "matte", "quad"],
        ["caption"] = ["name", "enabled", "text", "language", "look", "position"],
        ["transition"] = ["name", "enabled", "transitionType", "easing"],
        ["compoundClip"] = ["name", "enabled", "sourceIn", "sequenceId"],
        ["multicamClip"] = ["name", "enabled", "sourceIn", "gainDb", "activeAngleId", "cuts", "angles", "audioSource"],
        ["adjustmentClip"] = ["name", "enabled", "grade", "effects"],
    };

    private static readonly Dictionary<string, (string[] Kinds, string Shape)> SettableKeys = new(StringComparer.Ordinal)
    {
        ["name"] = (["mediaClip", "titleClip", "generatorClip", "insertClip", "caption", "transition", "compoundClip", "multicamClip", "adjustmentClip"], "string"),
        ["enabled"] = (["mediaClip", "titleClip", "generatorClip", "insertClip", "caption", "transition", "compoundClip", "multicamClip", "adjustmentClip"], "bool"),
        ["text"] = (["titleClip", "caption"], "string"),
        ["fontFamily"] = (["titleClip"], "string"),
        ["color"] = (["titleClip"], "string"),
        ["language"] = (["caption"], "string"),
        ["fontSize"] = (["titleClip"], "number"),
        ["audio"] = (["mediaClip"], "audioWord"),
    };

    /// <inheritdoc />
    public PrimitiveResult RippleRemove(EditTimeline timeline, string itemId) => Run(() => RippleRemoveCore(timeline, itemId));

    /// <inheritdoc />
    public PrimitiveResult InsertClip(EditTimeline timeline, string trackId, JsonObject item) => Run(() => InsertClipCore(timeline, trackId, item));

    /// <inheritdoc />
    public PrimitiveResult SetProperty(EditTimeline timeline, string itemId, string key, JsonNode? value) => Run(() => SetPropertyCore(timeline, itemId, key, value));

    /// <inheritdoc />
    public PrimitiveResult AddKeyframes(EditTimeline timeline, string targetId, bool targetIsTrack, string param, IReadOnlyList<KeyframeSpec> keys) => Run(() => AddKeyframesCore(timeline, targetId, targetIsTrack, param, keys));

    /// <inheritdoc />
    public PrimitiveResult AddTransition(EditTimeline timeline, string afterItemId, JsonObject transition, long framesBefore, long framesAfter) => Run(() => AddTransitionCore(timeline, afterItemId, transition, framesBefore, framesAfter));

    private static PrimitiveResult Run(Func<TimelineEdit> primitive)
    {
        try
        {
            return PrimitiveResult.Of(primitive());
        }
        catch (TimelinePrimitiveException refusal)
        {
            return PrimitiveResult.Refused(new PrimitiveRefusal(refusal.Reason, refusal.Message, refusal.Op));
        }
        catch (OverflowException e)
        {
            return PrimitiveResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Overflow, $"a frame computation overflowed: {e.Message}", "primitive"));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or InvalidCastException or NullReferenceException or ArgumentException)
        {
            // A malformed document or argument (a field of the wrong JSON kind): a refusal the fold can report, never a throw.
            return PrimitiveResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.InvalidItem, $"malformed input: {e.Message}", "primitive"));
        }
        catch (Exception e)
        {
            return PrimitiveResult.Refused(new PrimitiveRefusal(PrimitiveRefusalReason.Internal, $"unexpected failure: {e.GetType().Name}", "primitive"));
        }
    }

    private static TimelineEdit RippleRemoveCore(EditTimeline timeline, string itemId)
    {
        JsonObject before = ToNode(timeline);
        JsonObject after = WithSeatedTransitions(before, itemId, "extract", work => ApplyExtract(work, itemId));
        AssertTransitionsFlushAfter(before, after, "extract");
        return new TimelineEdit(FromNode(after), [new JsonObject { ["type"] = "extract", ["itemId"] = itemId }]);
    }

    private static TimelineEdit InsertClipCore(EditTimeline timeline, string trackId, JsonObject item)
    {
        JsonObject before = ToNode(timeline);
        JsonObject newItem = (JsonObject)item.DeepClone();
        JsonObject host = RequireTrack(before, trackId, "insert");
        AssertItemShape(newItem, "insert.item", "insert");
        AssertItemFitsTrack(newItem, host, "insert");
        RequireFreshItemId(before, Str(newItem, "id")!, "insert");
        int index = CanonicalIndex(Items(host), Frame(newItem, "recordIn"));
        JsonObject after = WithSeatedTransitions(before, Str(newItem, "id") ?? "", "insert", work => ApplyInsert(work, trackId, newItem));
        AssertTransitionsFlushAfter(before, after, "insert");
        return new TimelineEdit(FromNode(after), [new JsonObject { ["type"] = "insert", ["trackId"] = trackId, ["index"] = index, ["item"] = newItem.DeepClone() }]);
    }

    private static TimelineEdit SetPropertyCore(EditTimeline timeline, string itemId, string key, JsonNode? value)
    {
        JsonObject doc = ToNode(timeline);
        (JsonObject _, JsonArray _, int _, JsonObject item) = RequireItem(doc, itemId, "setProperty");
        string type = Str(item, "type") ?? "";

        if (!Allowlist.TryGetValue(type, out string[]? allowed) || !allowed.Contains(key))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.PropertyNotSettable, $"key '{key}' is not settable on a {type} (allowed: {string.Join(", ", allowed ?? [])})", "setProperty");
        }

        if (!(type == "titleClip" && BandTitleEdit.TryApply(item, key, value)))
        {
            if (!SettableKeys.TryGetValue(key, out (string[] Kinds, string Shape) rule) || !rule.Kinds.Contains(type))
            {
                throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnsupportedProperty, $"key '{key}' is settable on a {type}, but this primitive does not model its value rules", "setProperty");
            }

            if (value is null)
            {
                if (key == "name")
                {
                    throw new TimelinePrimitiveException(PrimitiveRefusalReason.RequiredPropertyCleared, $"key '{key}' is required by the document invariants and cannot be cleared; set a value instead of undefined", "setProperty");
                }

                item.Remove(key);
            }
            else
            {
                bool ok = rule.Shape switch
                {
                    "string" => value is JsonValue sv && sv.TryGetValue(out string? _),
                    "audioWord" => value is JsonValue av && av.TryGetValue(out string? word) && AudioWords.Contains(word),
                    "bool" => value is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                    _ => value is JsonValue nv && nv.GetValueKind() == JsonValueKind.Number && double.IsFinite(Dbl(nv)),
                };
                if (!ok)
                {
                    throw new TimelinePrimitiveException(PrimitiveRefusalReason.PropertyValueInvalid, $"setProperty value for '{key}' must be a {rule.Shape}, found {value.ToJsonString()}", "setProperty");
                }

                item[key] = value.DeepClone();
            }
        }

        JsonObject op = new() { ["type"] = "setProperty", ["itemId"] = itemId, ["key"] = key };
        if (value is not null) op["value"] = value.DeepClone();
        AssertTransitionsFlushAfter(ToNode(timeline), doc, "setProperty");
        return new TimelineEdit(FromNode(doc), [op]);
    }

    private static TimelineEdit AddKeyframesCore(EditTimeline timeline, string targetId, bool targetIsTrack, string param, IReadOnlyList<KeyframeSpec> keys)
    {
        JsonObject doc = ToNode(timeline);
        List<JsonObject> ops = [];
        foreach (KeyframeSpec spec in keys)
        {
            ApplySetKeyframe(doc, targetId, targetIsTrack, param, spec);
            JsonObject target = targetIsTrack ? new JsonObject { ["trackId"] = targetId } : new JsonObject { ["itemId"] = targetId };
            ops.Add(new JsonObject
            {
                ["type"] = "setKeyframe",
                ["target"] = target,
                ["param"] = param,
                ["frame"] = spec.Frame,
                ["value"] = spec.Value,
                ["interp"] = spec.Interp,
            });
        }

        return new TimelineEdit(FromNode(doc), ops);
    }

    private static TimelineEdit AddTransitionCore(EditTimeline timeline, string afterItemId, JsonObject transition, long framesBefore, long framesAfter)
    {
        JsonObject doc = ToNode(timeline);
        JsonObject before = (JsonObject)doc.DeepClone();
        ApplyAddTransition(doc, afterItemId, transition, framesBefore, framesAfter);
        AssertTransitionsFlushAfter(before, doc, "addTransition");
        JsonObject op = new()
        {
            ["type"] = "addTransition",
            ["afterItemId"] = afterItemId,
            ["transition"] = transition.DeepClone(),
            ["framesBefore"] = framesBefore,
            ["framesAfter"] = framesAfter,
        };
        return new TimelineEdit(FromNode(doc), [op]);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // extract / insert
    // ─────────────────────────────────────────────────────────────────────────

    private static void ApplyExtract(JsonObject doc, string itemId)
    {
        (JsonObject _, JsonArray items, int index, JsonObject item) = RequireItem(doc, itemId, "extract");
        long duration = checked(Frame(item, "recordOut") - Frame(item, "recordIn"));
        JsonObject? following = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        bool adjacent = following is not null && Frame(following, "recordIn") == Frame(item, "recordOut");

        items.RemoveAt(index);
        if (adjacent) ShiftRange(items, index, -duration);
    }

    private static void ApplyInsert(JsonObject doc, string trackId, JsonObject item)
    {
        JsonObject track = RequireTrack(doc, trackId, "insert");
        AssertItemFitsTrack(item, track, "insert");
        RequireFreshItemId(doc, Str(item, "id")!, "insert");

        JsonArray items = Items(track);
        int canonical = CanonicalIndex(items, Frame(item, "recordIn"));
        JsonObject? previous = canonical > 0 ? items[canonical - 1]!.AsObject() : null;
        if (previous is not null && Frame(previous, "recordOut") > Frame(item, "recordIn"))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.OverlapsPreceding, $"the item would overlap the preceding item, which ends at {Frame(previous, "recordOut")}", "insert");
        }

        JsonObject? following = canonical < items.Count ? items[canonical]!.AsObject() : null;
        long duration = checked(Frame(item, "recordOut") - Frame(item, "recordIn"));
        long ripple = following is null ? 0 : Math.Max(0, checked(Frame(item, "recordOut") - Frame(following, "recordIn")));
        if (ripple != 0 && ripple != duration)
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.PartialOverlapFollowing,
                $"the item partially overlaps the following item (it runs {ripple} frame(s) past its start of {Frame(following!, "recordIn")}); insert it flush at that start or into a gap",
                "insert");
        }

        items.Insert(canonical, item.DeepClone());
        if (ripple != 0) ShiftRange(items, canonical + 1, ripple);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // keyframes
    // ─────────────────────────────────────────────────────────────────────────

    private static void ApplySetKeyframe(JsonObject doc, string targetId, bool targetIsTrack, string param, KeyframeSpec spec)
    {
        const string op = "setKeyframe";
        if (spec.Frame < 0) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidKeyframe, $"frame must be a non-negative integer, found {spec.Frame}", op);
        if (!KeyframeRanges.TryGetValue(param, out (double Min, double Max, bool ExclusiveMin, double Identity) range))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnknownChannel, $"'{param}' is not a keyframed channel", op);
        }

        bool inRange = double.IsFinite(spec.Value) && (range.ExclusiveMin ? spec.Value > range.Min : spec.Value >= range.Min) && spec.Value <= range.Max;
        if (!inRange) throw new TimelinePrimitiveException(PrimitiveRefusalReason.ValueOutOfRange, $"value {spec.Value} is outside the '{param}' range", op);
        if (!InterpKinds.Contains(spec.Interp)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnknownInterpolation, $"interp must be one of {string.Join(", ", InterpKinds)}", op);

        JsonObject holder;
        if (targetIsTrack)
        {
            if (param != "gainDb") throw new TimelinePrimitiveException(PrimitiveRefusalReason.ChannelNotOnTarget, $"a track carries only the 'gainDb' channel, not '{param}'", op);
            holder = RequireTrack(doc, targetId, op);
        }
        else
        {
            (JsonObject _, JsonArray _, int _, JsonObject item) = RequireItem(doc, targetId, op);
            string type = Str(item, "type") ?? "";
            if (type != "mediaClip") throw new TimelinePrimitiveException(PrimitiveRefusalReason.NotAMediaClip, $"only a mediaClip carries keyframed channels; '{targetId}' is a {type}", op);
            if (param == "gainDb")
            {
                holder = item;
            }
            else
            {
                if (item["transform"] is not JsonObject)
                {
                    item["transform"] = new JsonObject();
                }

                holder = item["transform"]!.AsObject();
            }
        }

        JsonObject key = new() { ["frame"] = spec.Frame, ["value"] = spec.Value, ["interp"] = spec.Interp };
        JsonNode? slot = holder[param];
        JsonArray? keys = (slot as JsonObject)?["keys"] as JsonArray;
        if (keys is null)
        {
            if (slot is not null && slot is not JsonObject)
            {
                throw new TimelinePrimitiveException(PrimitiveRefusalReason.ChannelNotKeyframed, $"'{param}' holds something that is not a keyframed value", op);
            }

            JsonObject existing = slot is JsonObject o ? (JsonObject)o.DeepClone() : [];
            double staticValue = existing["value"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? Dbl(v) : range.Identity;
            existing["value"] = staticValue;
            existing["keys"] = new JsonArray(key);
            holder[param] = existing;
            return;
        }

        int at = -1;
        for (int i = 0; i < keys.Count; i++)
        {
            if (Frame(keys[i]!.AsObject(), "frame") == spec.Frame) at = i;
        }

        if (keys.Count >= MaxKeyframes && at < 0) throw new TimelinePrimitiveException(PrimitiveRefusalReason.TooManyKeyframes, $"a channel carries at most {MaxKeyframes} keyframes", op);
        if (at >= 0)
        {
            keys[at] = key;
            return;
        }

        int index = 0;
        while (index < keys.Count && Frame(keys[index]!.AsObject(), "frame") < spec.Frame) index++;
        keys.Insert(index, key);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // transition
    // ─────────────────────────────────────────────────────────────────────────

    private static void ApplyAddTransition(JsonObject doc, string afterItemId, JsonObject transition, long framesBefore, long framesAfter)
    {
        const string op = "addTransition";
        (JsonObject _, JsonArray items, int index, JsonObject outgoing) = RequireItem(doc, afterItemId, op);
        string outType = Str(outgoing, "type") ?? "";
        if (outType != "mediaClip") throw new TimelinePrimitiveException(PrimitiveRefusalReason.NotAMediaClip, $"a transition joins two media clips; '{afterItemId}' is a {outType}", op);

        JsonObject? incoming = index + 1 < items.Count ? items[index + 1]!.AsObject() : null;
        if (incoming is null || Str(incoming, "type") != "mediaClip") throw new TimelinePrimitiveException(PrimitiveRefusalReason.NotFollowedByMediaClip, $"'{afterItemId}' is not followed by a media clip", op);
        if (Frame(incoming, "recordIn") != Frame(outgoing, "recordOut"))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.NotAdjacent, $"the two clips are not adjacent (gap or transition between {Frame(outgoing, "recordOut")} and {Frame(incoming, "recordIn")})", op);
        }

        if (framesBefore < 0 || framesAfter < 0 || checked(framesBefore + framesAfter) < 1)
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidTransitionFrames, "framesBefore and framesAfter must be non-negative integers summing to at least 1", op);
        }

        long outDuration = Frame(outgoing, "recordOut") - Frame(outgoing, "recordIn");
        long inDuration = Frame(incoming, "recordOut") - Frame(incoming, "recordIn");
        if (framesBefore >= outDuration) throw new TimelinePrimitiveException(PrimitiveRefusalReason.ConsumesClip, $"framesBefore {framesBefore} would consume the whole outgoing clip ({outDuration} frames)", op);
        if (framesAfter >= inDuration) throw new TimelinePrimitiveException(PrimitiveRefusalReason.ConsumesClip, $"framesAfter {framesAfter} would consume the whole incoming clip ({inDuration} frames)", op);

        string? id = Str(transition, "id");
        if (string.IsNullOrEmpty(id)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidTransition, "transition must carry a non-empty id", op);
        if (transition["name"] is not JsonValue nameValue || !nameValue.TryGetValue(out string? _)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidTransition, "transition.name must be a string", op);
        string? transitionType = Str(transition, "transitionType");
        if (transitionType is null || !TransitionTypes.Contains(transitionType)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidTransition, $"transitionType '{transitionType}' is not in the catalogue", op);
        if (transition.ContainsKey("easing") && !(transition["easing"] is JsonValue ev && ev.TryGetValue(out string? e) && InterpKinds.Contains(e)))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidTransition, $"easing '{transition["easing"]?.ToJsonString() ?? "null"}' is not an interpolation kind", op);
        }

        RequireFreshItemId(doc, id, op);

        double rate = incoming["playbackRate"] is JsonValue pr && pr.GetValueKind() == JsonValueKind.Number && Dbl(pr) > 0 ? Dbl(pr) : 1;
        bool hadSourceIn = incoming["sourceIn"] is JsonValue si && si.GetValueKind() == JsonValueKind.Number;
        long incomingSourceIn = hadSourceIn ? Lng(incoming["sourceIn"]!) : 0;
        bool reversed = incoming["reverse"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.True;
        long handleNeeded = RoundHalfUp(framesBefore * rate);
        if (!reversed && incomingSourceIn < handleNeeded)
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.InsufficientHandles, $"insufficient_handles: the incoming clip has {incomingSourceIn} source frames before its start, the transition needs {handleNeeded}", op);
        }

        long cut = Frame(outgoing, "recordOut");
        outgoing["recordOut"] = checked(cut - framesBefore);
        incoming["recordIn"] = checked(cut + framesAfter);
        long advance = RoundHalfUp(framesAfter * rate);
        if (!reversed && advance != 0) incoming["sourceIn"] = checked(incomingSourceIn + advance);

        JsonObject placed = (JsonObject)transition.DeepClone();
        placed["type"] = "transition";
        placed["recordIn"] = checked(cut - framesBefore);
        placed["recordOut"] = checked(cut + framesAfter);
        items.Insert(index + 1, placed);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // transition seating (engine D7)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs <paramref name="edit"/> on a clone; when it leaves a transition off its cut, the transition is lifted first and the
    /// edit re-run, exactly as <c>apply()</c> does.
    /// </summary>
    private static JsonObject WithSeatedTransitions(JsonObject doc, string subject, string op, Action<JsonObject> edit)
    {
        JsonObject result = (JsonObject)doc.DeepClone();
        edit(result);
        List<string> pending = UnseatedBy(doc, result, subject);
        JsonObject without = (JsonObject)doc.DeepClone();
        while (pending.Count > 0)
        {
            foreach (string id in pending)
            {
                (JsonObject _, JsonArray items, int index, JsonObject _) = RequireItem(without, id, op);
                items.RemoveAt(index);
            }

            result = (JsonObject)without.DeepClone();
            edit(result);
            pending = UnseatedBy(doc, result, subject);
        }

        return result;
    }

    private static Dictionary<string, bool> Seats(JsonObject doc)
    {
        Dictionary<string, bool> seats = new(StringComparer.Ordinal);
        foreach (JsonNode? track in doc["tracks"]!.AsArray())
        {
            JsonArray items = Items(track!.AsObject());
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

    private static List<string> UnseatedBy(JsonObject before, JsonObject after, string subject)
    {
        Dictionary<string, bool> was = Seats(before);
        if (was.Count == 0) return [];
        Dictionary<string, bool> now = Seats(after);
        return was.Where(w => w.Key != subject && w.Value && now.TryGetValue(w.Key, out bool next) && !next).Select(w => w.Key).ToList();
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
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.TransitionOffCut, $"transition '{id}' would no longer sit exactly at the boundary between its neighbours", op);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static JsonObject ToNode(EditTimeline timeline) => JsonNode.Parse(JsonSerializer.Serialize(timeline, EditTimelineJson.Options))!.AsObject();

    private static EditTimeline FromNode(JsonObject doc) => JsonSerializer.Deserialize<EditTimeline>(doc.ToJsonString(), EditTimelineJson.BodyOptions)!;

    private static JsonArray Items(JsonObject track) => track["items"]!.AsArray();

    private static string? Str(JsonObject obj, string key) => obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static long Frame(JsonObject obj, string key) => Lng(obj[key]!);

    // JsonValue.GetValue<T> only converts to the CLR type a value was created with, so numbers are read through their JSON text.
    private static double Dbl(JsonNode node) => double.Parse(node.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static long Lng(JsonNode node)
    {
        string text = node.ToJsonString();
        return long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long whole)
            ? whole
            : checked((long)double.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>JS <c>Math.round</c>: halves go up.</summary>
    private static long RoundHalfUp(double value) => checked((long)Math.Floor(value + 0.5));

    private static int CanonicalIndex(JsonArray items, long recordIn)
    {
        int index = 0;
        while (index < items.Count && Frame(items[index]!.AsObject(), "recordIn") < recordIn) index++;
        return index;
    }

    private static JsonObject RequireTrack(JsonObject doc, string trackId, string op)
    {
        JsonObject? track = doc["tracks"]!.AsArray().Select(t => t!.AsObject()).FirstOrDefault(t => Str(t, "id") == trackId);
        if (track is null) throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnknownTrack, $"unknown track id '{trackId}'", op);
        if (track["locked"] is JsonValue l && l.GetValueKind() == JsonValueKind.True) throw new TimelinePrimitiveException(PrimitiveRefusalReason.TrackLocked, $"track '{trackId}' is locked", op);
        return track;
    }

    private static (JsonObject Track, JsonArray Items, int Index, JsonObject Item) RequireItem(JsonObject doc, string itemId, string op)
    {
        foreach (JsonNode? node in doc["tracks"]!.AsArray())
        {
            JsonObject track = node!.AsObject();
            JsonArray items = Items(track);
            for (int i = 0; i < items.Count; i++)
            {
                if (Str(items[i]!.AsObject(), "id") != itemId) continue;
                if (track["locked"] is JsonValue l && l.GetValueKind() == JsonValueKind.True) throw new TimelinePrimitiveException(PrimitiveRefusalReason.TrackLocked, $"track '{Str(track, "id")}' is locked", op);
                return (track, items, i, items[i]!.AsObject());
            }
        }

        throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnknownItem, $"unknown item id '{itemId}'", op);
    }

    private static void RequireFreshItemId(JsonObject doc, string itemId, string op)
    {
        IEnumerable<JsonNode?> tracks = doc["tracks"]!.AsArray().AsEnumerable();
        if (doc["sequences"] is JsonArray sequences)
        {
            tracks = tracks.Concat(sequences.SelectMany(s => s!["tracks"]!.AsArray()));
        }

        if (tracks.Any(t => Items(t!.AsObject()).Any(i => Str(i!.AsObject(), "id") == itemId)))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.ItemIdInUse, $"item id '{itemId}' is already in use", op);
        }
    }

    private static void AssertItemShape(JsonObject item, string path, string op)
    {
        if (string.IsNullOrEmpty(Str(item, "id"))) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.id must be a non-empty string", op);
        if (Str(item, "name") is null) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.name must be a string", op);
        if (!IsInteger(item["recordIn"]) || !IsInteger(item["recordOut"])) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path} must use integer frames", op);
        long recordIn = Frame(item, "recordIn");
        long recordOut = Frame(item, "recordOut");
        if (recordIn < 0) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.recordIn must be >= 0, found {recordIn}", op);
        if (recordIn >= recordOut) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.recordOut ({recordOut}) must be greater than recordIn ({recordIn})", op);
        if (item["sourceIn"] is { } sourceIn && !(IsInteger(sourceIn) && Lng(sourceIn) >= 0))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.sourceIn must be a non-negative integer, found {sourceIn.ToJsonString()}", op);
        }

        string type = Str(item, "type") ?? "";
        if (!Allowlist.ContainsKey(type)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.type '{type}' is not an item kind", op);

        static TimelinePrimitiveException Bad(string message, string op) => new(PrimitiveRefusalReason.InvalidItem, message, op);
        static bool Present(JsonNode? n) => n is not null && n.GetValueKind() != JsonValueKind.Null;

        if (type == "compoundClip" && string.IsNullOrEmpty(Str(item, "sequenceId"))) throw Bad($"{path}.sequenceId must be a non-empty string", op);
        if (type == "compoundClip")
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnsupportedItem, $"{path} is a compound clip, whose sequence rules this primitive does not model", op);
        }
        if (type == "titleClip") AssertTransformChannels(item["transform"], path, op);
        if ((type is "caption" or "titleClip") && Present(item["position"]) && !TextPositions.Contains(Str(item, "position") ?? "")) throw Bad($"{path}.position is not on the text-position pad", op);
        if (type == "caption" && Present(item["look"]) && !CaptionLooks.Contains(Str(item, "look") ?? "")) throw Bad($"{path}.look is not in the caption-look catalogue", op);

        if (type == "mediaClip")
        {
            if (item["assetRef"] is not JsonObject) throw Bad($"{path}.assetRef is required on a mediaClip", op);
            if (Present(item["channelMap"]) && !ChannelMaps.Contains(Str(item, "channelMap") ?? "")) throw Bad($"{path}.channelMap is not in the channel-map catalogue", op);
            if (Present(item["blendMode"]) && !BlendModes.Contains(Str(item, "blendMode") ?? "")) throw Bad($"{path}.blendMode is not in the blend-mode catalogue", op);
            if (Present(item["linkId"]) && !LinkIdPattern.IsMatch(Str(item, "linkId") ?? "")) throw Bad($"{path}.linkId must be 1-64 letters, digits, '-' or '_'", op);
            if (Present(item["inputProfile"]) && !CameraProfiles.Contains(Str(item, "inputProfile") ?? "")) throw Bad($"{path}.inputProfile is not in the camera-profile catalogue", op);
            if (Present(item["sourceRotation"]) && !(item["sourceRotation"] is JsonValue sr && sr.GetValueKind() == JsonValueKind.Number && Dbl(sr) is 0 or 90 or 180 or 270)) throw Bad($"{path}.sourceRotation must be 0, 90, 180 or 270", op);
            if (item["effects"] is JsonArray effects)
            {
                for (int i = 0; i < effects.Count; i++)
                {
                    if (effects[i] is JsonObject e && e["amount"] is JsonValue amount && amount.GetValueKind() == JsonValueKind.Number)
                    {
                        double max = Str(e, "type") == "blur" ? 2 : 1;
                        double a = Dbl(amount);
                        if (!(double.IsFinite(a) && a >= 0 && a <= max)) throw Bad($"{path}.effects[{i}].amount must be in [0, {max}]", op);
                    }
                }
            }

            // The segmentation/shape mask, region effects and the stabilise pairings are deep rules this port does not model.
            if (Present(item["mask"]) || Present(item["regionEffects"]))
            {
                throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnsupportedItem, $"{path} carries a mask or region effects, which this primitive does not model", op);
            }

            if (Present(item["playbackRate"]) && !(item["playbackRate"] is JsonValue pr && pr.GetValueKind() == JsonValueKind.Number && double.IsFinite(Dbl(pr)) && Dbl(pr) >= EditTimelineValidator.MinPlaybackRate && Dbl(pr) <= EditTimelineValidator.MaxPlaybackRate))
            {
                throw Bad($"{path}.playbackRate must be in [{EditTimelineValidator.MinPlaybackRate}, {EditTimelineValidator.MaxPlaybackRate}] (greater than zero)", op);
            }

            AssertMediaDepth(item, path, op);
        }

        if (type == "multicamClip")
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.UnsupportedItem, $"{path} is a multicam clip, whose angle and cut rules this primitive does not model", op);
        }
    }

    private static void AssertChannelValue(JsonNode? channel, string path, string op)
    {
        if (channel is JsonObject o && o.ContainsKey("value") && o["value"] is null)
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.value must be a number or absent, not null", op);
        }
    }

    private static void AssertTransformChannels(JsonNode? transform, string path, string op)
    {
        if (transform is not JsonObject t) return;
        foreach (string param in TransformParams) AssertChannelValue(t[param], $"{path}.transform.{param}", op);
        foreach (string param in new[] { "scale", "scaleY" })
        {
            if (t[param] is not JsonObject channel) continue;
            static bool BadScale(JsonNode? v) => !(v is JsonValue n && n.GetValueKind() == JsonValueKind.Number && double.IsFinite(Dbl(n)) && Dbl(n) > 0 && Dbl(n) <= 8);
            if (channel["value"] is { } value && value.GetValueKind() != JsonValueKind.Null && !(value is JsonValue z && z.GetValueKind() == JsonValueKind.Number && Dbl(z) == 0) && BadScale(value))
            {
                throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.transform.{param}.value must be a finite number in (0, 8]", op);
            }

            if (channel["keys"] is JsonArray keys)
            {
                for (int i = 0; i < keys.Count; i++)
                {
                    if (keys[i] is JsonObject key && BadScale(key["value"]))
                    {
                        throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.transform.{param}.keys[{i}].value must be a finite number in (0, 8]", op);
                    }
                }
            }
        }
    }

    private static void AssertMediaDepth(JsonObject clip, string path, string op)
    {
        long duration = Frame(clip, "recordOut") - Frame(clip, "recordIn");
        static bool Fade(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Math.Floor(Dbl(v)) == Dbl(v) && Dbl(v) >= 0;
        JsonNode? fadeIn = clip["fadeInFrames"];
        JsonNode? fadeOut = clip["fadeOutFrames"];
        bool hasFadeIn = clip.ContainsKey("fadeInFrames");
        bool hasFadeOut = clip.ContainsKey("fadeOutFrames");
        if (hasFadeIn && !Fade(fadeIn)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeInFrames must be a non-negative integer", op);
        if (hasFadeOut && !Fade(fadeOut)) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeOutFrames must be a non-negative integer", op);
        long fades = checked((fadeIn is null ? 0 : Lng(fadeIn)) + (fadeOut is null ? 0 : Lng(fadeOut)));
        if (fades > duration) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.fadeInFrames: the fades ({fades} frames) are longer than the clip ({duration} frames)", op);
        bool reverse = clip["reverse"] is JsonValue r && r.GetValueKind() == JsonValueKind.True;
        bool hold = clip["hold"] is JsonValue h && h.GetValueKind() == JsonValueKind.True;
        if (reverse && hold) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.reverse: a clip cannot be both reversed and held", op);
        if (reverse && duration > 1800) throw new TimelinePrimitiveException(PrimitiveRefusalReason.InvalidItem, $"{path}.reverse: a reversed clip may span at most 1800 frames, found {duration}", op);
        AssertChannelValue(clip["gainDb"], $"{path}.gainDb", op);
        AssertTransformChannels(clip["transform"], path, op);
    }
    private static bool IsInteger(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        double d = Dbl(v);
        return double.IsFinite(d) && Math.Floor(d) == d;
    }

    private static void AssertItemFitsTrack(JsonObject item, JsonObject track, string op)
    {
        if (Str(track, "kind") != "audio") return;
        string type = Str(item, "type") ?? "";
        if (PictureOnlyItemTypes.Contains(type))
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.PictureOnlyOnAudioTrack, $"item '{Str(item, "id")}': a {type} is picture only and cannot sit on an audio track", op);
        }

        if (type == "mediaClip" && Str(item, "blendMode") is { } blend && blend != "normal")
        {
            throw new TimelinePrimitiveException(PrimitiveRefusalReason.BlendModeOnAudioTrack, $"item '{Str(item, "id")}'.blendMode '{blend}' is only allowed on a clip on a video track", op);
        }
    }

    private static void ShiftRange(JsonArray items, int from, long delta)
    {
        for (int i = from; i < items.Count; i++) ShiftItem(items[i]!.AsObject(), delta);
    }

    /// <summary>Translates one item, span and content (keys are timeline-absolute), exactly as <c>shiftItem</c> does in apply.ts.</summary>
    internal static void ShiftItem(JsonObject item, long delta)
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
            foreach (JsonNode? plate in plates)
            {
                if (plate is JsonObject p) ShiftChannelKeys(p["quad"], delta);
            }
        }

        if (kind == "multicamClip" && item["cuts"] is JsonArray cuts)
        {
            foreach (JsonNode? cut in cuts)
            {
                if (cut is JsonObject c && c["atFrame"] is not null) c["atFrame"] = checked(Frame(c, "atFrame") + delta);
            }
        }
    }

    private static void ShiftChannelKeys(JsonNode? channel, long delta)
    {
        if (channel is not JsonObject obj || obj["keys"] is not JsonArray keys) return;
        foreach (JsonNode? key in keys)
        {
            if (key is JsonObject k && k["frame"] is JsonValue f && f.GetValueKind() == JsonValueKind.Number) k["frame"] = checked(Frame(k, "frame") + delta);
        }
    }
}
