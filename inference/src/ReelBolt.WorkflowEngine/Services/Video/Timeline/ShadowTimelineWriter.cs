using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>What the compile resolved, as the translators read it. Every member may be null or empty.</summary>
public sealed record ShadowTimelineInputs(
    VideoEditDecisionOutput? Decision,
    RunTimelineStepConfig Config,
    ColorGradePlanOutput? ColorGrade,
    ResolvedMusic? Music,
    IReadOnlyList<ResolvedSfxCue>? Sfx,
    IReadOnlyList<ResolvedCaptionCue>? Captions,
    IReadOnlyList<ResolvedOverlay>? Overlays,
    IReadOnlyList<ResolvedScreenInsert>? Inserts,
    ITimelineAnchors? Anchors = null,
    IReadOnlyList<ResolvedVoiceoverLine>? Voice = null,
    IReadOnlyList<SeamPlan>? Seams = null,
    IReadOnlyList<IReadOnlyList<string>?>? SpanOrigins = null,
    IReadOnlyList<ResolvedCensorRegion>? Censors = null,
    IReadOnlyList<AnchorMediaOverlay>? MediaOverlays = null,
    IReadOnlyList<AnchorResolvedSpan>? ResolvedSpans = null,
    IReadOnlyList<AnchorReframe>? Reframes = null,
    IReadOnlyList<AnchorRegionEffect>? RegionEffects = null);

/// <summary>Where the shadow is written: the run, the compiling step and its result row.</summary>
public sealed record ShadowTimelineTarget(Guid ExecutionId, Guid ProjectId, Guid StepId, Guid StepResultId);

/// <summary>What one shadow write did (for logs and tests).</summary>
public sealed record ShadowTimelineOutcome(
    int Applied, IReadOnlyList<TimelineActionDrop> Dropped, long Revision, IReadOnlyList<string> Refusals,
    IReadOnlyList<ShadowFamilyDrop>? FamilyDrops = null);

/// <summary>A drop with the translator family that recorded it ("fold" for the fold's own drops, "batch_cap" for the per-batch action cap).</summary>
public sealed record ShadowFamilyDrop(string Family, TimelineActionDrop Drop);

/// <summary>
/// The advisory shadow of a footage run (docs/design/shared-project-engine.md, phase 2): translates what the compile
/// resolved into actions, one batch per family, and commits each through <see cref="IRunTimelineWriter"/> (which folds,
/// validates and stores the snapshot in one transaction). Nothing renders from it, and a failure here is logged and
/// swallowed: it can never fail the compile step.
/// </summary>
public sealed class ShadowTimelineWriter(IRunTimelineWriter writer, ILogger logger, ITimelineFold? fold = null, ITimelineAnchors? anchors = null)
{
    /// <summary>Writes the shadow. Returns null when it failed or had nothing to write; never throws except for cancellation.</summary>
    public async Task<ShadowTimelineOutcome?> WriteAsync(ShadowTimelineTarget target, ShadowTimelineInputs inputs, CancellationToken ct,
        IReadOnlyList<ShadowFamily>? families = null)
    {
        try
        {
            TranslatorAuthor author = new(target.StepId);
            (string Family, TranslationResult Result)[] translated =
                [.. (families ?? ShadowTimelineFamilies.All).Select(f => (f.Name, f.Translate(author, inputs)))];

            if (translated.All(f => f.Result.Actions.Count == 0 && f.Result.Dropped.Count == 0))
                return null;

            EditTimelineSettings? settings = anchors?.Settings;
            EditTimeline seed = SeedTimeline(target, settings);
            RunTimelineHead? head = await writer.EnsureAsync(target.ExecutionId, SeedDocument(target, settings), ct);
            if (head is null) return null;
            EditTimeline baseDocument = JsonSerializer.Deserialize<EditTimeline>(head.DocumentJson, EditTimelineJson.Options) ?? seed;
            List<TimelineActionDrop> dropped = [];
            List<ShadowFamilyDrop> familyDrops = [];
            List<string> refusals = [];
            List<TimelineAction> surviving = [];

            // Each family joins only if the document with it (and the families before it) still validates; a family that does
            // not is dropped whole with a typed reason, never allowed to refuse the others.
            long sequence = 0;
            List<TimelineBatch> accepted = [];
            TimelineFoldResult? last = null;
            foreach ((string family, TranslationResult result) in translated)
            {
                dropped.AddRange(result.Dropped);
                familyDrops.AddRange(result.Dropped.Select(d => new ShadowFamilyDrop(family, d)));
                if (result.Actions.Count == 0) continue;

                if (fold is null)
                {
                    surviving.AddRange(result.Actions);
                    continue;
                }

                List<TimelineBatch> candidate =
                [
                    .. accepted,
                    new TimelineBatch(
                        Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
                        TimelineBatchMode.Replace, sequence, sequence + 1, TimelineCompilerRevision.Current, sequence, result.Actions)
                ];
                TimelineFoldResult folded = fold.Fold(baseDocument, candidate);
                ValidationResult validation = EditTimelineValidator.Validate(
                    folded.Document,
                    new EditTimelineValidationContext(
                        target.ProjectId, AssetDurations(seed, anchors), Owners(anchors, AssetRefKind.ProjectFile, target.ProjectId),
                        Owners(anchors, AssetRefKind.StepResult, target.ProjectId), SegmentationTrackIds: anchors?.SegmentationTracks()));
                if (folded.Refusal is not null || !validation.IsValid)
                {
                    string why = $"{family}: " + (folded.Refusal?.ToString() ?? string.Join("; ", validation.Violations.Take(3).Select(v => $"{v.Path}: {v.Message}")));
                    refusals.Add(why);
                    logger.LogWarning("Shadow timeline family dropped for execution {ExecutionId}: {Why}", target.ExecutionId, why);
                    dropped.AddRange(TimelineItemKeys.KeysFor(result.Actions).Select(k => new TimelineActionDrop(k, TimelineDropReason.SettingRejected)));
                    continue;
                }

                accepted = candidate;
                last = folded;
                sequence++;
                surviving.AddRange(result.Actions);
            }

            if (last is not null)
            {
                dropped.AddRange(last.Dropped);
                familyDrops.AddRange(last.Dropped.Select(d => new ShadowFamilyDrop("fold", d)));
            }
            if (surviving.Count == 0) return new ShadowTimelineOutcome(0, Distinct(dropped), 0, refusals, familyDrops);

            if (surviving.Count > TimelineCommitRequest.MaxActionsPerBatch)
            {
                var capped = TimelineItemKeys.KeysFor(surviving)
                    .Skip(TimelineCommitRequest.MaxActionsPerBatch)
                    .Select(k => new TimelineActionDrop(k, TimelineDropReason.PartMissing)).ToList();
                dropped.AddRange(capped);
                familyDrops.AddRange(capped.Select(d => new ShadowFamilyDrop("batch_cap", d)));
                surviving = [.. surviving.Take(TimelineCommitRequest.MaxActionsPerBatch)];
            }

            // ONE Replace batch per compile, keyed to the workflow step: a retry of the step replaces it instead of stacking.
            TimelineCommitResult commit = await writer.CommitAsync(
                new TimelineCommitRequest(
                    target.ExecutionId, target.StepResultId, null, null, null, null, null,
                    TimelineBatchMode.Replace, head.Revision, surviving, WorkflowStepId: target.StepId)
                { Anchors = anchors }, ct);
            dropped.AddRange(commit.Dropped);
            familyDrops.AddRange(commit.Dropped.Select(d => new ShadowFamilyDrop("fold", d)));
            if (!commit.Ok)
            {
                string why = $"commit: {commit.Refusal}" + (commit.Violations is { Count: > 0 } v ? " (" + string.Join("; ", v.Take(3)) + ")" : "");
                refusals.Add(why);
                logger.LogWarning("Shadow timeline batch refused for execution {ExecutionId}: {Why}", target.ExecutionId, why);
                return new ShadowTimelineOutcome(0, Distinct(dropped), commit.Revision, refusals, familyDrops);
            }

            return new ShadowTimelineOutcome(commit.Applied.Count, Distinct(dropped), commit.Revision, refusals, familyDrops);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Shadow timeline write failed for execution {ExecutionId}; the compile is unaffected", target.ExecutionId);
            return null;
        }
    }

    private static IReadOnlyList<TimelineActionDrop> Distinct(IEnumerable<TimelineActionDrop> drops) =>
        [.. drops.DistinctBy(d => (d.Id, d.Reason))];

    /// <summary>The empty document the shadow starts from (the fold lays the run's content onto it).</summary>
    internal static string SeedDocument(ShadowTimelineTarget target, EditTimelineSettings? settings = null) =>
        JsonSerializer.Serialize(SeedTimeline(target, settings), EditTimelineJson.Options);

    internal static EditTimeline SeedTimeline(ShadowTimelineTarget target, EditTimelineSettings? settings = null) =>
        new(
            target.ExecutionId, target.ProjectId, RunTimelineCensorGuard.RunTimelineDocumentName,
            settings ?? new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [], []);

    /// <summary>The validator's duration table: the artifact's files at the document's frame rate.</summary>
    internal static Dictionary<AssetRef, long> AssetDurations(EditTimeline document, ITimelineAnchors? anchors)
    {
        double fps = document.Settings.Rate.Num / (double)document.Settings.Rate.Den;
        Dictionary<AssetRef, long> durations = [];
        foreach (AnchorAsset a in anchors?.KnownAssets ?? [])
        {
            if (a.DurationSec is { } sec) durations[a.Ref] = (long)Math.Floor(sec * fps);
        }

        return durations;
    }

    /// <summary>The validator's ownership table: every known file of the kind belongs to the run's project.</summary>
    internal static Dictionary<Guid, Guid> Owners(ITimelineAnchors? anchors, AssetRefKind kind, Guid projectId)
    {
        Dictionary<Guid, Guid> owners = [];
        foreach (AnchorAsset a in anchors?.KnownAssets ?? [])
        {
            Guid? id = kind == AssetRefKind.ProjectFile ? a.Ref.ProjectFileId : a.Ref.StepResultId;
            if (a.Ref.Kind == kind && id is { } g) owners[g] = projectId;
        }

        return owners;
    }
}
