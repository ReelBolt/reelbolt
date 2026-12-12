using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The plain manifest seed puts the compile's ORIGINAL picture on the timeline. Censor boxes are windowed out of it
/// (the manifest carries them), but a region effect (blur or pixelate of one tracked object) is not in the manifest,
/// so the plain seed cannot withhold it. When the seed step applied one, falling back to the plain seed would hand the
/// user the uncensored picture, so that fallback is refused.
/// </summary>
public static class PlainSeedCensorGuard
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Error code returned with the 409 when the plain seed would reveal a censored stretch.</summary>
    public const string Code = "SEED_WOULD_REVEAL_CENSORED";

    /// <summary>The plain-language message that goes with <see cref="Code"/>.</summary>
    public const string Message =
        "This film hides part of the picture, and the editor cannot carry that over from here. " +
        "A timeline built from it would show the original, uncensored footage, so nothing was created. " +
        "Open the finished film instead, or start the timeline from the step before the censoring.";

    /// <summary>
    /// True when a plain seed of <paramref name="seed"/> could show picture that the run (or the editor render's own
    /// timeline) hides. See <see cref="InspectAsync"/> for what each seed step is judged on.
    /// </summary>
    public static async Task<bool> PlainSeedWouldRevealAsync(InferenceApiDbContext db, Guid projectId, WorkflowStepResult seed, CancellationToken ct) =>
        (await InspectAsync(db, projectId, seed, ct)).Reveals;

    /// <summary>
    /// Judges a plain seed of <paramref name="seed"/>. Two kinds of seed step are judged, each from what the RUN used (its
    /// snapshot definition's step when the run has one, the live step only for a legacy run): a compile with region effects
    /// (or unreadable settings), and an editor render (<c>TimelineRender</c>). A render of the run timeline
    /// (<c>useRunTimeline</c>) is judged on the folded run timeline document the render drew, its head and every stored
    /// revision; a render of a stored edit timeline is judged on the document at its pinned revision (an unpinned render on
    /// the current document AND every stored revision, because which one it drew is unknown). A document that hides a mask or a
    /// region effect is <see cref="PlainSeedVerdict.HidesPicture"/> and refuses; a document that EXISTS but cannot be read is
    /// <see cref="PlainSeedVerdict.Unreadable"/> and refuses too. The three ABSENCES (no settings to judge on an old-engine
    /// compile, a stored timeline deleted or purged, a run timeline not available) are
    /// <see cref="PlainSeedVerdict.OpenWithWarning"/>: editing proceeds with the effects not carried over, and the reason
    /// travels to the client. A render whose timeline hides nothing seeds.
    /// </summary>
    public static async Task<PlainSeedCensorVerdict> InspectAsync(InferenceApiDbContext db, Guid projectId, WorkflowStepResult seed, CancellationToken ct)
    {
        PlainSeedCensorVerdict? warning = null;
        foreach (WorkflowStep step in await RunStepsAsync(db, seed, ct))
        {
            PlainSeedCensorVerdict verdict = await StepVerdictAsync(db, projectId, seed.WorkflowExecutionId, step, ct);
            if (verdict.Reveals)
            {
                return verdict;
            }

            warning ??= verdict.OpensWithWarning ? verdict : null;
        }

        return warning ?? PlainSeedCensorVerdict.Seeds;
    }

    private static async Task<PlainSeedCensorVerdict> StepVerdictAsync(InferenceApiDbContext db, Guid projectId, Guid executionId, WorkflowStep step, CancellationToken ct)
    {
        if (step.StepType == StepType.TimelineRender)
        {
            return await RenderedDocumentVerdictAsync(db, projectId, executionId, step.TimelineRenderConfigJson, ct);
        }

        if (!NewEngine.IsStoredCompile(step))
        {
            return PlainSeedCensorVerdict.Seeds;
        }

        if (step.PlanConfigJson is not { Length: > 0 } json)
        {
            return OpenWithWarning(PlainSeedWarningReason.NoTimeline, "the old-engine compile has no settings to judge the effects it applied");
        }

        try
        {
            RunTimelineStepConfig? config = JsonSerializer.Deserialize<RunTimelineStepConfig>(json, ConfigJson);
            return config?.RegionEffects is { Count: > 0 }
                ? new PlainSeedCensorVerdict(PlainSeedVerdict.HidesPicture, "the run's compile applies region effects the plain seed cannot carry")
                : PlainSeedCensorVerdict.Seeds;
        }
        catch (JsonException)
        {
            return Unreadable("the run's compile settings could not be read");
        }
    }

    /// <summary>
    /// The step as the run had it: the snapshot definition's step of the same order, else the live step (legacy run).
    /// When the two differ in type the order match cannot be trusted, so both are judged.
    /// </summary>
    private static async Task<List<WorkflowStep>> RunStepsAsync(InferenceApiDbContext db, WorkflowStepResult seed, CancellationToken ct)
    {
        WorkflowStep? live = await db.WorkflowSteps.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seed.WorkflowStepId, ct);
        if (live is null)
        {
            return [];
        }

        Guid? snapshotId = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.Id == seed.WorkflowExecutionId)
            .Select(e => e.SnapshotDefinitionId)
            .FirstOrDefaultAsync(ct);
        if (snapshotId is { } id && live.WorkflowDefinitionId != id)
        {
            WorkflowStep? frozen = await db.WorkflowSteps.AsNoTracking()
                .FirstOrDefaultAsync(s => s.WorkflowDefinitionId == id && s.StepOrder == live.StepOrder, ct);
            if (frozen is not null)
            {
                return frozen.StepType == live.StepType ? [frozen] : [frozen, live];
            }
        }

        return [live];
    }

    /// <summary>
    /// The render's manifest drops masks and effects, so the plain seed of an editor render would show the original. A render of
    /// the run timeline is judged on the folded run timeline document (see <see cref="RunTimelineVerdictAsync"/>); a render of a
    /// stored timeline on the document at its pinned revision, or on the current document AND every stored revision when unpinned.
    /// </summary>
    private static async Task<PlainSeedCensorVerdict> RenderedDocumentVerdictAsync(
        InferenceApiDbContext db, Guid projectId, Guid executionId, string? configJson, CancellationToken ct)
    {
        TimelineRenderStepConfig? config;
        try
        {
            config = string.IsNullOrWhiteSpace(configJson)
                ? null
                : JsonSerializer.Deserialize<TimelineRenderStepConfig>(configJson, ConfigJson);
        }
        catch (JsonException)
        {
            return Unreadable("the render's settings could not be read");
        }

        if (config is null)
        {
            return Unreadable("the render's settings could not be read");
        }

        if (config.UseRunTimeline)
        {
            return await RunTimelineVerdictAsync(db, projectId, executionId, ct);
        }

        EditTimelineEntity? timeline = await db.EditTimelines.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == config.EditTimelineId && t.ProjectId == projectId, ct);
        if (timeline is null)
        {
            return OpenWithWarning(PlainSeedWarningReason.TimelineGone, $"the rendered timeline {config.EditTimelineId} was deleted or purged");
        }

        if (config.Revision is null)
        {
            List<string> stored = await db.EditTimelineSnapshots.AsNoTracking()
                .Where(s => s.TimelineId == timeline.Id)
                .Select(s => s.DocumentJson)
                .ToListAsync(ct);
            return Judge(stored.Append(timeline.DocumentJson), "the rendered timeline's stored revisions");
        }

        int revision = config.Revision.Value;
        string? documentJson = revision == timeline.Revision
            ? timeline.DocumentJson
            : await db.EditTimelineSnapshots.AsNoTracking()
                .Where(s => s.TimelineId == timeline.Id && s.Revision == revision)
                .Select(s => s.DocumentJson)
                .FirstOrDefaultAsync(ct);
        return documentJson is null
            ? OpenWithWarning(PlainSeedWarningReason.TimelineGone, $"revision {revision} of the rendered timeline was deleted or purged")
            : Judge([documentJson], "the rendered timeline's document");
    }

    /// <summary>
    /// The folded run timeline the render drew: the head <c>run_timelines</c> document and every stored
    /// <c>run_timeline_snapshots</c> revision. No head for this run is the ABSENCE
    /// <see cref="PlainSeedWarningReason.NotAvailable"/> (open with a warning); a head that exists but cannot be read, and any
    /// stored revision that cannot be read, is <see cref="PlainSeedVerdict.Unreadable"/> and refuses; a document that hides a
    /// mask or a region effect is <see cref="PlainSeedVerdict.HidesPicture"/> and refuses.
    /// </summary>
    private static async Task<PlainSeedCensorVerdict> RunTimelineVerdictAsync(
        InferenceApiDbContext db, Guid projectId, Guid executionId, CancellationToken ct)
    {
        List<string> documents = await db.RunTimelines.AsNoTracking()
            .Where(r => r.ExecutionId == executionId && r.ProjectId == projectId)
            .Select(r => r.DocumentJson)
            .ToListAsync(ct);
        if (documents.Count == 0)
        {
            return OpenWithWarning(PlainSeedWarningReason.NotAvailable, $"the run timeline of run {executionId} is not available");
        }

        List<string> snapshots = await db.RunTimelineSnapshots.AsNoTracking()
            .Where(s => s.ExecutionId == executionId)
            .Select(s => s.DocumentJson)
            .ToListAsync(ct);
        return Judge(documents.Concat(snapshots), $"the run timeline of run {executionId}");
    }

    private static PlainSeedCensorVerdict Judge(IEnumerable<string> documents, string subject)
    {
        bool unreadable = false;
        bool hides = false;
        foreach (string documentJson in documents)
        {
            switch (ReadDocument(documentJson))
            {
                case DocumentVerdict.Hides:
                    hides = true;
                    break;
                case DocumentVerdict.Unreadable:
                    unreadable = true;
                    break;
            }
        }

        if (hides)
        {
            return new PlainSeedCensorVerdict(PlainSeedVerdict.HidesPicture, $"{subject} applies a mask or a region effect the plain seed cannot carry");
        }

        return unreadable
            ? Unreadable($"{subject} could not be read")
            : PlainSeedCensorVerdict.Seeds;
    }

    private enum DocumentVerdict
    {
        Clear,
        Hides,
        Unreadable
    }

    private static DocumentVerdict ReadDocument(string documentJson)
    {
        try
        {
            EditTimeline? document = JsonSerializer.Deserialize<EditTimeline>(documentJson, EditTimelineJson.Options);
            if (document is null || document.Tracks is null)
            {
                return DocumentVerdict.Unreadable;
            }

            // AllTracks covers the top-level tracks and every sequence's tracks (compound and nested clips are flattened by the render).
            return TimelineAssetReferences.AllTracks(document)
                .SelectMany(t => t.Items ?? [])
                .Any(IsCensorShaped)
                ? DocumentVerdict.Hides
                : DocumentVerdict.Clear;
        }
        catch (Exception ex) when (ex is JsonException or NullReferenceException)
        {
            return DocumentVerdict.Unreadable;
        }
    }

    private static PlainSeedCensorVerdict Unreadable(string reason) => new(PlainSeedVerdict.Unreadable, reason);

    private static PlainSeedCensorVerdict OpenWithWarning(PlainSeedWarningReason warning, string reason) =>
        new(PlainSeedVerdict.OpenWithWarning, reason, warning);

    private static bool IsCensorShaped(Item item) => item switch
    {
        MediaClip clip => clip.Mask is not null || clip.RegionEffects is { Count: > 0 } || HasObscuringEffect(clip.Effects),
        AdjustmentClip adjustment => HasObscuringEffect(adjustment.Effects),
        _ => false
    };

    private static bool HasObscuringEffect(IReadOnlyList<ClipEffect>? effects) =>
        effects?.Any(e => e is not null && (e.Type == "blur" || e.Type == "pixelate")) == true;
}

/// <summary>What a plain seed was judged to be.</summary>
public enum PlainSeedVerdict
{
    /// <summary>Every document the seed would draw from was read and hides nothing: the plain seed matches what was shown.</summary>
    Seeds,

    /// <summary>A document that was read hides picture the plain seed cannot carry: refuse.</summary>
    HidesPicture,

    /// <summary>An absence (no settings, deleted timeline, unavailable run timeline): open, with the reason shown.</summary>
    OpenWithWarning,

    /// <summary>A document that EXISTS cannot be read (corrupt or unparseable): a fault, refused.</summary>
    Unreadable
}

/// <summary>The absence that makes a seed open with a warning instead of refusing; the client shows it.</summary>
public enum PlainSeedWarningReason
{
    /// <summary>Not a warning: the seed either matched or was refused.</summary>
    None,

    /// <summary>An old-engine compile whose settings, and so the effects it applied, cannot be judged.</summary>
    NoTimeline,

    /// <summary>The stored timeline (or the pinned revision) the render drew was deleted or purged.</summary>
    TimelineGone,

    /// <summary>The run timeline the render drew is not available for this run.</summary>
    NotAvailable
}

/// <summary>The guard's verdict and the plain reason it logs: why the seed hides picture, what could not be read, or which absence opens it.</summary>
public sealed record PlainSeedCensorVerdict(PlainSeedVerdict Verdict, string Reason, PlainSeedWarningReason Warning = PlainSeedWarningReason.None)
{
    /// <summary>The seeds that hide nothing: the plain seed matches what was shown.</summary>
    public static PlainSeedCensorVerdict Seeds { get; } = new(PlainSeedVerdict.Seeds, string.Empty);

    /// <summary>True for the verdicts that refuse the plain seed: a hidden picture, or a corrupt existing document.</summary>
    public bool Reveals => Verdict is PlainSeedVerdict.HidesPicture or PlainSeedVerdict.Unreadable;

    /// <summary>True when the seed opens although its effects could not be carried over.</summary>
    public bool OpensWithWarning => Verdict == PlainSeedVerdict.OpenWithWarning;

    /// <summary>The reason code the client shows (<c>NoTimeline</c>, <c>TimelineGone</c>, <c>NotAvailable</c>), or null when no warning applies.</summary>
    public string? WarningCode => OpensWithWarning ? Warning.ToString() : null;
}
