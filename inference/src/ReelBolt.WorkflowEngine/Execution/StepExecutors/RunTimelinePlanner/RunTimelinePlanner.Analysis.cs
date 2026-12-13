using ReelBolt.WorkflowEngine.Services.Voiceover;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using HdrToneMap = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.HdrToneMap;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Silence;
using CameraProfileStage = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.CameraProfileStage;
using FfmpegCameraProfileCapability = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.FfmpegCameraProfileCapability;
using TimelinePrimitives = ReelBolt.Shared.Editing.TimelinePrimitives;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

public partial class RunTimelinePlanner
{
    // ---------------------------------------------------------------------
    // Analysis artifact / decision / source resolution
    // ---------------------------------------------------------------------

    /// <summary>The analysis result whose artifact this compile resolved: the config's own id, or the newest completed VideoAnalyze result at the config's step order in this run.</summary>
    private async Task<Guid?> ResolveAnalysisStepResultIdAsync(StepExecutionContext context, RunTimelineStepConfig config)
    {
        using IServiceScope scope = _scopeFactory.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        if (config.AnalysisStepResultId is { } named)
        {
            WorkflowStepResult? result = await db.WorkflowStepResults.AsNoTracking()
                .Include(r => r.WorkflowExecution)
                .Include(r => r.WorkflowStep)
                .FirstOrDefaultAsync(r => r.Id == named, context.CancellationToken);
            if (result is null
                || result.WorkflowExecution.ProjectId != context.Execution.ProjectId
                || result.WorkflowStep is not { StepType: StepType.VideoAnalyze }
                || result.Status != StepStatus.Completed
                || result.SupersededAt is not null
                || string.IsNullOrWhiteSpace(result.ArtifactStorageKey))
                return null;
            if (await ProjectQuarantineState.ResultPredatesAsync(
                    db, context.Execution.ProjectId, result.ExecutedAt, result.WorkflowExecution.FirstStartedAt,
                    context.CancellationToken, result.SupersededAt))
                return null;
            return named;
        }

        return await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecutionId == context.Execution.Id
                && r.WorkflowStep.StepOrder == config.AnalysisStepOrder
                && r.WorkflowStep.StepType == StepType.VideoAnalyze
                && r.Status == StepStatus.Completed
                && r.SupersededAt == null
                && r.ArtifactStorageKey != null)
            .OrderByDescending(r => r.ExecutedAt)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(context.CancellationToken);
    }

    private async Task<(string? Key, string? Error)> ResolveAnalysisArtifactKeyAsync(
        StepExecutionContext context, RunTimelineStepConfig config)
    {
        if (config.AnalysisStepResultId.HasValue)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

            WorkflowStepResult? result = await db.WorkflowStepResults
                .Include(r => r.WorkflowExecution)
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == config.AnalysisStepResultId.Value, context.CancellationToken);

            if (result is null)
                return (null, $"AnalysisStepResultId '{config.AnalysisStepResultId.Value}' was not found.");

            // R23: this is an authorization boundary, not merely a lookup — a cross-execution
            // reference must never be allowed to read another project's analysis artifact.
            if (result.WorkflowExecution.ProjectId != context.Execution.ProjectId)
            {
                _logger.LogWarning(
                    "Run timeline step {StepOrder}: AnalysisStepResultId {ResultId} belongs to project {OtherProject}, " +
                    "not the current execution's project {ProjectId}; refusing to resolve.",
                    context.Step.StepOrder, config.AnalysisStepResultId.Value, result.WorkflowExecution.ProjectId,
                    context.Execution.ProjectId);
                return (null, $"AnalysisStepResultId '{config.AnalysisStepResultId.Value}' does not belong to this project.");
            }

            if (await ProjectQuarantineState.ResultPredatesAsync(
                    db, context.Execution.ProjectId, result.ExecutedAt, result.WorkflowExecution.FirstStartedAt, context.CancellationToken, result.SupersededAt))
                return (null, $"AnalysisStepResultId '{config.AnalysisStepResultId.Value}' was not found.");

            return string.IsNullOrWhiteSpace(result.ArtifactStorageKey)
                ? (null, $"AnalysisStepResultId '{config.AnalysisStepResultId.Value}' has no ArtifactStorageKey.")
                : (result.ArtifactStorageKey, null);
        }

        // LastOrDefault, not FirstOrDefault: after a ReviewLoop loop-back re-executes an earlier
        // step, StepOutputHistory can (absent the executor's own pruning, kept here as
        // belt-and-braces) hold two entries for the same StepOrder — the stale first-iteration
        // one and the fresh one. An explicit step-order reference must always resolve to that
        // step's MOST RECENT output.
        StepOutputHistoryEntry? entry = context.StepOutputHistory
            .LastOrDefault(h => h.StepOrder == config.AnalysisStepOrder);

        return entry is null || string.IsNullOrWhiteSpace(entry.ArtifactStorageKey)
            ? (null, $"Step {config.AnalysisStepOrder} in this execution did not produce an ArtifactStorageKey.")
            : (entry.ArtifactStorageKey, null);
    }

    /// <summary>
    /// Resolves an <see cref="ExtractInputRef"/> (<c>Previous</c>/<c>Step</c> only) to the raw
    /// JSON output of that step. Generic over WHICH input it is resolving — used unchanged for
    /// <see cref="RunTimelineStepConfig.Decision"/> (via the <paramref name="label"/> default,
    /// preserving this method's exact prior signature/behavior for that caller) and, with
    /// <paramref name="label"/> set to <c>"GraphicsPlan"</c>, for
    /// <see cref="RunTimelineStepConfig.GraphicsPlan"/> (Phase 3) as well.
    /// </summary>
    internal static (string? Json, string? Error) ResolveDecisionJson(
        StepExecutionContext context, ExtractInputRef decisionRef, string label = "Decision")
    {
        string? content = decisionRef.From switch
        {
            ExtractInputSource.Previous => context.StepOutputHistory
                .LastOrDefault(h => !string.IsNullOrWhiteSpace(h.Output))?.Output,
            // LastOrDefault, not FirstOrDefault — see the identical rationale on
            // ResolveAnalysisArtifactKeyAsync's StepOutputHistory lookup above: a loop-back can
            // leave a stale duplicate StepOrder entry in history, and an explicit step-order
            // reference must resolve to the freshest one.
            ExtractInputSource.Step => decisionRef.StepOrder.HasValue
                ? context.StepOutputHistory.LastOrDefault(h => h.StepOrder == decisionRef.StepOrder.Value)?.Output
                : null,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(content))
            return (null, $"{label} input resolved to empty content.");

        // The stored step output is the agent's raw completion text, not a re-serialized clean
        // JSON value — a reasoning-capable model can (and, observed live against a real vLLM/Qwen3
        // deployment, does) emit valid JSON and then keep going: trailing prose, a stray markdown
        // fence, or — the exact case that broke this — leaked tool-call-closing-tag tokens
        // (`</invoke>...</tool_call>`) after the JSON object, once the agent has any tools bound.
        // A bare JsonSerializer.Deserialize<T> over the whole string chokes on that trailing
        // content even though the JSON itself is perfectly valid, so extract just the balanced
        // {...} object first and ignore everything outside it.
        // Uses the LAST balanced object, not the first (ExtractJsonObject) — also observed live:
        // VideoStoryEditor's own chain-of-thought reasoning routinely contains small, complete,
        // informal brace-pair notation ("{s0,s0}") thousands of characters before the real final
        // decision JSON, which ExtractJsonObject's first-match strategy would latch onto instead
        // of the real answer. See RobustJsonExtractor.ExtractLastJsonObject's doc comment.
        string? extracted = RobustJsonExtractor.ExtractLastJsonObject(content);
        return extracted is null
            ? (null, $"{label} input did not contain a recognizable JSON object.")
            : (extracted, null);
    }

    /// <summary>
    /// Deserializes a Decision/GraphicsPlan/ColorGradePlan/MusicPlan/SfxPlan JSON object, falling
    /// back to <see cref="RobustJsonExtractor.NormalizeQuotedStrings"/> and retrying once if the
    /// strict parse fails. Needed because <see cref="ResolveDecisionJson"/>'s own prose/fence
    /// stripping (<see cref="RobustJsonExtractor.ExtractJsonObject"/>) only strips what surrounds a
    /// balanced <c>{...}</c> object — it never repairs single-quoted, Python-dict-style content
    /// INSIDE it, the exact near-miss-JSON failure mode <see cref="VisionShotCaptioner"/> already
    /// guards against for vision captions, observed live here from a story-editor decision instead.
    /// Rethrows the original <see cref="JsonException"/> (preserving every existing call site's own
    /// catch/degrade behavior unchanged) when normalization can't help either.
    /// </summary>
    internal static T? DeserializeWithQuoteFallback<T>(string json, JsonSerializerOptions options) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, options);
        }
        catch (JsonException)
        {
            string? normalized = RobustJsonExtractor.NormalizeQuotedStrings(json);
            if (normalized is null)
            {
                throw;
            }

            return JsonSerializer.Deserialize<T>(normalized, options);
        }
    }

    /// <summary>
    /// The source video is whatever the referenced VideoAnalyze step actually analyzed —
    /// <see cref="RunTimelineStepConfig"/> does not carry its own <see cref="VideoSourceRef"/>
    /// so as not to duplicate (and risk drifting from) the analyze step's own config. This reads
    /// that step's <c>VideoAnalyzeConfigJson.Source</c> and resolves it exactly the way
    /// <c>VideoAnalyzeStepExecutor</c> would have resolved it itself. This matters most for
    /// <see cref="VideoSourceKind.ProjectFile"/> (an uploaded video with no prior step output at
    /// all): a naive "search StepOutputHistory for any OutputStorageKey" heuristic can never
    /// resolve that case, since a ProjectFile source is never represented as a step output.
    /// </summary>
    private async Task<(string? Key, string? Error)> ResolveSourceStorageKeyAsync(
        StepExecutionContext context, RunTimelineStepConfig config)
    {
        VideoAnalyzeStepConfig? analyzeConfig;
        List<StepOutputHistoryEntry>? historyBeforeAnalyzeStep = null;

        if (config.AnalysisStepResultId.HasValue)
        {
            // Cross-execution reference (R23-scoped): the analyze step's definition lives in
            // workflow_steps, which persists independently of any one execution, so it can still
            // be read even though context.AllSteps only covers the CURRENT execution's workflow.
            using IServiceScope scope = _scopeFactory.CreateScope();
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

            WorkflowStepResult? result = await db.WorkflowStepResults
                .Include(r => r.WorkflowExecution)
                .Include(r => r.WorkflowStep)
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == config.AnalysisStepResultId.Value, context.CancellationToken);

            if (result is null || result.WorkflowExecution.ProjectId != context.Execution.ProjectId)
            {
                // Already validated (and logged) by ResolveAnalysisArtifactKeyAsync above, which
                // runs first and would have failed the step before reaching here in practice.
                return (null, $"AnalysisStepResultId '{config.AnalysisStepResultId.Value}' could not be resolved.");
            }

            analyzeConfig = DeserializeAnalyzeConfig(result.WorkflowStep?.VideoAnalyzeConfigJson);
            // Cross-execution StepOutput/PreviousStepOutput resolution would require walking the
            // OTHER execution's step-output history, which this executor does not have loaded.
            // Rather than guess, only ProjectFile (self-contained; no execution history needed)
            // is supported cross-execution; other kinds fail with an explicit diagnostic below.
        }
        else
        {
            WorkflowStep? analyzeStep = context.AllSteps.FirstOrDefault(s => s.StepOrder == config.AnalysisStepOrder);
            if (analyzeStep is null)
                return (null, $"Step {config.AnalysisStepOrder} (expected to be the VideoAnalyze step) was not found in this workflow.");

            analyzeConfig = DeserializeAnalyzeConfig(analyzeStep.VideoAnalyzeConfigJson);
            historyBeforeAnalyzeStep = context.StepOutputHistory
                .Where(h => h.StepOrder < config.AnalysisStepOrder)
                .ToList();
        }

        if (analyzeConfig is null)
        {
            return (null,
                $"Step {config.AnalysisStepOrder}'s VideoAnalyzeConfigJson is missing or invalid; cannot determine the source video to compile.");
        }

        VideoSourceRef source = analyzeConfig.Source;
        switch (source.Kind)
        {
            case VideoSourceKind.ProjectFile:
                {
                    if (!source.ProjectFileId.HasValue)
                        return (null, "The analyze step's Source=ProjectFile has no ProjectFileId.");

                    IReadOnlyList<ProjectWorkspaceFile> files =
                        await _workspace.ListFilesAsync(context.Execution.ProjectId, context.CancellationToken);
                    ProjectWorkspaceFile? file = files.FirstOrDefault(f => f.Id == source.ProjectFileId.Value);
                    return file is null
                        ? (null, $"ProjectFile '{source.ProjectFileId.Value}' was not found in this project.")
                        : (file.StorageKey, null);
                }

            case VideoSourceKind.StepOutput:
                {
                    if (historyBeforeAnalyzeStep is null)
                        return (null, "Cross-execution AnalysisStepResultId with Source=StepOutput is not supported; use ProjectFile for cross-execution recompiles.");
                    if (!source.StepOrder.HasValue)
                        return (null, "The analyze step's Source=StepOutput has no StepOrder.");

                    StepOutputHistoryEntry? entry = historyBeforeAnalyzeStep
                        .FirstOrDefault(h => h.StepOrder == source.StepOrder.Value);
                    return entry is null || string.IsNullOrWhiteSpace(entry.OutputStorageKey)
                        ? (null, $"Step {source.StepOrder.Value} did not produce a video/media OutputStorageKey.")
                        : (entry.OutputStorageKey, null);
                }

            case VideoSourceKind.StepResult:
                // self-contained like ProjectFile, so it works cross-execution too; the lookup and its
                // project boundary are VideoAnalyze's own (shared resolver), foreign/missing → SOURCE_NOT_FOUND,
                // same-project but failed/unfinished/not a video → SOURCE_NOT_PLAYABLE. A compile cuts video only.
                {
                    StepResultSourceResolution resolution = await StepResultSourceResolver.ResolveAsync(
                        _scopeFactory, context.Execution.ProjectId, source, allowImages: false, context.CancellationToken);
                    return (resolution.StorageKey,
                        resolution.StorageKey is null ? resolution.Message ?? StepResultSourceResolver.NotFoundMessage : null);
                }

            case VideoSourceKind.PreviousStepOutput:
                {
                    if (historyBeforeAnalyzeStep is null)
                        return (null, "Cross-execution AnalysisStepResultId with Source=PreviousStepOutput is not supported; use ProjectFile for cross-execution recompiles.");

                    StepOutputHistoryEntry? entry = historyBeforeAnalyzeStep
                        .LastOrDefault(h => !string.IsNullOrWhiteSpace(h.OutputStorageKey));
                    return entry is null
                        ? (null, "The analyze step's Source=PreviousStepOutput, but no step before it produced a video/media OutputStorageKey.")
                        : (entry.OutputStorageKey, null);
                }

            default:
                return (null, $"Unknown VideoSourceKind '{source.Kind}'.");
        }
    }

    private static VideoAnalyzeStepConfig? DeserializeAnalyzeConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<VideoAnalyzeStepConfig>(json, ConfigJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Multi-source addition: every id also resolves to the <see cref="VideoAnalysisShot.SourceIndex"/>
    /// (etc.) of the clip it came from, computed here server-side from the artifact's own id-space —
    /// never trusted from the model, exactly like every other id resolution in this executor. This
    /// is how <c>ExecuteAsync</c> validates that a single <c>Keep</c> span's <c>FromId</c>/<c>ToId</c>
    /// never straddle two different physical source clips.
    /// </summary>
    /// <remarks>
    /// <c>internal</c> (not private) so <see cref="MotionGraphicsPlacementAnnotator"/> can resolve
    /// the story editor's <c>Keep</c> span ids against the EXACT same id-to-time index this
    /// executor uses, rather than growing a second, drift-prone copy of the same id-namespace
    /// rules (which ids resolve, which deliberately do not, how a segment's end is extended).
    /// </remarks>
    internal static Dictionary<string, (double Start, double End, int SourceIndex)> BuildIdTimeIndex(VideoAnalysisArtifact artifact)
    {
        var index = new Dictionary<string, (double Start, double End, int SourceIndex)>(StringComparer.Ordinal);
        foreach (VideoAnalysisShot s in artifact.Shots)
            index[s.Id] = (s.StartSec, s.EndSec, s.SourceIndex);
        foreach (VideoAnalysisSilenceSpan s in artifact.SilenceSpans)
            index[s.Id] = (s.StartSec, s.EndSec, s.SourceIndex);
        foreach (VideoAnalysisSegment s in artifact.Segments)
            index[s.Id] = (s.StartSec, ExtendSegmentEndTowardNextSilence(s.EndSec, artifact.SilenceSpans), s.SourceIndex);
        // Words are deliberately excluded — never offered to the model in v1, so never resolvable here.
        //
        // Phase 3 (motion graphics) placements (artifact.Placements, ids "p{n}") are ALSO
        // deliberately excluded — they are a completely separate id namespace used only for
        // overlay planning (see ResolveGraphicsAsync), never for cut-anchor resolution. A `Keep`
        // span naming a placement id must fail UNKNOWN_ID exactly like any other id this index
        // does not contain (see RunTimelinePlannerTests) — adding placements here would
        // silently let a story-editor "Keep" span reference an id it was never meant to resolve.
        //
        // Background-music candidates (artifact.MusicCandidates, ids "m{n}") are excluded for the
        // exact same reason — a completely separate id namespace used only by ResolveMusicAsync to
        // resolve a MusicPlanOutput.TrackId to a ProjectFileId, never a time. A `Keep` span naming
        // a music-track id must also fail UNKNOWN_ID.
        //
        // Sound-effect clip candidates (artifact.SfxCandidates, ids "x{n}") are excluded for the
        // same reason again — an SFX-clip id names a FILE (resolved by ResolveSfxAsync to a
        // ProjectFileId), never a moment. Note the inverse relationship for SFX ANCHOR ids: an
        // SfxCue.AnchorId deliberately IS one of the cut-anchor ids this index resolves
        // (s{n}/g{n}/t{n}) — "this sound fires when this item begins" is the whole anchoring
        // model — but it is validated against OfferedIds by ResolveSfxAsync, never accepted
        // merely for existing here.
        //
        // Look groups (artifact.LookGroups, ids "k{n}") are excluded for the same reason as
        // placements and music candidates — but note the stronger property: k{n} is a purely
        // DESCRIPTIVE namespace that is never OFFERED to any agent at all (there is no
        // OfferedLookIds list, deliberately). No structured output in this feature has a field
        // that can name a look group, so a Keep span containing one can only come from a
        // hallucination, and must fail UNKNOWN_ID like any other.
        return index;
    }

    // ---------------------------------------------------------------------
    // Multi-source addition: per-source media lookup + a compile-time error code for the one
    // config combination that has no valid encode strategy.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Resolves the <see cref="VideoAnalysisMedia"/> (duration/fps/dimensions) that governs source
    /// clip <paramref name="sourceIndex"/> — every per-clip computation (frame quantization,
    /// padding clamps, graphics geometry) must call this instead of reading the artifact's
    /// top-level <see cref="VideoAnalysisArtifact.Media"/> directly once more than one source is
    /// possible. Falls back to the top-level <see cref="VideoAnalysisArtifact.Media"/> when
    /// <see cref="VideoAnalysisArtifact.Sources"/> is null/empty (a true legacy, pre-multi-source
    /// artifact, where every item's <c>SourceIndex</c> is always 0 and that top-level field IS that
    /// one source's own media) or the requested index is unexpectedly absent.
    /// </summary>
    /// <summary>
    /// The clip whose size (and frame rate) the program is normalized to.
    /// <list type="number">
    /// <item>A kept COMPOSITION of ours (a designed render) wins: the edit is that film with other
    /// material placed into it, so it owns the frame. The largest one if several.</item>
    /// <item>Otherwise the frame keeps the SHAPE (portrait / landscape / square) of the first kept
    /// clip, and among kept clips of that shape the LARGEST by pixel area wins, ties going to the one
    /// kept first.</item>
    /// </list>
    /// Pure "largest kept source" (the previous rule, which fixed a narrated edit coming out at its
    /// first clip's 1344x768 next to 1920x1080 b-roll) let a landscape photo inserted into a 9:16
    /// composition turn the whole programme landscape (staging run 1e9c441f: 1920x1280, the reel
    /// padded inside it). A source whose size is unknown (0x0) never wins over a known one. Falls back
    /// to <paramref name="fallbackSourceIndex"/> when nothing usable is kept (only seam bridges).
    /// </summary>
    internal static VideoAnalysisMedia SelectCanonicalMedia(
        VideoAnalysisArtifact artifact,
        IReadOnlyList<int> keptSourceIndices,
        int fallbackSourceIndex)
    {
        List<int> kept = [.. keptSourceIndices.Distinct()];
        if (kept.Count == 0) return GetSourceMedia(artifact, fallbackSourceIndex);

        HashSet<int> compositions = [.. (artifact.Sources ?? [])
            .Where(s => s.IsComposition && kept.Contains(s.SourceIndex))
            .Select(s => s.SourceIndex)];

        List<int> candidates;
        if (compositions.Count > 0)
        {
            candidates = [.. kept.Where(compositions.Contains)];
        }
        else
        {
            int shape = Shape(GetSourceMedia(artifact, kept[0]));
            candidates = [.. kept.Where(idx => Shape(GetSourceMedia(artifact, idx)) == shape)];
        }

        VideoAnalysisMedia? best = null;
        long bestArea = -1;
        foreach (int idx in candidates)
        {
            VideoAnalysisMedia media = GetSourceMedia(artifact, idx);
            long area = media.Width > 0 && media.Height > 0 ? (long)media.Width * media.Height : 0;
            if (best is null || area > bestArea)
            {
                best = media;
                bestArea = area;
            }
        }

        return best ?? GetSourceMedia(artifact, fallbackSourceIndex);

        // -1 portrait, 0 square (within 2%) or unknown, 1 landscape.
        static int Shape(VideoAnalysisMedia m)
        {
            if (m.Width <= 0 || m.Height <= 0) return 0;
            double ratio = (double)m.Width / m.Height;
            return ratio > 1.02 ? 1 : ratio < 0.98 ? -1 : 0;
        }
    }

    /// <summary>
    /// The fixed canvas a platform <see cref="VideoOutputFormat"/> encodes at; null for <c>Source</c>
    /// (a source-sized canvas is only capped, by the output policy). Without a chosen
    /// <paramref name="shortSide"/> it is the 1080-class size; with one, that size scaled so its short
    /// side is the choice (<see cref="OutputResolution.Scale1080Class"/>, even-rounded).
    /// </summary>
    internal static (int Width, int Height)? FixedCanvasSize(VideoOutputFormat format, int? shortSide = null)
    {
        (int Width, int Height)? canvas = format switch
        {
            VideoOutputFormat.Vertical => (1080, 1920),
            VideoOutputFormat.Square => (1080, 1080),
            VideoOutputFormat.Landscape => (1920, 1080),
            VideoOutputFormat.Portrait => (1080, 1350),
            _ => null
        };

        return canvas is { } c && shortSide is { } side
            ? OutputResolution.Scale1080Class(c.Width, c.Height, side)
            : canvas;
    }

    /// <summary>Whether <paramref name="media"/> would be letterboxed or pillarboxed on <paramref name="canvas"/>.</summary>
    private static bool HasDifferentAspect(VideoAnalysisMedia media, VideoAnalysisMedia canvas) =>
        media.Width > 0 && media.Height > 0 && canvas.Width > 0 && canvas.Height > 0 &&
        Math.Abs(media.Width / (double)media.Height - canvas.Width / (double)canvas.Height) > 0.01;

    private static VideoAnalysisMedia GetSourceMedia(VideoAnalysisArtifact artifact, int sourceIndex)
    {
        VideoAnalysisSourceInfo? info = artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex);
        return info?.Media ?? artifact.Media;
    }

    /// <summary>
    /// The storage key <see cref="VideoAnalyzeStepExecutor"/> itself recorded for source clip
    /// <paramref name="sourceIndex"/> at analysis time — null when the artifact predates the
    /// multi-source addition (<see cref="VideoAnalysisArtifact.Sources"/> is null/empty), in which
    /// case the caller falls back to re-deriving the single source's key the old way (walking the
    /// VideoAnalyze step's own config, via <see cref="ResolveSourceStorageKeyAsync"/>) — the exact
    /// resolution path every artifact used before this field existed.
    /// </summary>
    private static string? GetRecordedSourceStorageKey(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.StorageKey;

    /// <summary>One Keep span per source, from its first shot to its last, in source order.</summary>
    internal static VideoEditDecisionOutput WholeSourcesDecision(VideoAnalysisArtifact artifact) => new()
    {
        Keep = artifact.Shots
            .GroupBy(s => s.SourceIndex)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var ordered = g.OrderBy(s => s.StartSec).ToList();
                return new VideoEditKeepSpan { FromId = ordered[0].Id, ToId = ordered[^1].Id, Reason = "Kept whole (KeepWholeSources)." };
            })
            .ToList(),
        EditRationale = "Every analyzed source kept whole, in order — no editorial decision was requested.",
        SuggestedTitle = string.Empty
    };
}
