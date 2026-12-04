using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Styles;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

/// <summary>
/// <see cref="StepType.ResolveRunTimeline"/> (design <c>docs/design/new-engine-no-shadow-compile.md</c>, first slice): the hidden, deterministic
/// and free step the new engine inserts directly before the compile it stands in for. It reads the analysis artifact and the story decision from
/// earlier steps, resolves the cut through <see cref="RunTimelineCutResolver"/>, writes one <c>Replace</c> batch for the cut lane keyed to the step
/// and keeps <c>resolvedSpans</c> in its own output for <c>FootageAnchorsPart</c> and the render to fold. A deterministic gap fails the step with
/// <c>RENDER_PART_UNSUPPORTED</c> (refunded, not retried); a missing writer or a write that could not be committed fails with
/// <c>RENDER_NOT_WRITTEN</c> (refunded, retried). It never hard-kills the run and takes no credit hold.
/// </summary>
public sealed class ResolveRunTimelineStepExecutor : IStepExecutor
{
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions EnvelopeJsonOptions = new(JsonSerializerDefaults.Web);

    private const long MaxArtifactBytes = 64L * 1024 * 1024;

    private readonly IProjectFileWorkspace _workspace;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ResolveRunTimelineStepExecutor> _logger;

    public ResolveRunTimelineStepExecutor(
        IProjectFileWorkspace workspace, IServiceScopeFactory scopeFactory, ILogger<ResolveRunTimelineStepExecutor> logger)
    {
        _workspace = workspace;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public StepType StepType => StepType.ResolveRunTimeline;

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();
        CancellationToken ct = context.CancellationToken;
        WorkflowStep step = context.Step;

        try
        {
            if (string.IsNullOrWhiteSpace(step.VideoCompileConfigJson))
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED", "The run-timeline resolver has no cut-planning settings.");

            VideoCompileStepConfig? config;
            try
            {
                config = JsonSerializer.Deserialize<VideoCompileStepConfig>(step.VideoCompileConfigJson, ConfigJson);
            }
            catch (JsonException ex)
            {
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED", $"The run-timeline resolver settings could not be read: {ex.Message}");
            }

            if (config is null)
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED", "The run-timeline resolver settings could not be read.");

            (string? analysisKey, string? analysisError) = await ResolveAnalysisKeyAsync(context, config, ct);
            if (analysisKey is null)
                return Failure(context, sw, "ANALYSIS_NOT_FOUND", analysisError ?? "Could not resolve the VideoAnalyze artifact.", failureClass: FailureClass.None);

            VideoAnalysisArtifact? artifact = await ReadArtifactAsync(context.Execution.ProjectId, analysisKey, ct);
            if (artifact is null)
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED", "The analysis artifact could not be read.");

            VideoEditDecisionOutput? decision;
            if (config.KeepWholeSources)
            {
                decision = VideoCompileStepExecutor.WholeSourcesDecision(artifact);
            }
            else
            {
                (string? decisionJson, string? decisionError) = ResolveDecisionJson(context, config.Decision);
                if (decisionJson is null)
                    return Failure(context, sw, "RENDER_PART_UNSUPPORTED", decisionError ?? "The editorial decision could not be resolved.");
                try
                {
                    decision = DeserializeDecision(decisionJson);
                }
                catch (JsonException ex)
                {
                    return Failure(context, sw, "RENDER_PART_UNSUPPORTED", $"The editorial decision could not be read: {ex.Message}");
                }
            }

            if (decision is null)
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED", "The editorial decision could not be read.");

            RunTimelineCutResolution resolution;
            try
            {
                resolution = RunTimelineCutResolver.Resolve(context, artifact, decision, config);
            }
            catch (RunTimelineCutRefusal refusal)
            {
                return Failure(context, sw, refusal.Code, refusal.Message, refusal.Retryable);
            }

            IReadOnlyList<AnchorResolvedSpan> keptSpans = resolution.Kept;
            if (config.EnableGeneratedClips)
            {
                (string? manifestJson, string? manifestError) = await ReadGeneratedManifestAsync(context, config, ct);
                if (manifestJson is null)
                    return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", manifestError ?? "The generated-clip manifest could not be read.");

                IMediaProbe? mediaProbe;
                using (IServiceScope probeScope = _scopeFactory.CreateScope())
                    mediaProbe = probeScope.ServiceProvider.GetService(typeof(IMediaProbe)) as IMediaProbe;

                IReadOnlyList<string>? selectedTakeIds = null;
                if (config.TakeSelection is not null)
                {
                    (string? takeJson, string? takeError) = ResolveDecisionJson(context, config.TakeSelection);
                    if (takeJson is null)
                        return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE",
                            "The take selection for the generated clips could not be resolved" + (string.IsNullOrWhiteSpace(takeError) ? "." : $": {takeError}"));
                    TakeSelectionOutput? selection;
                    try
                    {
                        selection = JsonSerializer.Deserialize<TakeSelectionOutput>(takeJson, ConfigJson);
                    }
                    catch (JsonException ex)
                    {
                        return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", $"The take selection for the generated clips could not be read: {ex.Message}");
                    }

                    selectedTakeIds = [.. (selection?.Selected ?? []).Select(s => s.TakeId ?? string.Empty)];
                }

                RunTimelineGeneratedClipsResult generated = await new RunTimelineGeneratedClips(_workspace, mediaProbe!, _scopeFactory)
                    .ResolveAsync(context.Execution.ProjectId, config, artifact, resolution.Kept, manifestJson, ct, selectedTakeIds);
                if (generated.Error is not null)
                    return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", generated.Error);
                if (generated.RefusedKinds.Count > 0)
                    return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE",
                        $"The generated clips named {string.Join(", ", generated.RefusedKinds.Distinct(StringComparer.Ordinal))} are not carried by the run timeline yet.");
                keptSpans = [.. resolution.Kept, .. generated.Spans];
            }

            using IServiceScope scope = _scopeFactory.CreateScope();
            IRunTimelineWriter? timelineWriter = scope.ServiceProvider.GetService<IRunTimelineWriter>();
            if (timelineWriter is null)
                return Failure(context, sw, "RENDER_NOT_WRITTEN", "No run-timeline writer is registered, so the cut could not be written.", retryable: true);

            FootageAnchors? anchors = FootageAnchors.TryCreate(artifact, null, _logger);
            anchors?.SetResolvedSpans(keptSpans);
            if (anchors is not null)
            {
                VideoCompileStepConfig resolvedConfig = RunStyleOverrides.ApplyToCompile(
                    config, context.Execution, out _, RunStyleOverrides.OutputFitSetByStep(step.VideoCompileConfigJson));
                AnchorCanvasFit? canvasFit = RunTimelineCanvasFit.Build(
                    resolvedConfig, artifact, keptSpans, RunStyleOverrides.OutputResolutionOf(context.Execution), null, out string? canvasError);
                if (canvasError is not null)
                    return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", canvasError);
                if (canvasFit is not null)
                {
                    anchors.SetCanvasFit(canvasFit);
                    if (resolvedConfig.EnableMotion && resolvedConfig.MotionPlan is not null)
                    {
                        (string? motionJson, _) = VideoCompileStepExecutor.ResolveDecisionJson(context, resolvedConfig.MotionPlan, "MotionPlan");
                        MotionPlanReframeFit.Scan motion = MotionPlanReframeFit.Read(artifact, resolvedConfig, motionJson);
                        if (motion.Error is not null)
                            return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", motion.Error);
                        string? motionRefusal = MotionPlanReframeFit.Refusal(canvasFit, motion.Sources);
                        if (motionRefusal is not null)
                            return Failure(context, sw, "RENDER_SETTING_UNAVAILABLE", motionRefusal);
                    }
                }
            }
            ShadowAnchorsRegistry? registry = scope.ServiceProvider.GetService<ShadowAnchorsRegistry>();
            if (registry is not null && anchors is not null)
                registry.Set(context.Execution.Id, anchors);

            ShadowTimelineOutcome? outcome;
            try
            {
                outcome = await new ShadowTimelineWriter(timelineWriter, _logger, new TimelineFold(new TimelinePrimitives(), (ITimelineAnchors?)anchors ?? new NoTimelineAnchors()), anchors)
                    .WriteAsync(
                        new ShadowTimelineTarget(context.Execution.Id, context.Execution.ProjectId, step.Id, context.StepResultId),
                        new ShadowTimelineInputs(decision, config, null, null, null, null, null, null, Anchors: anchors, ResolvedSpans: keptSpans),
                        ct, ShadowTimelineFamilies.ResolvedPrefix);
            }
            finally
            {
                registry?.Remove(context.Execution.Id);
            }

            if (outcome is null)
                return Failure(context, sw, "RENDER_NOT_WRITTEN", "The run timeline could not be written, and the film is rendered from it. Try the run again.", retryable: true);

            JsonObject output = new() { ["status"] = "completed" };
            RunTimelineResolvedSpans.Write(output, keptSpans);
            if (VideoCompileStepExecutor.TimelineDropsNode(true, outcome) is { } drops)
                output["timelineDrops"] = drops;

            if (outcome.Dropped.Count > 0 || outcome.Refusals.Count > 0)
                return Failure(context, sw, "RENDER_PART_UNSUPPORTED",
                    VideoCompileStepExecutor.ShadowFailureMessage(outcome), output: output);

            return new StepExecutionResult
            {
                Output = output.ToJsonString(EnvelopeJsonOptions),
                NextStepIndex = context.CurrentStepIndex + 1,
                NewIterationCount = context.IterationCount,
                DurationMs = sw.ElapsedMilliseconds,
                TokensUsed = 0,
                Status = StepStatus.Completed
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ResolveRunTimeline step {StepOrder} could not write the cut", step.StepOrder);
            return Failure(context, sw, "RENDER_NOT_WRITTEN", "The run timeline could not be written, and the film is rendered from it. Try the run again.", retryable: true);
        }
    }

    private async Task<(string? Key, string? Error)> ResolveAnalysisKeyAsync(StepExecutionContext context, VideoCompileStepConfig config, CancellationToken ct)
    {
        if (config.AnalysisStepResultId is { } resultId)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            WorkflowStepResult? result = await db.WorkflowStepResults.AsNoTracking()
                .Include(r => r.WorkflowExecution)
                .FirstOrDefaultAsync(r => r.Id == resultId, ct);
            if (result is null)
                return (null, $"AnalysisStepResultId '{resultId}' was not found.");
            if (result.WorkflowExecution.ProjectId != context.Execution.ProjectId)
                return (null, $"AnalysisStepResultId '{resultId}' belongs to another project.");
            if (await ProjectQuarantineState.ResultPredatesAsync(
                    db, context.Execution.ProjectId, result.ExecutedAt, result.WorkflowExecution.FirstStartedAt, ct, result.SupersededAt))
                return (null, $"AnalysisStepResultId '{resultId}' was not found.");
            return string.IsNullOrWhiteSpace(result.ArtifactStorageKey)
                ? (null, $"AnalysisStepResultId '{resultId}' has no ArtifactStorageKey.")
                : (result.ArtifactStorageKey, null);
        }

        StepOutputHistoryEntry? entry = context.StepOutputHistory.LastOrDefault(h => h.StepOrder == config.AnalysisStepOrder);
        return entry is null || string.IsNullOrWhiteSpace(entry.ArtifactStorageKey)
            ? (null, $"Step {config.AnalysisStepOrder} in this run did not produce an ArtifactStorageKey.")
            : (entry.ArtifactStorageKey, null);
    }

    private async Task<(string? Json, string? Error)> ReadGeneratedManifestAsync(StepExecutionContext context, VideoCompileStepConfig config, CancellationToken ct)
    {
        if (config.GeneratedClips is null)
            return (null, "Generated clips are enabled but no generated-clip manifest is named.");

        StepOutputHistoryEntry? entry = config.GeneratedClips.From switch
        {
            ExtractInputSource.Previous => context.CurrentStepIndex > 0 && context.CurrentStepIndex - 1 < context.StepOutputHistory.Count
                ? context.StepOutputHistory[context.CurrentStepIndex - 1]
                : context.StepOutputHistory.LastOrDefault(),
            ExtractInputSource.Step => config.GeneratedClips.StepOrder.HasValue
                ? context.StepOutputHistory.LastOrDefault(h => h.StepOrder == config.GeneratedClips.StepOrder.Value)
                : null,
            _ => null
        };
        if (entry is null)
            return (null, "The generated-clip manifest step was not found in this run.");
        if (string.IsNullOrWhiteSpace(entry.ArtifactStorageKey))
            return (null, $"Step {entry.StepOrder} produced no generated-clip manifest.");

        string path = Path.Combine(Path.GetTempPath(), "resolve-generated-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await _workspace.DownloadStorageKeyToFileAsync(context.Execution.ProjectId, entry.ArtifactStorageKey, path, MaxArtifactBytes, ct);
            return (await File.ReadAllTextAsync(path, ct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The generated-clip manifest for the run-timeline resolver could not be read");
            return (null, "The generated-clip manifest could not be read.");
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private async Task<VideoAnalysisArtifact?> ReadArtifactAsync(Guid projectId, string key, CancellationToken ct)
    {
        string path = Path.Combine(Path.GetTempPath(), "resolve-timeline-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await _workspace.DownloadStorageKeyToFileAsync(projectId, key, path, MaxArtifactBytes, ct);
            string json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<VideoAnalysisArtifact>(json, VideoCompileStepExecutor.ArtifactJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The analysis artifact for the run-timeline resolver could not be read");
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static (string? Json, string? Error) ResolveDecisionJson(StepExecutionContext context, ExtractInputRef decisionRef)
    {
        string? content = decisionRef.From switch
        {
            ExtractInputSource.Previous => context.StepOutputHistory.LastOrDefault(h => !string.IsNullOrWhiteSpace(h.Output))?.Output,
            ExtractInputSource.Step => decisionRef.StepOrder.HasValue
                ? context.StepOutputHistory.LastOrDefault(h => h.StepOrder == decisionRef.StepOrder.Value)?.Output
                : null,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(content))
            return (null, "The editorial decision input resolved to empty content.");

        string? extracted = RobustJsonExtractor.ExtractLastJsonObject(content);
        return extracted is null
            ? (null, "The editorial decision input did not contain a recognizable JSON object.")
            : (extracted, null);
    }

    private static VideoEditDecisionOutput? DeserializeDecision(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<VideoEditDecisionOutput>(json, ConfigJson);
        }
        catch (JsonException)
        {
            string? normalized = RobustJsonExtractor.NormalizeQuotedStrings(json);
            return normalized is null ? throw new JsonException("The editorial decision is not valid JSON.") : JsonSerializer.Deserialize<VideoEditDecisionOutput>(normalized, ConfigJson);
        }
    }

    private static StepExecutionResult Failure(
        StepExecutionContext context, Stopwatch sw, string code, string message, bool retryable = false, JsonObject? output = null,
        FailureClass failureClass = FailureClass.PlatformInternal)
    {
        JsonObject envelope = output ?? new JsonObject();
        envelope["status"] = "failed";
        envelope["errorCode"] = code;
        envelope["message"] = message;
        return new StepExecutionResult
        {
            Output = envelope.ToJsonString(EnvelopeJsonOptions),
            NextStepIndex = context.CurrentStepIndex + 1,
            Status = StepStatus.Failed,
            ErrorDetails = $"{code}: {message}",
            DurationMs = (int)sw.ElapsedMilliseconds,
            FailureClass = FailureClass.PlatformInternal,
            FailureCode = code,
            Retryable = retryable
        };
    }
}
