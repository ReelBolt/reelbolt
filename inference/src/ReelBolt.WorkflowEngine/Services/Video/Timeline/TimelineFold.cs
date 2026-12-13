using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The batch-level fold (docs/design/shared-project-engine.md "The run timeline is fold(compile, live batches)"): replays the
/// batches in dispatch order onto the base document, one compile function per action kind (the <c>TimelineFold.*.cs</c>
/// files, one per family, so parity slices extend them without colliding). Pure and deterministic. Every number comes from
/// <see cref="ITimelineAnchors"/> (the artifact) or a table in code. A kind with no compile function drops with
/// <see cref="TimelineDropReason.PartMissing"/>; an id the artifact does not know drops with
/// <see cref="TimelineDropReason.AnchorCutAway"/>; an item that is gone, <see cref="TimelineDropReason.TargetGone"/>; an
/// edit the primitives refuse, <see cref="TimelineDropReason.SettingRejected"/>; a place that is taken,
/// <see cref="TimelineDropReason.Overlap"/>. Every item it creates has the action's content key as its id
/// (<see cref="ItemIdOf"/>), stable across refolds.
/// </summary>
public sealed partial class TimelineFold(ITimelinePrimitives primitives, ITimelineAnchors anchors) : IAnchoredTimelineFold
{
    /// <summary>Folds with the run's own anchors (the same fold, bound to <paramref name="runAnchors"/> for this call).</summary>
    public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches, ITimelineAnchors runAnchors) =>
        new TimelineFold(primitives, runAnchors).Fold(baseDocument, batches);

    /// <summary>The cut: video clips of the kept spans.</summary>
    public const string VideoTrack = "V1";

    /// <summary>The cut's own sound, linked to the video clips.</summary>
    public const string DialogTrack = "A1";

    /// <summary>What a compile function answers: the new document, or a closed drop reason.</summary>
    private readonly record struct Step(EditTimeline? Document, TimelineDropReason? Drop)
    {
        public static Step Ok(EditTimeline document) => new(document, null);

        public static Step Fail(TimelineDropReason reason) => new(null, reason);
    }

    private delegate Step Compiler(EditTimeline document, TimelineAction action, string key);

    private IReadOnlyDictionary<TimelineActionKind, Compiler> Compilers() => new Dictionary<TimelineActionKind, Compiler>
    {
        [TimelineActionKind.KeepSpans] = CompileKeepSpans,
        [TimelineActionKind.PlaceGeneratedClip] = CompilePlaceGeneratedClip,
        [TimelineActionKind.RemoveSpan] = CompileRemoveItem,
        [TimelineActionKind.AddRamp] = CompileAddRamp,
        [TimelineActionKind.PlaceMusic] = CompilePlaceMusic,
        [TimelineActionKind.PlaceSound] = CompilePlaceSound,
        [TimelineActionKind.PlaceVoiceLine] = CompilePlaceVoiceLine,
        [TimelineActionKind.AddTitle] = CompileAddTitle,
        [TimelineActionKind.AddGraphicAsset] = CompileAddGraphicAsset,
        [TimelineActionKind.PinScreen] = CompilePinScreen,
        [TimelineActionKind.PlaceOverlay] = CompilePlaceOverlay,
        [TimelineActionKind.SetLook] = CompileSetLook,
        [TimelineActionKind.AddMove] = CompileAddMove,
        [TimelineActionKind.FollowSubject] = CompileFollowSubject,
        [TimelineActionKind.ApplyReframe] = CompileApplyReframe,
        [TimelineActionKind.AddFlash] = CompileAddFlash,
        [TimelineActionKind.ApplyRegionEffect] = CompileApplyRegionEffect,
        [TimelineActionKind.ReviseItem] = CompileReviseItem,
        [TimelineActionKind.RemoveItem] = CompileRemoveItem,
        [TimelineActionKind.SetProgramLoudness] = CompileSetProgramLoudness,
        [TimelineActionKind.SetVoiceoverMix] = CompileSetVoiceoverMix,
        [TimelineActionKind.SetDialogueMutes] = CompileSetDialogueMutes,
        [TimelineActionKind.SetSeam] = CompileSetSeam,
        [TimelineActionKind.WriteScene] = CompileWriteScene,
        [TimelineActionKind.DirectScene] = CompileDirectScene,
        [TimelineActionKind.PlaceSceneVoice] = CompilePlaceSceneVoice,
        [TimelineActionKind.PlaceFilm] = CompilePlaceFilm,
        [TimelineActionKind.WithholdPicture] = CompileWithholdPicture,
        [TimelineActionKind.SetProgramFades] = CompileSetProgramFades,
        [TimelineActionKind.SetProgramAudioLayout] = CompileSetProgramAudioLayout
    };

    public TimelineFoldResult Fold(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches)
    {
        try
        {
            return FoldCore(baseDocument, batches);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Last line of defence: a typed refusal the writer reports, never a throw into a commit.
            return new TimelineFoldResult(baseDocument, [], [], TimelineRefusalReason.ValidatorRefused);
        }
    }

    private TimelineFoldResult FoldCore(EditTimeline baseDocument, IReadOnlyList<TimelineBatch> batches)
    {
        EditTimeline document = baseDocument;
        List<string> applied = [];
        List<TimelineActionDrop> dropped = [];
        IReadOnlyDictionary<TimelineActionKind, Compiler> compilers = Compilers();

        foreach (TimelineBatch batch in batches.OrderBy(b => b.Sequence))
        {
            IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(batch.Actions, TimelineItemKeys.SaltFor(batch));
            for (int i = 0; i < batch.Actions.Count; i++)
            {
                TimelineAction action = batch.Actions[i];
                string key = keys[i];
                if (!compilers.TryGetValue(action.Kind, out Compiler? compile))
                {
                    dropped.Add(new TimelineActionDrop(key, TimelineDropReason.PartMissing));
                    continue;
                }

                Step step;
                try
                {
                    step = compile(document, action, key);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One action that cannot compile is one typed drop, never a refused batch.
                    step = Step.Fail(TimelineDropReason.SettingRejected);
                }

                if (step.Document is { } next)
                {
                    document = next;
                    applied.Add(key);
                }
                else
                {
                    dropped.Add(new TimelineActionDrop(key, step.Drop ?? TimelineDropReason.PartMissing));
                }
            }
        }

        return new TimelineFoldResult(document, applied, dropped);
    }

    /// <summary>The document item id of a content key; see <see cref="TimelineItemIds"/> (kept here for the engine's callers).</summary>
    public static Guid ItemIdOf(string key, int companion = 0) => TimelineItemIds.ItemIdOf(key, companion);

    /// <summary>The content key an item id carries; see <see cref="TimelineItemIds"/>.</summary>
    public static string KeyOf(Guid itemId) => TimelineItemIds.KeyOf(itemId);

    private static Guid TrackIdOf(string name) => new(MD5.HashData(Encoding.UTF8.GetBytes("track:" + name)));

    private static double Fps(EditTimeline d) => d.Settings.Rate.Num / (double)d.Settings.Rate.Den;

    private static long Frames(EditTimeline d, double seconds) => (long)Math.Round(seconds * Fps(d), MidpointRounding.AwayFromZero);

    private static Track? Find(EditTimeline d, string name) => d.Tracks.FirstOrDefault(t => t.Id == TrackIdOf(name));

    private static long End(Track? t) => t is null || t.Items.Count == 0 ? 0 : t.Items.Max(i => i.RecordOut);

    private static long ProgramEnd(EditTimeline d) => End(Find(d, VideoTrack));

    private static (EditTimeline Document, Track Track) EnsureTrack(EditTimeline d, string name, TrackKind kind)
    {
        if (Find(d, name) is { } found) return (d, found);
        Track track = new(TrackIdOf(name), kind, name, null, 40, false, true, false, false, null, []);
        return (d with { Tracks = [.. d.Tracks, track] }, track);
    }

    private static EditTimeline WithItems(EditTimeline d, Track track, IEnumerable<Item> items) =>
        d with { Tracks = [.. d.Tracks.Select(t => t.Id == track.Id ? t with { Items = [.. items.OrderBy(i => i.RecordIn)] } : t)] };

    /// <summary>Places an item on the first track of the family (<c>name</c>, <c>name 2</c>, ...) that has room; null when none has.</summary>
    private static EditTimeline? PlaceFree(EditTimeline d, string name, TrackKind kind, Item item)
    {
        for (int n = 1; n <= 8; n++)
        {
            (EditTimeline withTrack, Track track) = EnsureTrack(d, n == 1 ? name : $"{name} {n}", kind);
            if (track.Items.Any(i => i.RecordIn < item.RecordOut && item.RecordIn < i.RecordOut)) continue;
            return WithItems(withTrack, track, [.. track.Items, item]);
        }

        return null;
    }

    private static EditTimeline UpdateItem(EditTimeline d, Guid id, Func<Item, Item> change) =>
        d with
        {
            Tracks = [.. d.Tracks.Select(t => t.Items.Any(i => i.Id == id)
                ? t with { Items = [.. t.Items.Select(i => i.Id == id ? change(i) : i)] }
                : t)]
        };

    /// <summary>Program frames of an anchor: program-domain seconds as they are; source-domain seconds through the cut's clips.</summary>
    private (long Start, long End)? ProgramRange(EditTimeline d, AnchorSpan span)
    {
        if (span.Domain == AnchorDomain.Program)
        {
            long start = Frames(d, span.StartSec);
            return (start, Math.Max(start + 1, Frames(d, span.EndSec)));
        }

        AnchorAsset? source = anchors.SourceAsset(span.SourceIndex);
        if (source is null || Find(d, VideoTrack) is not { } video) return null;

        long sf = Frames(d, span.StartSec);
        long ef = Math.Max(sf, Frames(d, span.EndSec));
        foreach (MediaClip clip in video.Items.OfType<MediaClip>().Where(c => c.AssetRef == source.Ref))
        {
            long srcOut = clip.SourceIn + (long)Math.Round((clip.RecordOut - clip.RecordIn) * clip.PlaybackRate);
            if (ef < clip.SourceIn || sf > srcOut) continue;
            long a = Math.Max(sf, clip.SourceIn);
            long b = Math.Min(ef, srcOut);
            long rs = clip.RecordIn + (long)Math.Round((a - clip.SourceIn) / clip.PlaybackRate);
            long re = clip.RecordIn + (long)Math.Round((b - clip.SourceIn) / clip.PlaybackRate);
            return (rs, Math.Max(rs + 1, re));
        }

        return null;
    }

    /// <summary>Program range of the first id of <paramref name="ids"/> that resolves and survives the cut.</summary>
    private (long Start, long End)? RangeOfIds(EditTimeline d, IEnumerable<string> ids)
    {
        foreach (string id in ids)
        {
            if (anchors.Resolve(id) is { } span && ProgramRange(d, span) is { } range) return range;
        }

        return null;
    }

    /// <summary>The cut clip that holds a program frame.</summary>
    private static MediaClip? ClipAt(EditTimeline d, long frame) =>
        Find(d, VideoTrack)?.Items.OfType<MediaClip>().FirstOrDefault(c => c.RecordIn <= frame && frame < c.RecordOut);

    private static Item? FindItem(EditTimeline d, IReadOnlyList<string> ids)
    {
        foreach (string id in ids)
        {
            if (!Guid.TryParse(id, out Guid g)) continue;
            Item? item = d.Tracks.SelectMany(t => t.Items).FirstOrDefault(i => i.Id == g);
            if (item is not null) return item;
        }

        return null;
    }

    private static JsonObject ItemNode(Item item) =>
        (JsonObject)JsonSerializer.SerializeToNode<Item>(item, EditTimelineJson.Options)!;

    /// <summary>Sets read-only members of an item through its document JSON (the record's wire shape is the contract).</summary>
    private static Item Patch(Item item, Action<JsonObject> change)
    {
        JsonObject node = ItemNode(item);
        change(node);
        return JsonSerializer.Deserialize<Item>(node, EditTimelineJson.Options)!;
    }

    private static string Word(TimelineAction a, string key, string fallback = "") =>
        a.Words.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? Truncate(v, 64) : fallback;

    internal static readonly string[] StrengthWords = ["subtle", "normal", "strong"];

    /// <summary>
    /// True when every word the action carries for the named keys is in the closed set the compile tables know (a missing
    /// word is fine: the table's default applies). An unknown word drops that one action, so it can never get a batch refused.
    /// </summary>
    private static bool Known(TimelineAction a, params (string Key, string[] Allowed)[] sets) =>
        sets.All(set => !a.Words.TryGetValue(set.Key, out string? v) || string.IsNullOrWhiteSpace(v)
            || set.Allowed.Contains(v.Trim().ToLowerInvariant(), StringComparer.Ordinal));

    private static string Truncate(string value, int max)
    {
        string clean = CleanText(value);
        return clean.Length <= max ? clean : clean[..max];
    }

    /// <summary>
    /// Text the document accepts: control characters other than LF and TAB, and bidirectional controls, are removed
    /// (the validator refuses them), so agent text can never make a document that does not validate.
    /// </summary>
    internal static string CleanText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        StringBuilder sb = new(value.Length);
        foreach (char c in value)
        {
            bool control = char.IsControl(c) && c is not ('\n' or '\t');
            bool bidi = c is '\u061C' or '\u200E' or '\u200F' || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069');
            if (!control && !bidi) sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>An offered id as the document's id rule allows it ([A-Za-z0-9_-]{1,64}), or null when it does not fit.</summary>
    internal static string? SafeId(string? id) =>
        id is { Length: >= 1 and <= 64 } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-') ? id : null;

    private Step CompileReviseItem(EditTimeline document, TimelineAction action, string key)
    {
        Item? item = FindItem(document, action.Ids);
        if (item is null) return Step.Fail(TimelineDropReason.TargetGone);
        return Of(primitives.SetProperty(document, item.Id.ToString(), "text", JsonValue.Create(CleanText(action.Text))));
    }

    private Step CompileRemoveItem(EditTimeline document, TimelineAction action, string key)
    {
        Item? item = FindItem(document, action.Ids);
        if (item is null) return Step.Fail(TimelineDropReason.TargetGone);

        string? link = (item as MediaClip)?.LinkId;
        PrimitiveResult removed = primitives.RippleRemove(document, item.Id.ToString());
        if (removed.Edit is not { } edit) return Step.Fail(TimelineDropReason.SettingRejected);

        EditTimeline next = edit.Document;
        if (link is not null)
        {
            foreach (Item linked in next.Tracks.SelectMany(t => t.Items).Where(i => i is MediaClip m && m.LinkId == link).ToList())
            {
                if (primitives.RippleRemove(next, linked.Id.ToString()).Edit is not { } more) return Step.Fail(TimelineDropReason.SettingRejected);
                next = more.Document;
            }
        }

        return Step.Ok(next);
    }

    /// <summary>A primitive's answer as a step: the edited document, or a refused edit as a validator refusal.</summary>
    private static Step Of(PrimitiveResult result) =>
        result.Edit is { } edit ? Step.Ok(edit.Document) : Step.Fail(TimelineDropReason.SettingRejected);
}
