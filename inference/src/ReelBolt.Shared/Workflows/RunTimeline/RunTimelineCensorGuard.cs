using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>One stretch of program time, in seconds, in which the picture of a run timeline must be blank (a censored stretch, widened outward).</summary>
public sealed record CensorWindow(int SourceIndex, double StartSec, double EndSec);

/// <summary>One picture placement a censoring compile produced: which source (and the file it is, the compile's own source map), which source stretch, where it played in the program, at what rate.</summary>
public sealed record CensorPlacement(int SourceIndex, double SourceStartSec, double SourceEndSec, double StartSec, double EndSec, double Rate, AssetRef? Asset = null);

/// <summary>One tracked censor box in program time and canvas pixels, as the compile drew it.</summary>
public sealed record CensorBox(double TimeSec, double X0, double Y0, double X1, double Y1, double X2, double Y2, double X3, double Y3);

/// <summary>One labelled censor region carried to the run timeline: the style, the margin and hold the compile resolved, and its tracked boxes in program time on the render canvas.</summary>
public sealed record CensorRegion(int SourceIndex, double StartSec, double EndSec, string Style, double Padding, int FpsNum, int FpsDen, IReadOnlyList<CensorBox> Boxes);

/// <summary>
/// The only proof a renderer accepts that censoring was settled for a render, BOUND to the document it cleared (id) and the revision of it. Its
/// constructor is internal to <c>ReelBolt.Shared</c>, so only <see cref="RunTimelineCensorGuard"/> can make one from a run (its regions, its windows,
/// or none after it checked there are none); a render of a stored editor timeline asks <see cref="ForStoredTimeline"/>, which refuses a run-timeline
/// document. The renderer refuses a document the clearance was not made for.
/// </summary>
public sealed class CensorClearance
{
    internal CensorClearance(
        Guid documentId, long revision, IReadOnlyList<CensorWindow> windows,
        IReadOnlyList<CensorRegion>? regions = null, int canvasWidth = 0, int canvasHeight = 0)
    {
        DocumentId = documentId;
        Revision = revision;
        Windows = windows;
        Regions = regions ?? [];
        CanvasWidth = canvasWidth;
        CanvasHeight = canvasHeight;
    }

    /// <summary>The document this clearance was made for.</summary>
    public Guid DocumentId { get; }

    /// <summary>The revision of the run timeline it cleared (0 for a stored editor timeline).</summary>
    public long Revision { get; }

    /// <summary>The stretches of program time to blank as the last picture stage, where the carried regions do not cover the picture; empty when none.</summary>
    public IReadOnlyList<CensorWindow> Windows { get; }

    /// <summary>The carried labelled regions the render obscures through the compile's own censor builder; empty when none was carried.</summary>
    public IReadOnlyList<CensorRegion> Regions { get; }

    /// <summary>The canvas the carried boxes are measured on (0 when nothing was carried).</summary>
    public int CanvasWidth { get; }

    /// <summary>The canvas the carried boxes are measured on (0 when nothing was carried).</summary>
    public int CanvasHeight { get; }

    /// <summary>True when the film hides anything at all (a carried region or a blank window): the render keeps its hard cuts and writes no manifest.</summary>
    public bool Censored => Windows.Count > 0 || Regions.Count > 0;

    /// <summary>
    /// For a render of a STORED editor timeline. It takes the <c>edit_timelines</c> ROW the document was loaded from and throws unless (a) the row's id is
    /// the document's id and (b) the document does not carry the run-timeline marker (<see cref="RunTimelineCensorGuard.RunTimelineDocumentName"/>, the
    /// name the run store writes on every run head): a run head wrapped in a hand-built row is refused. This is a structural check, not proof of origin:
    /// the executor passes only a row it loaded from the store. Seeding from a censored run stays censor-aware through the editor's seeders (the lineage
    /// seeder's masked blur, <c>PlainSeedCensorGuard</c>, <c>WithholdCensoredPicture</c>), which is why the row's seed is not judged here.
    /// </summary>
    public static CensorClearance ForStoredTimeline(EditTimelineEntity row, EditTimeline document)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(document);
        if (row.Id != document.Id)
            throw new InvalidOperationException("The stored timeline row is not the row of this document.");
        if (string.Equals(document.Name, RunTimelineCensorGuard.RunTimelineDocumentName, StringComparison.Ordinal))
            throw new InvalidOperationException("A run timeline document cannot be cleared as a stored timeline.");
        return new CensorClearance(document.Id, 0, []);
    }
}

/// <summary>What is known about the run a stored timeline was seeded from.</summary>
public enum SeedRunVerdict
{
    /// <summary>Not seeded from a run, or the run was read and did not censor.</summary>
    Clear,

    /// <summary>A compile of the run censored: it wrote censor windows, or (a run before the windows were stored) it named censor labels.</summary>
    Censored,

    /// <summary>The run, its step result or its compile outputs could not be read (pruned, deleted, unreadable): never treated as clear.</summary>
    Unverifiable
}

/// <summary>What the guard decided: a clearance to render with, or the typed refusal (never both).</summary>
public sealed record CensorDecision(CensorClearance? Clearance, string? Refusal, string Code)
{
    public bool Refused => Refusal is not null;
}

/// <summary>One censoring compile as its output states it: its workflow step, its windows, the placements it played and the labelled regions it carried.</summary>
public sealed record CensorCompile(
    Guid StepId, IReadOnlyList<CensorWindow> Windows, IReadOnlyList<CensorPlacement> Placements, double Fps, AnchorCensorPlan? RegionPlan = null);

/// <summary>What the compiles of a run say about censoring: the windows and the cuts, or a refusal.</summary>
public sealed record CensorResolution(
    IReadOnlyList<CensorWindow> Windows, string? Refusal, string Code = RunTimelineCensorGuard.RefusalCode, IReadOnlyList<CensorCompile>? Compiles = null)
{
    public bool Refused => Refusal is not null;

    public IReadOnlyList<CensorCompile> CompilesOrEmpty => Compiles ?? [];
}

/// <summary>
/// Privacy, enforced at render time from durable windows (docs/design/shared-project-engine.md). A <c>VideoCompile</c> with censor labels
/// writes the windows it censored into ITS OWN step output (<see cref="WindowsMember"/>: program time, widened outward to whole frames, so the
/// last frame its inclusive <c>between(t,s,e)</c> touches is covered). Every render of a run timeline reads those windows from every censoring
/// compile of the run and blanks the picture in them as the LAST picture stage, whatever the head document says, so a later batch, a replay, a
/// change request or a retimed clip cannot bring the footage back. It fails closed: a censoring compile whose output is missing, whose windows
/// cannot be read or do not match the regions it reports, or a cut written by a step other than a censoring compile (which would move the
/// windows off the footage), refuses with <see cref="RefusalCode"/>. The folded <c>WithholdPicture</c> actions are what the editor shows; they
/// are NOT what keeps the film private.
/// </summary>
public static class RunTimelineCensorGuard
{
    /// <summary>The typed refusal code.</summary>
    public const string RefusalCode = "CENSOR_NOT_CARRIED";

    /// <summary>The refusal code when the run timeline moved while it was read (a concurrent commit): transient, retried once.</summary>
    public const string RevisionMovedCode = "CENSOR_REVISION_MOVED";

    /// <summary>The name every run-timeline document carries (the engine writes it; the document's id is the run's id).</summary>
    public const string RunTimelineDocumentName = "Shadow timeline";

    /// <summary>The compile output member that lists the widened windows.</summary>
    public const string WindowsMember = "censorWindows";

    /// <summary>The compile output member: the picture placements it produced (source, source stretch, program stretch, rate), one per kept span.</summary>
    public const string PlacementsMember = "censorPlacements";

    /// <summary>The compile output member: the SHA-256 (hex) of the canonical form of <see cref="PlacementsMember"/>.</summary>
    public const string PlacementsShaMember = "censorPlacementsSha256";

    /// <summary>The compile output member: the frame rate the placements are timed at (frames per second).</summary>
    public const string FpsMember = "censorFps";

    /// <summary>The compile output member: true when its run timeline was written whole (nothing dropped, nothing refused).</summary>
    public const string TimelineCompleteMember = "censorTimelineComplete";

    /// <summary>The most windows one render blanks (one box each); over it the render refuses instead of building an argument that could not run.</summary>
    public const int MaxWindows = 256;

    /// <summary>The refusal code over <see cref="MaxWindows"/>.</summary>
    public const string TooManyCode = "CENSOR_TOO_MANY_WINDOWS";

    /// <summary>The compile output member that counts the censor regions it resolved (the windows must match it).</summary>
    public const string RegionsMember = "censorRegions";

    /// <summary>The plain sentence of the refusal.</summary>
    public const string RefusalMessage =
        "A step of this run hides people or objects in the picture, and the timeline of the run could not carry every hidden stretch, so the film was not rendered from it.";

    private const double Epsilon = 1e-6;

    /// <summary>
    /// A resolved censor window as the timeline blanks it: the start rounded DOWN and the end rounded UP to a whole frame, so every frame the
    /// compile's inclusive enable window touches is covered (the same rule as <c>LineageSeeder.WidenCensorWindows</c>).
    /// </summary>
    public static CensorWindow Widen(int sourceIndex, double startSec, double endSec, int fpsNum, int fpsDen)
    {
        double fps = fpsNum > 0 && fpsDen > 0 ? fpsNum / (double)fpsDen : 30d;
        long inFrame = Math.Max(0, (long)Math.Floor(startSec * fps + Epsilon));
        long outFrame = Math.Max(inFrame + 1, (long)Math.Floor(endSec * fps + Epsilon) + 1);
        return new CensorWindow(sourceIndex, inFrame / fps, outFrame / fps);
    }

    /// <summary>The <c>censorWindows</c> output node of <paramref name="windows"/>.</summary>
    public static JsonArray WindowsNode(IEnumerable<CensorWindow> windows) =>
        new([.. windows.Select(w => (JsonNode)new JsonObject { ["sourceIndex"] = w.SourceIndex, ["startSec"] = w.StartSec, ["endSec"] = w.EndSec })]);

    /// <summary>True when the compile config names at least one censor label; the key is read without regard to case, as the compile reads it.</summary>
    public static bool UsesCensor(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("censorLabels", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array
                    && p.Value.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(l.GetString())))
                    return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return true; // a config that cannot be read may censor: fail closed
        }
    }

    /// <summary>
    /// The windows to blank and the refusal, over the compile steps of the run. A compile that censors is one whose config names labels OR
    /// whose output carries <see cref="WindowsMember"/>; <paramref name="outputOf"/> answers a step's stored output (null when the run has none).
    /// </summary>
    public static CensorResolution Resolve(IEnumerable<WorkflowStep> steps, Func<WorkflowStep, string?> outputOf)
    {
        List<CensorWindow> windows = [];
        List<CensorCompile> compiles = [];
        foreach (WorkflowStep step in steps.Where(s => s.StepType == StepType.VideoCompile))
        {
            string? output = outputOf(step);
            JsonElement root = default;
            JsonDocument? doc = null;
            try
            {
                if (output is not null)
                {
                    try
                    {
                        doc = JsonDocument.Parse(output);
                        root = doc.RootElement;
                    }
                    catch (JsonException)
                    {
                        if (UsesCensor(step.VideoCompileConfigJson))
                            return Refuse();
                        continue;
                    }
                }

                bool hasMember = doc is not null && root.ValueKind == JsonValueKind.Object && TryMember(root, WindowsMember, out _);
                if (!UsesCensor(step.VideoCompileConfigJson) && !hasMember)
                    continue;
                if (doc is null || root.ValueKind != JsonValueKind.Object)
                    return Refuse(); // a censoring compile with no readable output: its windows are unknown
                if (!TryMember(root, WindowsMember, out JsonElement list) || list.ValueKind != JsonValueKind.Array
                    || !TryMember(root, RegionsMember, out JsonElement count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int regions))
                    return Refuse();

                List<CensorWindow> mine = [];
                foreach (JsonElement w in list.EnumerateArray())
                {
                    if (w.ValueKind != JsonValueKind.Object
                        || !TryMember(w, "sourceIndex", out JsonElement si) || si.ValueKind != JsonValueKind.Number || !si.TryGetInt32(out int sourceIndex)
                        || !TryMember(w, "startSec", out JsonElement s) || s.ValueKind != JsonValueKind.Number || !s.TryGetDouble(out double start)
                        || !TryMember(w, "endSec", out JsonElement e) || e.ValueKind != JsonValueKind.Number || !e.TryGetDouble(out double end)
                        || !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start)
                        return Refuse();
                    mine.Add(new CensorWindow(sourceIndex, start, end));
                }

                if (mine.Count != regions)
                    return Refuse(); // an expected window is missing (or an unexpected one present)
                if (mine.Count > 0)
                {
                    // The windows are only right where the timeline plays this compile's own placements: they must be stored, whole and intact.
                    if (!TryMember(root, TimelineCompleteMember, out JsonElement complete) || complete.ValueKind != JsonValueKind.True
                        || !TryMember(root, FpsMember, out JsonElement fpsElement) || fpsElement.ValueKind != JsonValueKind.Number
                        || !fpsElement.TryGetDouble(out double fps) || !double.IsFinite(fps) || fps <= 0
                        || !TryMember(root, PlacementsShaMember, out JsonElement shaElement) || shaElement.ValueKind != JsonValueKind.String
                        || !TryMember(root, PlacementsMember, out JsonElement placementList) || placementList.ValueKind != JsonValueKind.Array)
                        return Refuse();
                    List<CensorPlacement> placements = [];
                    foreach (JsonElement pl in placementList.EnumerateArray())
                    {
                        if (pl.ValueKind != JsonValueKind.Object
                            || !Num(pl, "sourceIndex", out double si2) || !Num(pl, "sourceStartSec", out double ss) || !Num(pl, "sourceEndSec", out double se)
                            || !Num(pl, "startSec", out double ps) || !Num(pl, "endSec", out double pe) || !Num(pl, "rate", out double rate)
                            || ss < 0 || se <= ss || ps < 0 || pe <= ps || rate <= 0)
                            return Refuse();
                        AssetRef? asset = null; // absent in a compile output from before the source map was written: BlankFromHead refuses it
                        if (TryMember(pl, "assetKind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
                            && Enum.TryParse(kindEl.GetString(), out AssetRefKind kind))
                        {
                            Guid? file = TryMember(pl, "projectFileId", out JsonElement f) && f.ValueKind == JsonValueKind.String && f.TryGetGuid(out Guid fg) ? fg : null;
                            Guid? result = TryMember(pl, "stepResultId", out JsonElement r) && r.ValueKind == JsonValueKind.String && r.TryGetGuid(out Guid rg) ? rg : null;
                            asset = new AssetRef(kind, file, result);
                        }

                        placements.Add(new CensorPlacement((int)si2, ss, se, ps, pe, rate, asset));
                    }

                    if (placements.Count == 0 || !string.Equals(PlacementsSha(placements), shaElement.GetString(), StringComparison.OrdinalIgnoreCase))
                        return Refuse(); // the stored placements were changed after the compile wrote them
                    compiles.Add(new CensorCompile(step.Id, mine, placements, fps, TrustedRegionPlan(output, mine.Count)));
                }
                else if (UsesCensor(step.VideoCompileConfigJson))
                {
                    // A compile with censor labels that found nothing to hide is still a censoring compile: the foreign-cut and
                    // picture checks apply to it, and only the blanking has nothing to do.
                    compiles.Add(new CensorCompile(step.Id, [], [], 0));
                }

                windows.AddRange(mine);
            }
            finally
            {
                doc?.Dispose();
            }
        }

        if (windows.Count > MaxWindows)
            return new CensorResolution([], $"This film hides more than {MaxWindows} stretches of the picture, which is more than the timeline render can blank, so it was not rendered from the timeline.", TooManyCode);
        return new CensorResolution(windows, null, RefusalCode, compiles);
    }

    /// <summary>
    /// True when a live batch carries a cut-class action written by a step that is not one of <paramref name="censoringSteps"/>: such a cut can
    /// move the footage off the stored windows, so a render of it refuses until the windows are mapped through that cut.
    /// </summary>
    public static bool HasForeignCut(IEnumerable<TimelineBatch> liveBatches, IReadOnlySet<Guid> censoringSteps)
    {
        Guid[] authors = [.. liveBatches.SelectMany(b => b.Actions).Where(a => IsCutClass(a.Kind)).Select(a => a.AuthorStep).Distinct()];
        // Every cut is the censoring compile's own, and there is exactly one cutter: the head is that compile's cut and no other.
        return authors.Any(a => !censoringSteps.Contains(a)) || authors.Length > 1;
    }

    private static bool IsCutClass(TimelineActionKind kind) =>
        kind is TimelineActionKind.KeepSpans or TimelineActionKind.RemoveSpan or TimelineActionKind.AddRamp or TimelineActionKind.FitToLength
            or TimelineActionKind.SnapCutsToBeat or TimelineActionKind.PlaceGeneratedClip;

    private static CensorResolution Refuse() => new([], RefusalMessage);

    private static bool TryMember(JsonElement o, string name, out JsonElement value)
    {
        foreach (JsonProperty p in o.EnumerateObject())
        {
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool Num(JsonElement o, string name, out double value)
    {
        value = 0;
        return TryMember(o, name, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out value) && double.IsFinite(value);
    }

    /// <summary>The <c>censorPlacements</c> output node.</summary>
    public static JsonArray PlacementsNode(IEnumerable<CensorPlacement> placements) =>
        new([.. placements.Select(p => (JsonNode)new JsonObject
        {
            ["sourceIndex"] = p.SourceIndex,
            ["sourceStartSec"] = p.SourceStartSec,
            ["sourceEndSec"] = p.SourceEndSec,
            ["startSec"] = p.StartSec,
            ["endSec"] = p.EndSec,
            ["rate"] = p.Rate,
            ["assetKind"] = p.Asset is null ? null : p.Asset.Kind.ToString(),
            ["projectFileId"] = p.Asset?.ProjectFileId,
            ["stepResultId"] = p.Asset?.StepResultId
        })]);

    /// <summary>The SHA-256 (hex) of the canonical form of <paramref name="placements"/>: sources by order of first appearance, times to the microsecond.</summary>
    public static string PlacementsSha(IReadOnlyList<CensorPlacement> placements)
    {
        Dictionary<int, int> ordinal = [];
        IEnumerable<string> lines = placements.OrderBy(p => p.StartSec).ThenBy(p => p.EndSec).Select(p =>
        {
            if (!ordinal.TryGetValue(p.SourceIndex, out int o))
                ordinal[p.SourceIndex] = o = ordinal.Count;
            string file = p.Asset is null ? "" : $"|{p.Asset.Kind}:{p.Asset.ProjectFileId:N}:{p.Asset.StepResultId:N}";
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{o}|{p.SourceStartSec:F6}|{p.SourceEndSec:F6}|{p.StartSec:F6}|{p.EndSec:F6}|{p.Rate:F6}{file}");
        });
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    /// <summary>
    /// One picture item as the fingerprint sees it: the kind, the source file it draws (by reference, never by order), its stretch of source and of
    /// program in frames, its rate and the flags that move picture time. Detail names a transition's kind.
    /// </summary>
    public sealed record PictureKey(
        string Kind, AssetRef? Asset, long SourceIn, long SourceOut, long RecordIn, long RecordOut, double Rate, bool Reverse, bool Hold, bool Ramp, string Detail);

    /// <summary>
    /// The picture of a document, in a form two documents are compared in: every item of a video track that draws source pixels or joins them
    /// (media clips, inserts, transitions). Titles, captions, generators and adjustments draw none of the footage and are not part of it. Null when
    /// the document holds a nested clip (compound, multicam) or any item kind this form does not know: a new kind fails closed.
    /// </summary>
    public static IReadOnlyList<PictureKey>? PictureKeys(EditTimeline document)
    {
        List<PictureKey> keys = [];
        foreach (Track track in document.Tracks.Where(t => t.Kind == TrackKind.Video))
        {
            foreach (Item item in track.Items)
            {
                switch (item)
                {
                    case MediaClip c:
                        long sourceOut = c.SourceIn + (long)Math.Round((c.RecordOut - c.RecordIn) * c.PlaybackRate);
                        keys.Add(new PictureKey("media", c.AssetRef, c.SourceIn, sourceOut, c.RecordIn, c.RecordOut, Math.Round(c.PlaybackRate, 4), c.Reverse, c.Hold, c.SpeedRamp is not null, ""));
                        break;
                    case InsertClip i:
                        keys.Add(new PictureKey("insert", i.AssetRef, 0, 0, i.RecordIn, i.RecordOut, 1, false, false, false, PlatesDetail(i)));
                        break;
                    case Transition t:
                        keys.Add(new PictureKey("transition", null, 0, 0, t.RecordIn, t.RecordOut, 1, false, false, false, t.TransitionType));
                        break;
                    case TitleClip or GeneratorClip or Caption or AdjustmentClip:
                        break; // draw none of the footage
                    default:
                        return null; // a nested clip, or a kind this form does not know
                }
            }
        }

        return [.. keys.OrderBy(k => k.RecordIn).ThenBy(k => k.RecordOut).ThenBy(k => k.Kind, StringComparer.Ordinal).ThenBy(k => k.SourceIn)];
    }

    /// <summary>The plates an insert composites with its main one, by the file each draws (and the order), so a run whose plates change is not the picture that was censored.</summary>
    private static string PlatesDetail(InsertClip insert) =>
        insert.Plates is { Count: > 0 } plates
            ? "plates:" + string.Join(',', plates.Select(p => p.AssetRef is { } a ? $"{a.Kind}:{a.ProjectFileId:N}:{a.StepResultId:N}" : "-"))
            : "";

    /// <summary>True when a placement starts before the one before it ends (an overlapping seam: a timeline lays clips end to end).</summary>
    public static bool HasOverlap(IReadOnlyList<CensorPlacement> placements)
    {
        double previousEnd = 0;
        foreach (CensorPlacement p in placements.OrderBy(x => x.StartSec).ThenBy(x => x.EndSec))
        {
            if (p.StartSec < previousEnd - 1e-6)
                return true;
            previousEnd = p.EndSec;
        }

        return false;
    }

    /// <summary>One stored result of a step in this execution: which step, how it ended, and whether a later attempt took its place.</summary>
    public readonly record struct StepResultFact(Guid StepId, StepStatus Status, DateTime? SupersededAt);

    /// <summary>
    /// The compiles that ran in the current attempt, for <see cref="Decide"/>: a compile with a result that is Running or Completed and not superseded, or
    /// with an entry in this run's output history (<paramref name="historyOrders"/> are the step orders it holds). A Failed, Skipped, Pending or superseded
    /// row is what an earlier attempt or a replay left behind and does not say the compile ran now. A compile that is not in this set is not judged for
    /// censoring, but a withhold on the run timeline written by it is still refused by <see cref="Decide"/> (it must come from a censoring compile it judged).
    /// </summary>
    public static IReadOnlySet<Guid> RanCompiles(IEnumerable<WorkflowStep> steps, IEnumerable<StepResultFact> rows, IReadOnlyCollection<int> historyOrders)
    {
        HashSet<Guid> current = [.. rows.Where(r => r.SupersededAt is null && r.Status is StepStatus.Running or StepStatus.Completed).Select(r => r.StepId)];
        return new HashSet<Guid>(steps.Where(s => s.StepType == StepType.VideoCompile && (current.Contains(s.Id) || historyOrders.Contains(s.StepOrder))).Select(s => s.Id));
    }

    /// <summary>
    /// The one decision before a run timeline is rendered. Clearance (the windows to blank, or none after checking there are none) only when:
    /// every compile that censors states its windows and its placements intact and wrote its timeline whole; no batch the guard cannot trace to a
    /// censoring compile of this run holds a withhold or a compile's batch; and the picture of <paramref name="head"/> equals, item for item, the
    /// picture of the run timeline AS THE CENSORING COMPILE COMMITTED IT (<paramref name="snapshots"/> at the revision of its own batch, which already
    /// holds its withholds and splits). Anything else refuses with <see cref="RefusalCode"/>. The stored placements are checked for tampering and
    /// for overlapping seams; they are not otherwise compared with the committed picture (a window splits their clips).
    /// <para>
    /// <paramref name="ranCompileIds"/>, when given, names the compiles that ran in this run: a recipe whose branches each end in a film holds
    /// compiles that never ran on the branch taken, and one of those that names censor labels in its config has no output to state its windows,
    /// which is not a missing statement. Only the compiles that ran are judged; absent means every compile of the recipe is (the single-film recipes).
    /// </para>
    /// </summary>
    public static CensorDecision Decide(
        IReadOnlyList<WorkflowStep> steps, Func<WorkflowStep, string?> outputOf, EditTimeline head, long headRevision,
        IReadOnlyList<TimelineBatch> liveBatches, IReadOnlyDictionary<long, EditTimeline> snapshots,
        IReadOnlySet<Guid>? ranCompileIds = null)
    {
        CensorResolution resolution = Resolve(
            ranCompileIds is null ? steps : steps.Where(x => x.StepType != StepType.VideoCompile || ranCompileIds.Contains(x.Id)), outputOf);
        if (resolution.Refused)
            return new CensorDecision(null, resolution.Refusal, resolution.Code);

        HashSet<Guid> censoring = [.. resolution.CompilesOrEmpty.Select(c => c.StepId)];
        HashSet<Guid> stepIds = [.. steps.Select(x => x.Id)];
        foreach (TimelineAction action in liveBatches.SelectMany(b => b.Actions))
        {
            // A withhold, or anything a compile wrote, must come from a compile this run holds and that states its windows.
            if (action.Kind == TimelineActionKind.WithholdPicture && !censoring.Contains(action.AuthorStep))
                return Refused();
            if (string.Equals(action.AuthorAgent, "VideoCompile", StringComparison.Ordinal) && !stepIds.Contains(action.AuthorStep))
                return Refused();
        }

        if (censoring.Count == 0)
            return new CensorDecision(new CensorClearance(head.Id, headRevision, []), null, RefusalCode);

        if (HasForeignCut(liveBatches, censoring) || resolution.CompilesOrEmpty.Count != 1)
            return Refused();
        if (resolution.Windows.Count > MaxWindows)
            return new CensorDecision(null, $"This film hides more than {MaxWindows} stretches of the picture, which is more than the timeline render can blank, so it was not rendered from the timeline.", TooManyCode);

        CensorCompile compile = resolution.CompilesOrEmpty[0];
        if (head.Settings.Rate.Den <= 0 || head.Settings.Rate.Num <= 0 || HasOverlap(compile.Placements))
            return Refused();

        // The compile's own committed state: the run timeline at the revision of its own batch.
        long[] revisions = [.. liveBatches.Where(b => b.Actions.Any(a => a.AuthorStep == compile.StepId)).Select(b => b.ResultRevision)];
        if (revisions.Length == 0 || !snapshots.TryGetValue(revisions.Max(), out EditTimeline? committed))
            return Refused();
        IReadOnlyList<PictureKey>? expected = PictureKeys(committed);
        IReadOnlyList<PictureKey>? actual = PictureKeys(head);
        if (expected is null || actual is null || !expected.SequenceEqual(actual))
            return Refused();

        if (compile.Windows.Count == 0)
            return new CensorDecision(new CensorClearance(head.Id, headRevision, []), null, RefusalCode);

        // The blank is computed FROM THE HEAD, in source time: the head equals the committed fold, but its record times are a running sum of per-span
        // roundings, so the compile's program seconds are not where the footage plays. See BlankFromHead.
        IReadOnlyList<CensorWindow>? blank = BlankFromHead(head, compile, resolution.Windows);
        if (blank is null)
            return Refused();
        if (blank.Count > MaxWindows)
            return new CensorDecision(null, $"This film hides more than {MaxWindows} stretches of the picture, which is more than the timeline render can blank, so it was not rendered from the timeline.", TooManyCode);
        IReadOnlyList<CensorRegion>? regions = compile.RegionPlan is { Regions.Count: > 0 } plan ? RegionsFromHead(head, compile, plan) : null;
        if (regions is null)
            return new CensorDecision(new CensorClearance(head.Id, headRevision, blank), null, RefusalCode);
        double fps = head.Settings.Rate.Num / (double)head.Settings.Rate.Den;
        IReadOnlyList<CensorWindow> uncovered = [.. blank.Where(w => !CoveredBy(regions, w, fps))];
        return new CensorDecision(
            new CensorClearance(head.Id, headRevision, uncovered, regions, compile.RegionPlan!.CanvasWidth, compile.RegionPlan.CanvasHeight), null, RefusalCode);
    }

    /// <summary>True when a carried region spans every frame of a blank window, so the window's blank may be dropped without leaving footage visible.</summary>
    private static bool CoveredBy(IReadOnlyList<CensorRegion> regions, CensorWindow window, double fps)
    {
        long first = (long)Math.Ceiling(window.StartSec * fps - Epsilon);
        long after = (long)Math.Ceiling(window.EndSec * fps - Epsilon);
        return regions.Any(r =>
            (long)Math.Round(r.StartSec * fps, MidpointRounding.AwayFromZero) <= first
            && (long)Math.Round(r.EndSec * fps, MidpointRounding.AwayFromZero) >= after);
    }

    private static AnchorCensorPlan? TrustedRegionPlan(string? output, int windows)
    {
        AnchorCensorPlan? plan = RunTimelineCensorRegions.Read(output);
        return plan is { Regions.Count: > 0 } && plan.Regions.Count == windows ? plan : null;
    }

    /// <summary>
    /// The carried regions on the head's own clock and frame grid. Each tracked box is mapped from the compile's program time to the source it plays,
    /// then through the FOOTAGE clip that plays that source at the placement's own program interval, exactly as <see cref="BlankFromHead"/> maps a window;
    /// the window's ends are widened outward to whole frames. A region whose box cannot be tied to such a clip (an overlay of the same file, another
    /// occurrence of the same source, a retimed, reversed, held or motion-interpolated clip) is not carried, so its window stays blank.
    /// </summary>
    public static IReadOnlyList<CensorRegion>? RegionsFromHead(EditTimeline head, CensorCompile compile, AnchorCensorPlan plan)
    {
        double fps = head.Settings.Rate.Num / (double)head.Settings.Rate.Den;
        if (!(fps > 0) || plan.Regions.Count == 0)
            return null;

        MediaClip[] clips = [.. head.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        List<CensorRegion> mapped = [];
        foreach (AnchorCensorRegion region in plan.Regions)
        {
            long sourceOut(MediaClip c) => c.SourceIn + (long)Math.Round((c.RecordOut - c.RecordIn) * c.PlaybackRate);
            bool PlaysPlacement(MediaClip c, CensorPlacement p) =>
                IsFootage(head, c)
                && c.RecordIn <= (long)Math.Round(p.StartSec * fps, MidpointRounding.AwayFromZero) + 1
                && c.RecordOut >= (long)Math.Round(p.EndSec * fps, MidpointRounding.AwayFromZero) - 1;
            double regionFps = region.FpsNum / (double)region.FpsDen;
            List<CensorBox>? boxes = [];
            foreach (AnchorCensorBox box in region.Boxes)
            {
                double at = region.OutputStartSec + box.FrameIndex / regionFps;
                CensorPlacement? placement = compile.Placements.FirstOrDefault(p => at >= p.StartSec - Epsilon && at <= p.EndSec + Epsilon);
                if (placement is null || placement.Asset is null || !(placement.Rate > 0) || !double.IsFinite(placement.Rate))
                {
                    boxes = null;
                    break;
                }

                double sourceSec = placement.SourceStartSec + (at - placement.StartSec) * placement.Rate;
                long sourceFrame = (long)Math.Round(sourceSec * fps, MidpointRounding.AwayFromZero);
                MediaClip? clip = clips.FirstOrDefault(c => Equals(c.AssetRef, placement.Asset) && PlaysPlacement(c, placement)
                    && !c.Reverse && !c.Hold && c.SpeedRamp is null && c.PlaybackRate > 0 && double.IsFinite(c.PlaybackRate)
                    && !(c.PlaybackRate < 1 && string.Equals(c.RetimeQuality, "opticalFlow", StringComparison.Ordinal))
                    && sourceFrame >= c.SourceIn - 1 && sourceFrame <= sourceOut(c) + 1);
                if (clip is null)
                {
                    boxes = null;
                    break;
                }

                long headFrame = (long)Math.Round((clip.RecordIn + (sourceFrame - clip.SourceIn) / clip.PlaybackRate), MidpointRounding.AwayFromZero);
                boxes.Add(new CensorBox(headFrame / fps, box.X0, box.Y0, box.X1, box.Y1, box.X2, box.Y2, box.X3, box.Y3));
            }

            if (boxes is not { Count: > 0 })
                continue;
            long start = (long)Math.Floor(boxes.Min(b => b.TimeSec) * fps + Epsilon);
            long end = (long)Math.Ceiling(boxes.Max(b => b.TimeSec) * fps - Epsilon) + 1;
            if (end <= start)
                continue;
            mapped.Add(new CensorRegion(region.SourceIndex, start / fps, end / fps, region.Style, region.Padding, (int)Math.Round(fps), 1, boxes));
        }

        return mapped;
    }

    private static CensorDecision Refused() => new(null, RefusalMessage, RefusalCode);

    /// <summary>
    /// The windows to blank, computed from the head on the document's frame grid. Each stored window (the compile's exact program seconds) is mapped
    /// through the compile's stored placements to source ranges, exactly, with no frame rounding; the head's picture clips are matched to the source
    /// they play (in order, by source frames); every program interval in which a clip plays a source frame inside a censored range is blanked, widened
    /// outward to whole document frames, and the box is timed half a frame inside the neighbouring frames so no frame outside it is touched. Null
    /// (refuse) when a clip of a censored source plays at a non-constant rate, in reverse or held, when a surviving clip cannot be tied to a placement of the
    /// same file, or when the compile's source map is missing.
    /// </summary>
    public static IReadOnlyList<CensorWindow>? BlankFromHead(EditTimeline head, CensorCompile compile, IReadOnlyList<CensorWindow> windows)
    {
        double fps = head.Settings.Rate.Num / (double)head.Settings.Rate.Den;
        if (!(fps > 0))
            return null;

        MediaClip[] clips = [.. head.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).OfType<MediaClip>().OrderBy(c => c.RecordIn)];
        long SourceOut(MediaClip c) => c.SourceIn + (long)Math.Round((c.RecordOut - c.RecordIn) * c.PlaybackRate);

        // The compile's own source map (the file of every placement, written in its output and covered by the placements' SHA): a head without it is a
        // compile output from before the map existed, and fails closed.
        if (compile.Placements.Any(p => p.Asset is null))
            return null;

        // Each head clip is tied to a placement by its FILE and its source stretch, never by source times alone.
        // Only FOOTAGE is tied: a clip on the compile's footage track (a graphics, title or overlay clip on any other track, or a clip that carries an
        // overlay, is not footage and is never mistaken for it). A non-footage clip of a censored FILE is still blanked below, by that file's source ranges.
        foreach (MediaClip clip in clips.Where(c => IsFootage(head, c)))
        {
            if (!compile.Placements.Any(p => Equals(p.Asset, clip.AssetRef)
                && SourceFrames(p.SourceStartSec, fps) - 1 <= clip.SourceIn && SourceOut(clip) <= SourceFrames(p.SourceEndSec, fps) + 1))
                return null;
        }

        // The censored source stretches, exact seconds, per file.
        List<(AssetRef Asset, int Index, double Lo, double Hi, CensorPlacement Placement, bool StartEdge, bool EndEdge)> ranges = [];
        foreach (CensorWindow w in windows)
        {
            // Every placement the window overlaps, whatever source the window is filed under: a window is program time, and what plays there is censored.
            foreach (CensorPlacement p in compile.Placements)
            {
                double from = Math.Max(w.StartSec, p.StartSec);
                double to = Math.Min(w.EndSec, p.EndSec);
                if (to < from - Epsilon || p.Rate <= 0 || !double.IsFinite(p.Rate))
                    continue;
                double lo = Math.Clamp(p.SourceStartSec + (from - p.StartSec) * p.Rate, p.SourceStartSec, p.SourceEndSec);
                double hi = Math.Clamp(p.SourceStartSec + (to - p.StartSec) * p.Rate, p.SourceStartSec, p.SourceEndSec);
                // A range that reaches a placement edge may be played up to one frame beyond it (the fold's rounding): it extends to the clip's real extent.
                ranges.Add((p.Asset!, p.SourceIndex, lo, hi, p, lo <= p.SourceStartSec + Epsilon, hi >= p.SourceEndSec - Epsilon));
            }
        }

        List<(long From, long To, int Index)> frames = [];
        foreach (MediaClip clip in clips)
        {
            foreach ((AssetRef _, int index, double lo, double hi, CensorPlacement placement, bool startEdge, bool endEdge) in ranges.Where(r => Equals(r.Asset, clip.AssetRef)))
            {
                if (clip.Reverse || clip.Hold || clip.SpeedRamp is not null || !(clip.PlaybackRate > 0) || !double.IsFinite(clip.PlaybackRate))
                    return null;
                if (clip.PlaybackRate < 1 && string.Equals(clip.RetimeQuality, "opticalFlow", StringComparison.Ordinal))
                    return null; // motion interpolation blends the first censored frame into the frame before it
                long length = clip.RecordOut - clip.RecordIn;
                double playedEnd = clip.SourceIn + length * clip.PlaybackRate;
                bool atStart = startEdge && Math.Abs(clip.SourceIn - SourceFrames(placement.SourceStartSec, fps)) <= 1;
                bool atEnd = endEdge && Math.Abs(playedEnd - SourceFrames(placement.SourceEndSec, fps)) <= 1;
                double k0 = atStart ? clip.SourceIn : Math.Max(Math.Floor(lo * fps + Epsilon), clip.SourceIn);
                double k1 = atEnd ? playedEnd : Math.Min(Math.Max(Math.Ceiling(hi * fps - Epsilon), Math.Floor(lo * fps + Epsilon) + 1), playedEnd);
                if (k1 <= k0)
                    continue;
                long r0 = (long)Math.Floor(clip.RecordIn + (k0 - clip.SourceIn) / clip.PlaybackRate + Epsilon);
                long r1 = (long)Math.Ceiling(clip.RecordIn + (k1 - clip.SourceIn) / clip.PlaybackRate - Epsilon);
                frames.Add((Math.Max(r0, clip.RecordIn), Math.Min(Math.Max(r1, r0 + 1), clip.RecordOut), index));
            }
        }

        List<CensorWindow> result = [];
        long start = 0, end = 0;
        int startIndex = 0;
        bool open = false;
        foreach ((long from, long to, int index) in frames.OrderBy(f => f.From).ThenBy(f => f.To))
        {
            if (open && from <= end)
            {
                end = Math.Max(end, to);
                continue;
            }

            if (open)
                result.Add(new CensorWindow(startIndex, (start - 0.5) / fps, (end - 0.5) / fps));
            (start, end, startIndex, open) = (from, to, index, true);
        }

        if (open)
            result.Add(new CensorWindow(startIndex, (start - 0.5) / fps, (end - 0.5) / fps));
        return result;
    }

    /// <summary>The name of the track the compile's footage is laid on (the fold's <c>VideoTrack</c>).</summary>
    public const string FootageTrackName = "V1";

    private static bool IsFootage(EditTimeline head, MediaClip clip) =>
        clip.Overlay is null && head.Tracks.Any(t => t.Kind == TrackKind.Video && t.Name == FootageTrackName && t.Items.Contains(clip));

    private static long SourceFrames(double seconds, double fps) => (long)Math.Round(seconds * fps, MidpointRounding.AwayFromZero);

    /// <summary>True when a compile output states at least one censor window (a non-empty <see cref="WindowsMember"/> list).</summary>
    public static bool OutputHasWindows(string? output)
    {
        if (string.IsNullOrWhiteSpace(output) || !output.Contains(WindowsMember, StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(output);
            return doc.RootElement.ValueKind == JsonValueKind.Object && TryMember(doc.RootElement, WindowsMember, out JsonElement list)
                && (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > 0);
        }
        catch (JsonException)
        {
            return true; // names the member and cannot be read: fail closed
        }
    }

    /// <summary>
    /// The ffmpeg filter chain that blanks the whole frame in each window (a black <c>drawbox</c> enabled over [start, end]); empty for none.
    /// The ONE function every render path applies as the last picture stage (see <c>TimelineRenderer</c>). Numbers come from the stored windows.
    /// </summary>
    public static string BlankFilter(IReadOnlyList<CensorWindow>? windows) =>
        windows is not { Count: > 0 }
            ? string.Empty
            : string.Join(',', windows.Select(w => string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"drawbox=x=0:y=0:w=iw:h=ih:color=black@1:t=fill:enable='between(t,{w.StartSec:R},{w.EndSec:R})'")));
}
