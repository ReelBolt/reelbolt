using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// Attaching an item to the anchor catalogue. A write names a catalogue id (<c>kind:{mediaKey}:{localId}</c>,
/// <c>marker:{guid}</c>) or an existing engine id (<c>e1</c>, <c>s3</c>); the catalogue, read against this project's own
/// analyses and mapped through the document's cut, resolves the record frame. The item stores the canonical
/// namespaced id in <see cref="ItemIntent.AnchorId"/> and the frame the compile resolved, never a guessed time.
/// </summary>
/// <remarks>
/// <para>
/// <b>Three cases, no snapping.</b> When the anchor still resolves at the same output time the item's frame is unchanged;
/// when a re-cut moved the anchor the item follows to the anchor's exact new frame with its length preserved
/// (<see cref="ReconcileAsync"/>); when the anchor no longer resolves the item stays where the person left it and
/// <see cref="UnplacedAsync"/> names the anchor. No case relocates an item to a nearby moment.
/// </para>
/// <para>
/// <b>Derived on read.</b> Whether an item is placed is a fact about the document and the catalogue at read time: an
/// anchor that no enabled clip plays is reported unplaced at the frame the person left the item on, with the anchor it
/// was attached to named. The read pass walks every catalogue page, so its cost grows with the number of anchors on the
/// timeline; it is bounded by <see cref="MaxCataloguePages"/>.
/// </para>
/// <para>
/// <b>Project-scoped.</b> The catalogue only reads this project's media analyses; an id from another project resolves to
/// nothing, never to a time.
/// </para>
/// </remarks>
public static partial class TimelineAnchorAttachment
{
    /// <summary>The shape a stored anchor id may take, engine or namespaced.</summary>
    public const int MaxAnchorIdLength = 96;

    /// <summary>The most pages one lookup walks: a bound on the source catalogue, not a page size.</summary>
    public const int MaxCataloguePages = 200;

    /// <summary>The kinds an item's intent catalogue accepts (<see cref="EditTimelineValidator.IntentKinds"/>).</summary>
    public const string PlacedState = "placed";
    public const string UnplacedState = "unplaced";
    public const string UnknownState = "unknown";

    /// <summary>Why an attached item has no placement.</summary>
    public const string AnchorCutAway = "anchor_cut_away";
    public const string UnknownAnchor = "unknown_anchor";
    public const string AmbiguousAnchor = "ambiguous_anchor";
    public const string InvalidAnchor = "invalid_anchor";

    public const string ForeignProject = "foreign_project";

    [GeneratedRegex(@"^(?:[a-z][0-9]{1,6}|[0-9a-f]{16})$")]
    private static partial Regex EngineIdPattern();

    [GeneratedRegex(@"^[0-9a-f]{16}$")]
    private static partial Regex MediaKeyPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex LocalIdPattern();

    /// <summary>One resolved anchor: its canonical namespaced id, state and (when placed) the record frame.</summary>
    public sealed record Resolution(string AnchorId, string Kind, string State, long? RecordFrame, string? Reason)
    {
        public bool IsPlaced => State == PlacedState;
    }

    /// <summary>One attached item whose anchor has no placement at read time.</summary>
    public sealed record UnplacedAnchor(Guid ItemId, string AnchorId, string Reason);

    /// <summary>True for an existing engine id: a letter and digits (<c>e1</c>), or a 16-digit hex item key.</summary>
    public static bool IsEngineId(string? id) => id is not null && EngineIdPattern().IsMatch(id);

    /// <summary>True for a namespaced catalogue id: <c>marker:{guid}</c> or <c>kind:{mediaKey}:{localId}</c>.</summary>
    public static bool IsNamespacedId(string? id)
    {
        if (id is null || id.Length == 0 || id.Length > MaxAnchorIdLength)
            return false;

        string[] part = id.Split(':');
        if (part.Length == 2)
            return part[0] == TimelineAnchorKinds.Marker && Guid.TryParse(part[1], out _);
        if (part.Length != 3)
            return false;

        return TimelineAnchorKinds.All.Contains(part[0]) && part[0] != TimelineAnchorKinds.Marker
            && MediaKeyPattern().IsMatch(part[1]) && LocalIdPattern().IsMatch(part[2]);
    }

    /// <summary>True for any anchor id a write may name: the namespaced catalogue shape or an existing engine id.</summary>
    public static bool IsAcceptedAnchorId(string? id) => IsNamespacedId(id) || IsEngineId(id);

    /// <summary>The typed problem with an anchor id, or null when it is accepted.</summary>
    public static string? Validate(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "anchor_required";
        if (id.Length > MaxAnchorIdLength)
            return "anchor_id_too_long";
        return IsAcceptedAnchorId(id) ? null : "anchor_id_invalid";
    }

    /// <summary>The local id of a namespaced anchor (the part after the last colon), or the id itself for an engine id.</summary>
    public static string LocalIdOf(string id)
    {
        int at = id.LastIndexOf(':');
        return at < 0 ? id : id[(at + 1)..];
    }

    /// <summary>
    /// Resolves <paramref name="anchorId"/> against this project's catalogue and the document's cut. An engine id
    /// resolves when exactly one catalogue anchor carries it as its local id; anything else is a typed unknown.
    /// </summary>
    public static async Task<Resolution> ResolveAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, string anchorId, CancellationToken ct)
    {
        if (document.ProjectId != projectId)
            return new Resolution(anchorId, string.Empty, UnknownState, null, ForeignProject);
        if (Validate(anchorId) is { } problem)
            return new Resolution(anchorId, string.Empty, UnknownState, null, problem);

        TimelineAnchor? anchor = await FindAsync(db, projectId, document, anchorId, ct);
        if (anchor is null)
            return new Resolution(anchorId, string.Empty, UnknownState, null,
                IsNamespacedId(anchorId) ? UnknownAnchor : AmbiguousAnchor);

        long? frame = anchor.Output is { } output
            ? FrameOf(output.StartSec, FpsOf(document))
            : null;
        return anchor.Output is null || anchor.Placements is { Count: 0 }
            ? new Resolution(anchor.Id, anchor.Kind, UnplacedState, null, AnchorCutAway)
            : new Resolution(anchor.Id, anchor.Kind, PlacedState, frame, null);
    }

    /// <summary>
    /// The catalogue entry this id names, or null: an exact namespaced id, or the one anchor with that local id. The
    /// catalogue is paged until the id is found or it is exhausted, so an id beyond any one page is never a false unknown.
    /// </summary>
    public static async Task<TimelineAnchor?> FindAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, string anchorId, CancellationToken ct)
    {
        bool namespaced = IsNamespacedId(anchorId);
        string local = LocalIdOf(anchorId);
        List<TimelineAnchor> matches = [];
        string? cursor = null;
        for (int page = 0; page < MaxCataloguePages; page++)
        {
            TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
                db, projectId, document, new TimelineAnchorQuery(Cursor: cursor, Limit: TimelineAnchorCatalogue.MaxLimit), ct);

            if (namespaced)
            {
                if (response.Anchors.FirstOrDefault(a => string.Equals(a.Id, anchorId, StringComparison.Ordinal)) is { } hit)
                    return hit;
            }
            else
            {
                matches.AddRange(response.Anchors.Where(a => string.Equals(LocalIdOf(a.Id), local, StringComparison.Ordinal)));
                if (matches.Count > 1)
                    return null;
            }

            cursor = response.NextCursor;
            if (cursor is null)
                break;
        }

        return namespaced || matches.Count != 1 ? null : matches[0];
    }

    /// <summary>Every catalogue entry, paged past any one page's limit; bounded so a broken cursor cannot loop forever.</summary>
    public static async Task<IReadOnlyList<TimelineAnchor>> AllAnchorsAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, CancellationToken ct)
    {
        List<TimelineAnchor> anchors = [];
        string? cursor = null;
        for (int page = 0; page < MaxCataloguePages; page++)
        {
            TimelineAnchorsResponse response = await TimelineAnchorCatalogue.ForTimelineAsync(
                db, projectId, document, new TimelineAnchorQuery(Cursor: cursor, Limit: TimelineAnchorCatalogue.MaxLimit), ct);
            anchors.AddRange(response.Anchors);
            cursor = response.NextCursor;
            if (cursor is null)
                break;
        }

        return anchors;
    }

    /// <summary>
    /// The frame a resolved placement starts on: the catalogue output start snapped to the document's frame rate. The one
    /// place a source time becomes a record frame on write, and the only place one is taken from.
    /// </summary>
    public static long FrameOf(double outputStartSec, double fps) =>
        (long)Math.Round(outputStartSec * (fps > 0 ? fps : 30), MidpointRounding.AwayFromZero);

    public static double FpsOf(EditTimeline document)
    {
        Rational rate = document.Settings.Rate;
        double fps = rate.Den > 0 ? (double)rate.Num / rate.Den : 0;
        return fps > 0 ? fps : 30;
    }

    /// <summary>
    /// Every attached item whose anchor has no placement right now, derived from the document and the catalogue on
    /// every read. The item stays where it was left; only the flag is answered.
    /// </summary>
    public static async Task<IReadOnlyList<UnplacedAnchor>> UnplacedAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, CancellationToken ct)
    {
        if (document.ProjectId != projectId)
            return [];

        List<Item> attached = [.. AllItems(document).Where(i => IsNamespacedId(i.Intent?.AnchorId))];
        if (attached.Count == 0)
            return [];

        List<TimelineAnchor> anchors = [.. await AllAnchorsAsync(db, projectId, document, ct)];
        Dictionary<string, TimelineAnchor> byId = anchors.ToDictionary(a => a.Id, StringComparer.Ordinal);

        List<UnplacedAnchor> unplaced = [];
        foreach (Item item in attached)
        {
            string anchorId = item.Intent!.AnchorId!;
            TimelineAnchor? anchor = ResolveFrom(anchors, byId, anchorId);
            if (anchor is null)
                unplaced.Add(new UnplacedAnchor(item.Id, anchorId, IsNamespacedId(anchorId) ? UnknownAnchor : AmbiguousAnchor));
            else if (anchor.Output is null || anchor.Placements is { Count: 0 })
                unplaced.Add(new UnplacedAnchor(item.Id, anchor.Id, AnchorCutAway));
        }

        return unplaced;
    }

    /// <summary>
    /// Aligns every item attached by a namespaced anchor id to where that anchor resolves now: a re-cut that moved the
    /// anchor carries the item to the anchor's exact new placement, preserving its length. An anchor that no longer
    /// resolves leaves the item at its own frame for <see cref="UnplacedAsync"/> to flag. Never snaps to a nearby moment.
    /// </summary>
    public static Task<EditTimeline> ReconcileAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, CancellationToken ct) =>
        ReconcileAsync(db, projectId, document, [], TimelineEditOrigin.Human, ct);

    /// <summary>
    /// <see cref="ReconcileAsync(InferenceApiDbContext, Guid, EditTimeline, CancellationToken)"/> plus the placement rule for the
    /// clips placed in this request (<see cref="TimelineAudioCompanion"/>).
    /// </summary>
    public static async Task<EditTimeline> ReconcileAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, IReadOnlyCollection<Guid> placedClipIds,
        TimelineEditOrigin origin, CancellationToken ct) =>
        (await ReconcileWithAudioAsync(db, projectId, document, placedClipIds, origin, ct)).Document;

    /// <summary>The anchor reconciliation and the companion rule in one pass, keeping the companion ops for the caller's change-set and undo.</summary>
    public static async Task<TimelineAudioCompanion.Result> ReconcileWithAudioAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, IReadOnlyCollection<Guid> placedClipIds,
        TimelineEditOrigin origin, CancellationToken ct)
    {
        document = await ReconcileAnchorsAsync(db, projectId, document, ct);
        return await TimelineAudioCompanion.EnsureAsync(db, projectId, document, placedClipIds, origin, ct);
    }

    private static async Task<EditTimeline> ReconcileAnchorsAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, CancellationToken ct)
    {
        if (document.ProjectId != projectId)
            return document;
        if (!IsStructurallySound(document))
            return document;
        if (!AllItems(document).Any(i => IsNamespacedId(i.Intent?.AnchorId)))
            return document;

        List<TimelineAnchor> anchors = [.. await AllAnchorsAsync(db, projectId, document, ct)];
        Dictionary<string, TimelineAnchor> byId = anchors.ToDictionary(a => a.Id, StringComparer.Ordinal);

        (List<Track> tracks, bool changed) = ReconcileTracks(document.Tracks, anchors, byId, document);
        IReadOnlyList<EditSequence>? sequences = document.Sequences;
        if (document.Sequences is { } source)
        {
            List<EditSequence> rebuilt = [];
            foreach (EditSequence sequence in source)
            {
                (List<Track> nested, bool nestedChanged) = ReconcileTracks(sequence.Tracks, anchors, byId, document);
                rebuilt.Add(nestedChanged ? sequence with { Tracks = nested } : sequence);
                changed |= nestedChanged;
            }

            sequences = rebuilt;
        }

        return changed
            ? new EditTimeline(document.Id, document.ProjectId, document.Name, document.Settings, tracks, document.Markers,
                document.InOut, document.Seed, document.ColorGroups, sequences, document.Buses, document.Annotations)
            : document;
    }

    private static (List<Track> Tracks, bool Changed) ReconcileTracks(
        IReadOnlyList<Track> source, IReadOnlyList<TimelineAnchor> anchors,
        IReadOnlyDictionary<string, TimelineAnchor> byId, EditTimeline document)
    {
        List<Track> tracks = [];
        bool changed = false;
        foreach (Track track in source)
        {
            bool trackChanged = false;
            List<Item> items = [];
            foreach (Item item in track.Items)
            {
                if (IsNamespacedId(item.Intent?.AnchorId)
                    && ResolveFrom(anchors, byId, item.Intent!.AnchorId!) is { Output: { } output })
                {
                    long start = FrameOf(document, output);
                    if (start != item.RecordIn)
                    {
                        items.Add(MoveTo(item, start));
                        trackChanged = true;
                        continue;
                    }
                }

                items.Add(item);
            }

            tracks.Add(trackChanged ? track with { Items = items } : track);
            changed |= trackChanged;
        }

        return (tracks, changed);
    }

    private static bool IsStructurallySound(EditTimeline document) =>
        document.Tracks.All(t => t is not null && t.Items.All(i => i is not null))
        && (document.Sequences ?? []).All(s => s is not null && s.Tracks.All(t => t is not null && t.Items.All(i => i is not null)));

    private static Item MoveTo(Item item, long recordIn)
    {
        JsonNode node = JsonSerializer.SerializeToNode(item, EditTimelineJson.Options)!;
        node["recordIn"] = recordIn;
        node["recordOut"] = recordIn + (item.RecordOut - item.RecordIn);
        return node.Deserialize<Item>(EditTimelineJson.Options)!;
    }

    private static TimelineAnchor? ResolveFrom(
        IReadOnlyList<TimelineAnchor> anchors, IReadOnlyDictionary<string, TimelineAnchor> byId, string anchorId)
    {
        if (byId.TryGetValue(anchorId, out TimelineAnchor? exact))
            return exact;
        if (IsNamespacedId(anchorId))
            return null;

        string local = LocalIdOf(anchorId);
        List<TimelineAnchor> matches = [.. anchors.Where(a => string.Equals(LocalIdOf(a.Id), local, StringComparison.Ordinal))];
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>Every item of the document, root tracks and each compound or multicam sequence's sub-tracks.</summary>
    public static IEnumerable<Item> AllItems(EditTimeline document) =>
        document.Tracks.SelectMany(t => t.Items)
            .Concat((document.Sequences ?? []).SelectMany(s => s.Tracks).SelectMany(t => t.Items));

    /// <summary>The frame a catalogue placement starts on, as the item's own frame count.</summary>
    public static long FrameOf(EditTimeline document, TimelineAnchorOutput output) =>
        FrameOf(output.StartSec, FpsOf(document));
}
