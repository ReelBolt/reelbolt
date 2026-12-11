using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Review;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;

namespace ReelBolt.WorkflowEngine.Execution;

/// <summary>The promo run timeline of a run on the new engine could not be written; the step fails with <see cref="Code"/>.</summary>
public sealed class PromoShadowTimelineException(string message, Exception? inner = null, string? userMessage = null) : Exception(message, inner)
{
    /// <summary>What the step shows: a transient write failure says to try again; a deterministic drop says what cannot be held.</summary>
    public string UserMessage { get; } = userMessage ?? "The run timeline could not be written, and the film is rendered from it. Try the run again.";

    public const string Code = "RENDER_NOT_WRITTEN";

    /// <summary>The code of a deterministic drop: the part of the promo the run timeline cannot hold.</summary>
    public const string PartUnplaceableCode = "RENDER_PART_UNPLACEABLE";

    /// <summary>True for a deterministic drop (a message was given), false for a write that failed.</summary>
    public bool IsUnplaceable { get; } = userMessage is not null;
}

/// <summary>Records the promo chain's finished run on the run timeline: required on the new engine, otherwise off.</summary>
public interface IPromoShadowTimeline
{
    Task RecordAsync(StepExecutionContext context, CancellationToken ct);
}

/// <summary>
/// The promo-side shadow writer: it writes only for a run on the new engine, whose film renders from it, so a failure throws
/// <see cref="PromoShadowTimelineException"/> there. Called at the chain's final step.
/// </summary>
public sealed class PromoShadowTimelineWriter(
    IServiceScopeFactory scopes,
    ILogger<PromoShadowTimelineWriter> logger) : IPromoShadowTimeline
{
    private static readonly HashSet<TimelineLane> Writable =
        [TimelineLane.Script, TimelineLane.Direction, TimelineLane.Voice, TimelineLane.Composition];

    public async Task RecordAsync(StepExecutionContext context, CancellationToken ct)
    {
        // Written only for a run on the new engine (its snapshot renders the run timeline), where it is required.
        if (!ReelBolt.Shared.Workflows.ChangeRequests.StepChangeCapabilities.RunsOnNewEngine(context.AllSteps))
            return;
        // Only the promo chain has a promo plan to record: a recipe with no scriptwriter and author (the languages dub, whose review ends its chain)
        // has none, and its film is a render of the run timeline its compile wrote.
        if (!IsPromoChain(context))
            return;
        try
        {
            using IServiceScope scope = scopes.CreateScope();
            (Guid? film, double? filmSec) = await FilmAsync(scope.ServiceProvider, context, ct);
            IReadOnlyList<PromoVoiceLine> voiceLines = await RegisterVoiceFilesAsync(scope.ServiceProvider, context, ct);
            PromoShadowPlan? plan = BuildPlan(context, filmSec is > 0 ? film : null, voiceLines);
            if (plan is null || plan.Actions.Count == 0)
                throw new PromoShadowTimelineException("The promo plan has nothing to write.");
            CheckFold(context, plan, film, filmSec, voiceLines);

            IRunTimelineWriter? writer = scope.ServiceProvider.GetService<IRunTimelineWriter>();
            if (writer is null)
                throw new PromoShadowTimelineException("No run timeline writer is available.");

            ShadowTimelineTarget target = new(context.Execution.Id, context.Execution.ProjectId, context.Step.Id, context.StepResultId);
            RunTimelineHead head = await writer.EnsureAsync(context.Execution.Id, ShadowTimelineWriter.SeedDocument(target), ct);
            await CommitRecordAsync(writer, context.Execution.Id, RecordId(context.Execution.Id, context.Step.Id), plan.Actions, head.Revision, logger, ct, filmProbed: filmSec is > 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PromoShadowTimelineException)
        {
            logger.LogWarning(ex, "Promo shadow timeline for execution {ExecutionId} was not recorded", context.Execution.Id);
            throw new PromoShadowTimelineException("The promo run timeline could not be written.", ex);
        }
    }

    /// <summary>
    /// The id the promo's own batches are filed under: fixed for the run and the review step, so a re-record finds the earlier one, and apart
    /// from the step result the reviewer's notes are filed under, so taking a record back never takes a note with it.
    /// </summary>
    public static Guid RecordId(Guid executionId, Guid reviewStepId)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"promo-shadow:{executionId:N}:{reviewStepId:N}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Takes back the earlier record (a retry re-records, and an earlier plan may have had more runs), then commits the plan IN PLAN ORDER, split
    /// only where the author changes (or a run reaches the per-batch cap), so the folded document is the one the whole plan folds to as a single
    /// batch: each scene is resized by its voice line before the next scene starts. The store refuses a batch of mixed authors, and one Replace slot
    /// holds one batch per step, so each run takes its own loop slot. A refused run takes back what the earlier runs wrote: a record is whole or
    /// absent, never half-written. Anything that cannot be written throws <see cref="PromoShadowTimelineException"/>.
    /// </summary>
    public static async Task CommitRecordAsync(
        IRunTimelineWriter writer, Guid executionId, Guid recordId, IReadOnlyList<TimelineAction> actions, long headRevision, ILogger logger, CancellationToken ct,
        bool filmProbed = true)
    {
        TimelineSupersedeResult earlier = await writer.SupersedeAsync(executionId, recordId, ct);
        if (earlier.Outcome == TimelineSupersedeOutcome.Refused)
            throw new PromoShadowTimelineException("The earlier promo record could not be taken back.");
        long revision = earlier.Outcome == TimelineSupersedeOutcome.Superseded ? earlier.Revision : headRevision;
        int slot = 0;
        foreach (IReadOnlyList<TimelineAction> run in ByAuthor(actions))
        {
            TimelineCommitResult result = await writer.CommitAsync(RequestFor(executionId, recordId, slot, run, revision), ct);
            logger.LogInformation("Promo shadow timeline for execution {ExecutionId}: slot={Slot} author={Author} ok={Ok} applied={Applied} dropped={Dropped}",
                executionId, slot, run[0].AuthorStep, result.Ok, result.Applied.Count, result.Dropped.Count);
            if (!result.Ok || result.Dropped.Count > 0)
            {
                logger.LogWarning("Promo shadow timeline for execution {ExecutionId} not written whole at slot {Slot}: {Refusal}, dropped {Dropped}", executionId, slot, result.Refusal, result.Dropped.Count);
                if (slot > 0)
                    await writer.SupersedeAsync(executionId, recordId, ct);
                throw new PromoShadowTimelineException(
                    "The run timeline refused the promo plan.",
                    // A drop caused only by a file that was not registered, or by a film that was not probed, is a failed write (try again); any
                    // other drop is deterministic: the edit cannot be rendered, and the step is not charged.
                    userMessage: result.Ok && !TransientDrops(result.Dropped, filmProbed)
                        ? "This edit could not be rendered. This step was not charged."
                        : null);
            }

            revision = result.Revision;
            slot++;
        }
    }

    private static bool TransientDrops(IReadOnlyList<TimelineActionDrop> dropped, bool filmProbed) =>
        !filmProbed || dropped.All(d => d.Reason == TimelineDropReason.VoiceLineUnregistered);

    /// <summary>
    /// Splits a plan into runs of CONSECUTIVE actions of one author step, in plan order (so folding the runs one after the other gives the
    /// same document as folding the plan as one batch). A run longer than the per-batch maximum continues in a further run: nothing is dropped.
    /// </summary>
    public static IEnumerable<IReadOnlyList<TimelineAction>> ByAuthor(IReadOnlyList<TimelineAction> actions)
    {
        List<TimelineAction> run = [];
        foreach (TimelineAction a in actions)
        {
            if (run.Count > 0 && (run[^1].AuthorStep != a.AuthorStep || run.Count >= TimelineCommitRequest.MaxActionsPerBatch))
            {
                yield return run;
                run = [];
            }

            run.Add(a);
        }

        if (run.Count > 0)
            yield return run;
    }

    /// <summary>The Replace request of one run: keyed to its author step and to its own loop slot (a retry replaces slot by slot).</summary>
    public static TimelineCommitRequest RequestFor(Guid executionId, Guid stepResultId, int slot, IReadOnlyList<TimelineAction> run, long baseRevision) =>
        new(executionId, stepResultId, null, null, slot, null, null, TimelineBatchMode.Replace, baseRevision, run, Writable, run[0].AuthorStep);

    /// <summary>
    /// True when the run's steps hold the promo chain's scriptwriter and author: the only recipes that have a promo plan. A covered promo
    /// that lost either is refused by name at run start (<c>NewEngine.Assess</c>), so a recipe that is not a promo is the only one this skips.
    /// </summary>
    public static bool IsPromoChain(StepExecutionContext context) =>
        Find(context, AgentType.ScriptwriterAgent) is not null && Find(context, AgentType.AuthorAgent) is not null;

    /// <summary>The plan of the finished run, or null when the run is not a promo chain (no scriptwriter or no author).</summary>
    public static PromoShadowPlan? BuildPlan(StepExecutionContext context, Guid? filmStepResult = null, IReadOnlyList<PromoVoiceLine>? registeredLines = null)
    {
        WorkflowStep? script = Find(context, AgentType.ScriptwriterAgent);
        WorkflowStep? author = Find(context, AgentType.AuthorAgent);
        if (script is null || author is null)
            return null;
        WorkflowStep? director = Find(context, AgentType.DirectorAgent);
        WorkflowStep? voice = context.AllSteps.Where(s => s.StepType == StepType.Voiceover).OrderByDescending(s => s.StepOrder).FirstOrDefault();

        string? scriptOutput = OutputOf(context, script);
        if (scriptOutput is null)
            return null;
        return PromoShadowTranslator.Translate(
            scriptOutput,
            director is null ? null : OutputOf(context, director),
            registeredLines ?? (voice is null ? [] : ReadVoiceLines(OutputOf(context, voice))),
            PromoSceneLength.Medium,
            Source(script),
            director is null ? null : Source(director),
            voice is null ? null : Source(voice),
            Source(author),
            filmStepResult);
    }

    /// <summary>
    /// The composition render's step result and its length, probed by the first-party ffprobe path (the same probe the review
    /// loop's length gate uses). Null when there is no database, no playable film or no probe.
    /// </summary>
    private async Task<(Guid? Result, double? Sec)> FilmAsync(IServiceProvider services, StepExecutionContext context, CancellationToken ct)
    {
        WorkflowEngineDbContext? db = services.GetService<WorkflowEngineDbContext>();
        VisualCheckSource? source = ReviewFilmResolver.Resolve(context);
        WorkflowStep? step = source is null ? null : context.AllSteps.FirstOrDefault(s => s.StepOrder == source.StepOrder);
        if (db is null || step is null)
            return (null, null);
        Guid execution = context.Execution.Id;
        Guid? result = await db.WorkflowStepResults
            .Where(r => r.WorkflowExecutionId == execution && r.WorkflowStepId == step.Id && r.Status == StepStatus.Completed && r.SupersededAt == null)
            .OrderByDescending(r => r.ExecutedAt)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(ct);
        IReviewFilmDurationProbe? probe = FfmpegReviewFilmDurationProbe.TryCreate(services);
        double? sec = result is null || probe is null ? null : await probe.ProbeDurationSecAsync(context, source!, ct);
        return (result, sec);
    }

    /// <summary>
    /// The Voiceover step's lines, each with its own stored file registered as a project file (found by storage key when it already is one),
    /// so a clip names exactly that line's audio. A line whose file cannot be registered comes back without a file id and gets no clip.
    /// </summary>
    internal async Task<IReadOnlyList<PromoVoiceLine>> RegisterVoiceFilesAsync(IServiceProvider services, StepExecutionContext context, CancellationToken ct)
    {
        WorkflowStep? voice = context.AllSteps.Where(s => s.StepType == StepType.Voiceover).OrderByDescending(s => s.StepOrder).FirstOrDefault();
        IReadOnlyList<PromoVoiceLine> lines = voice is null ? [] : ReadVoiceLines(OutputOf(context, voice));
        IPromoVoiceFiles? files = services.GetService<IPromoVoiceFiles>();
        if (files is null)
            return lines;

        List<PromoVoiceLine> result = [];
        foreach (PromoVoiceLine line in lines)
        {
            if (!line.Spoken || string.IsNullOrWhiteSpace(line.StorageKey))
            {
                result.Add(line);
                continue;
            }

            try
            {
                result.Add(line with { ProjectFileId = await files.RegisterAsync(context.Execution.ProjectId, line.StorageKey, $"{line.LineId}.wav", ct) });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Promo shadow: voice line {LineId} could not be registered as a project file", line.LineId);
                result.Add(line);
            }
        }

        return result;
    }

    /// <summary>The shadow's own check (as the footage shadow does): folds the plan onto a seed and logs what dropped or did not validate.</summary>
    private void CheckFold(StepExecutionContext context, PromoShadowPlan plan, Guid? film, double? filmSec, IReadOnlyList<PromoVoiceLine> voiceLines)
    {
        PromoAnchors anchors = new();
        if (film is { } f)
            anchors.WithFilm(f, filmSec);
        anchors.WithVoice(voiceLines);

        ShadowTimelineTarget target = new(context.Execution.Id, context.Execution.ProjectId, context.Step.Id, context.StepResultId);
        EditTimeline seed = ShadowTimelineWriter.SeedTimeline(target);
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, TimelineCompilerRevision.Current, 0, [.. plan.Actions]);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
        ValidationResult validation = EditTimelineValidator.Validate(
            folded.Document,
            new EditTimelineValidationContext(
                target.ProjectId, ShadowTimelineWriter.AssetDurations(folded.Document, anchors),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.ProjectFile, target.ProjectId),
                ShadowTimelineWriter.Owners(anchors, AssetRefKind.StepResult, target.ProjectId)));
        logger.LogInformation(
            "Promo shadow fold for execution {ExecutionId}: applied={Applied} dropped={Dropped} valid={Valid}",
            target.ExecutionId, folded.Applied.Count, folded.Dropped.Count, validation.IsValid);
    }

    private static WorkflowStep? Find(StepExecutionContext c, AgentType type) =>
        c.AllSteps.Where(s => s.AgentDefinition?.AgentType == type && s.StepType == StepType.Agent)
            .OrderByDescending(s => s.StepOrder).FirstOrDefault();

    private static PromoShadowSource Source(WorkflowStep s) =>
        new(s.Id, s.AgentDefinition?.Name ?? s.Label ?? s.StepType.ToString());

    private static string? OutputOf(StepExecutionContext c, WorkflowStep s) =>
        c.StepOutputHistory.LastOrDefault(h => h.StepOrder == s.StepOrder)?.Output;

    internal static IReadOnlyList<PromoVoiceLine> ReadVoiceLines(string? outputJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(outputJson ?? "{}");
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("view", out JsonElement view) || view.ValueKind != JsonValueKind.Object
                || !view.TryGetProperty("lines", out JsonElement lines) || lines.ValueKind != JsonValueKind.Array)
                return [];
            List<PromoVoiceLine> result = [];
            foreach (JsonElement l in lines.EnumerateArray())
            {
                if (l.ValueKind != JsonValueKind.Object || !l.TryGetProperty("id", out JsonElement id) || id.ValueKind != JsonValueKind.String
                    || PromoShadowTranslator.SafeId(id.GetString()) is not { } lineId)
                    continue;
                // Every line keeps its place (a failed or skipped one is not spoken); the translator pairs lines to scenes first.
                bool ok = l.TryGetProperty("status", out JsonElement st) && st.ValueKind == JsonValueKind.String && st.GetString() == "ok";
                double sec = ok && l.TryGetProperty("durationSec", out JsonElement d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
                string? key = ok && l.TryGetProperty("storageKey", out JsonElement k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                result.Add(new PromoVoiceLine(lineId, sec, key, null, ok));
            }

            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>Makes a voice line's stored audio a project file (found by storage key when it already is one) and says which.</summary>
public interface IPromoVoiceFiles
{
    Task<Guid?> RegisterAsync(Guid projectId, string storageKey, string fileName, CancellationToken ct);
}

/// <summary>The engine's registration path (<see cref="IProjectFileWorkspace.RegisterStoredObjectAsync"/>), with no duplicate row for a key that is already a file.</summary>
public sealed class PromoVoiceFiles(IServiceScopeFactory scopes) : IPromoVoiceFiles
{
    public async Task<Guid?> RegisterAsync(Guid projectId, string storageKey, string fileName, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        Guid? existing = await db.ProjectFiles
            .Where(f => f.ProjectId == projectId && f.StorageKey == storageKey)
            .Select(f => (Guid?)f.Id)
            .FirstOrDefaultAsync(ct);
        if (existing is not null)
            return existing;
        IProjectFileWorkspace workspace = scope.ServiceProvider.GetRequiredService<IProjectFileWorkspace>();
        return (await workspace.RegisterStoredObjectAsync(
            projectId, storageKey, fileName, "audio/wav", 0, SummaryStatus.Done, FileIndexingStatus.NotIndexed, ct, category: "agentFiles")).Id;
    }
}
