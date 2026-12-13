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
using ReelBolt.WorkflowEngine.Services.Compute;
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
/// a coded input refusal (<see cref="RenderInputRefusals"/>; refunded, not retried); a missing writer or a write that could not be committed fails with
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
    private readonly IMediaWorkspaceFactory? _mediaWorkspaces;
    private readonly IAudioExtractor? _audioExtractor;

    public ResolveRunTimelineStepExecutor(
        IProjectFileWorkspace workspace, IServiceScopeFactory scopeFactory, ILogger<ResolveRunTimelineStepExecutor> logger,
        IMediaWorkspaceFactory? mediaWorkspaces = null, IAudioExtractor? audioExtractor = null, IScratchDiskGuard? scratchGuard = null)
    {
        _workspace = workspace;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _mediaWorkspaces = mediaWorkspaces;
        _audioExtractor = audioExtractor;
        _scratchGuard = scratchGuard;
    }

    private readonly IScratchDiskGuard? _scratchGuard;

    public StepType StepType => StepType.ResolveRunTimeline;

    public async Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var sw = Stopwatch.StartNew();
        CancellationToken ct = context.CancellationToken;
        WorkflowStep step = context.Step;

        if (RenderPlanStep.Is(step))
            return await PlanAsync(context);

        try
        {
            if (string.IsNullOrWhiteSpace(step.PlanConfigJson))
                return Failure(context, sw, RenderInputRefusals.ResolverSettingsMissing, "The run-timeline resolver has no cut-planning settings.");

            RunTimelineStepConfig? config;
            try
            {
                config = JsonSerializer.Deserialize<RunTimelineStepConfig>(step.PlanConfigJson, ConfigJson);
            }
            catch (JsonException ex)
            {
                return Failure(context, sw, RenderInputRefusals.ResolverSettingsUnreadable, $"The run-timeline resolver settings could not be read: {ex.Message}");
            }

            if (config is null)
                return Failure(context, sw, RenderInputRefusals.ResolverSettingsUnreadable, "The run-timeline resolver settings could not be read.");

            (string? analysisKey, string? analysisError) = await ResolveAnalysisKeyAsync(context, config, ct);
            if (analysisKey is null)
                return Failure(context, sw, "ANALYSIS_NOT_FOUND", analysisError ?? "Could not resolve the VideoAnalyze artifact.", failureClass: FailureClass.None);

            VideoAnalysisArtifact? artifact = await ReadArtifactAsync(context.Execution.ProjectId, analysisKey, ct);
            if (artifact is null)
                return Failure(context, sw, RenderInputRefusals.AnalysisUnreadable, "The analysis artifact could not be read.");

            VideoEditDecisionOutput? decision;
            if (config.KeepWholeSources)
            {
                decision = RunTimelinePlanner.WholeSourcesDecision(artifact);
            }
            else
            {
                (string? decisionJson, string? decisionError) = ResolveDecisionJson(context, config.Decision);
                if (decisionJson is null)
                    return Failure(context, sw, RenderInputRefusals.DecisionUnresolved, decisionError ?? "The editorial decision could not be resolved.");
                try
                {
                    decision = DeserializeDecision(decisionJson);
                }
                catch (JsonException ex)
                {
                    return Failure(context, sw, RenderInputRefusals.DecisionUnreadable, $"The editorial decision could not be read: {ex.Message}");
                }
            }

            if (decision is null)
                return Failure(context, sw, RenderInputRefusals.DecisionUnreadable, "The editorial decision could not be read.");

            if (config.DynamicsPlan is not null)
                decision.Dynamics = RunTimelinePlanner.ApplyDynamicsPlan(context, config.DynamicsPlan, decision.Dynamics, _logger).Merged;

            RunTimelineCutMusic? music = await ResolveMusicAsync(context, config, artifact, ct);
            string? manifestJson = null;
            IReadOnlyList<string>? selectedTakeIds = null;
            IMediaProbe? mediaProbe = null;
            if (config.EnableGeneratedClips && config.Mode == RunTimelineMode.Reencode && config.GeneratedClips is not null)
            {
                (manifestJson, string? manifestError) = await ReadGeneratedManifestAsync(context, config, ct);
                if (manifestJson is null)
                    return Failure(context, sw, RenderInputRefusals.GeneratedManifestUnreadable, manifestError ?? "The generated-clip manifest could not be read.");

                using (IServiceScope probeScope = _scopeFactory.CreateScope())
                    mediaProbe = probeScope.ServiceProvider.GetService(typeof(IMediaProbe)) as IMediaProbe;

                if (config.TakeSelection is not null)
                {
                    (string? takeJson, string? takeError) = ResolveDecisionJson(context, config.TakeSelection);
                    if (takeJson is null)
                        return Failure(context, sw, RenderInputRefusals.TakeSelectionUnresolved,
                            "The take selection for the generated clips could not be resolved" + (string.IsNullOrWhiteSpace(takeError) ? "." : $": {takeError}"));
                    TakeSelectionOutput? selection;
                    try
                    {
                        selection = JsonSerializer.Deserialize<TakeSelectionOutput>(takeJson, ConfigJson);
                    }
                    catch (JsonException ex)
                    {
                        return Failure(context, sw, RenderInputRefusals.TakeSelectionUnreadable, $"The take selection for the generated clips could not be read: {ex.Message}");
                    }

                    selectedTakeIds = [.. (selection?.Selected ?? []).Select(s => s.TakeId ?? string.Empty)];
                }
            }

            IReadOnlyList<RunTimelineAlternationClip> alternationClips = [];
            if (manifestJson is not null && mediaProbe is not null && config.Dynamics is { Enabled: true })
            {
                IReadOnlyList<string> wantedClipIds = RunTimelinePlanner.AlternationClipIds(
                    decision.Dynamics, RunTimelinePlanner.BuildIdTimeIndex(artifact).ContainsKey);
                if (wantedClipIds.Count > 0)
                {
                    int firstIndex = Math.Max(
                        artifact.Sources is { Count: > 0 } known ? known.Max(src => src.SourceIndex) : 0,
                        artifact.Shots.Count > 0 ? artifact.Shots.Max(sh => sh.SourceIndex) : 0) + 1;
                    alternationClips = await new RunTimelineGeneratedClips(_workspace, mediaProbe, _scopeFactory)
                        .ResolveAlternationAsync(context.Execution.ProjectId, config, wantedClipIds, manifestJson, firstIndex, ct, selectedTakeIds);
                    if (alternationClips.Count > 0)
                        artifact = artifact with
                        {
                            Sources = [.. artifact.Sources ?? [], .. alternationClips.Select(c => new VideoAnalysisSourceInfo(c.SourceIndex, c.StorageKey, c.Media, ProjectFileId: c.FileId))]
                        };
                }
            }

            RunTimelineCutResolution resolution;
            try
            {
                resolution = RunTimelineCutResolver.Resolve(context, artifact, decision, config, music, alternationClips);
            }
            catch (RunTimelineCutRefusal refusal)
            {
                return Failure(context, sw, refusal.Code, refusal.Message, refusal.Retryable);
            }

            IReadOnlyList<AnchorResolvedSpan> keptSpans = resolution.Kept;
            if (config.EnableGeneratedClips && manifestJson is not null)
            {
                RunTimelineGeneratedClipsResult generated = await new RunTimelineGeneratedClips(_workspace, mediaProbe!, _scopeFactory)
                    .ResolveAsync(context.Execution.ProjectId, config, artifact, resolution.Kept, manifestJson, ct, selectedTakeIds);
                if (generated.Error is not null)
                    return Failure(context, sw, RenderInputRefusals.GeneratedManifestUnreadable, generated.Error);
                if (generated.RefusedKinds.Count > 0)
                    return Failure(context, sw, RenderInputRefusals.GeneratedClipRefused,
                        $"The generated clips list names {string.Join(", ", generated.RefusedKinds.Distinct(StringComparer.Ordinal))}, which cannot be placed on the run timeline.");
                keptSpans = [.. resolution.Kept, .. generated.Spans];
            }

            using IServiceScope scope = _scopeFactory.CreateScope();
            IRunTimelineWriter? timelineWriter = scope.ServiceProvider.GetService<IRunTimelineWriter>();
            if (timelineWriter is null)
                return Failure(context, sw, "RENDER_NOT_WRITTEN", "No run-timeline writer is registered, so the cut could not be written.", retryable: true);

            AnchorCanvasFit? canvasFit = null;
            FootageAnchors? anchors = FootageAnchors.TryCreate(artifact, null, _logger);
            anchors?.SetResolvedSpans(keptSpans);
            if (anchors is not null)
            {
                RunTimelineStepConfig resolvedConfig = RunStyleOverrides.ApplyToCompile(
                    config, context.Execution, out _, RunStyleOverrides.OutputFitSetByStep(step.PlanConfigJson));
                IReadOnlyDictionary<int, string>? inputProfiles;
                try
                {
                    inputProfiles = await ResolveInputProfilesAsync(context, resolvedConfig, artifact, keptSpans, ct);
                }
                catch (RunTimelineCutRefusal refusal)
                {
                    return Failure(context, sw, refusal.Code, refusal.Message, refusal.Retryable);
                }

                canvasFit = RunTimelineCanvasFit.Build(
                    resolvedConfig, artifact, keptSpans, RunStyleOverrides.OutputResolutionOf(context.Execution), inputProfiles, out string? canvasErrorCode, out string? canvasError);
                if (canvasError is not null)
                    return Failure(context, sw, canvasErrorCode ?? "CONFIG_INVALID", canvasError, failureClass: FailureClass.UserInput);
                if (canvasFit is not null)
                    anchors.SetCanvasFit(canvasFit);
            }
            ShadowTimelineOutcome? outcome = await new ShadowTimelineWriter(timelineWriter, _logger, new TimelineFold(new TimelinePrimitives(), (ITimelineAnchors?)anchors ?? new NoTimelineAnchors()), anchors)
                .WriteAsync(
                    new ShadowTimelineTarget(context.Execution.Id, context.Execution.ProjectId, step.Id, context.StepResultId),
                    new ShadowTimelineInputs(decision, config, null, null, null, null, null, null, Anchors: anchors, ResolvedSpans: keptSpans),
                    ct, ShadowTimelineFamilies.ResolvedPrefix);

            if (outcome is null)
                return Failure(context, sw, "RENDER_NOT_WRITTEN", "The run timeline could not be written, and the film is rendered from it. Try the run again.", retryable: true);

            JsonObject output = new() { ["status"] = "completed" };
            RunTimelineResolvedSpans.Write(output, keptSpans);
            if (canvasFit is not null)
                RunTimelineCanvasFit.Write(output, canvasFit);
            if (RunTimelinePlanner.TimelineDropsNode(true, outcome) is { } drops)
                output["timelineDrops"] = drops;

            if (outcome.Dropped.Count > 0 || outcome.Refusals.Count > 0)
                return Failure(context, sw, "RENDER_PART_UNPLACEABLE",
                    RunTimelinePlanner.ShadowFailureMessage(outcome), output: output);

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

    private async Task<IReadOnlyDictionary<int, string>?> ResolveInputProfilesAsync(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact,
        IReadOnlyList<AnchorResolvedSpan> spans, CancellationToken ct)
    {
        if (config.SourceInputProfiles is not { Count: > 0 } requested)
            return null;

        Dictionary<int, string> resolved = [];
        IMediaProbe? probe = null;
        MediaWorkspaceLease? lease = null;
        using ScratchLeases scratchLeases = new();
        try
        {
            foreach (int index in spans.Where(s => !AnchorResolvedSpanKinds.IsGenerated(s.Kind)).Select(s => s.SourceIndex).Distinct().Order())
            {
                if (!requested.TryGetValue(index, out string? word) || string.IsNullOrWhiteSpace(word))
                    continue;
                if (!string.Equals(word, SourceCameraProfile.Auto, StringComparison.Ordinal))
                {
                    if (ReelBolt.Shared.Editing.Color.CameraProfiles.IsKnown(word))
                        resolved[index] = word;
                    continue;
                }

                string? key = artifact.Sources?.FirstOrDefault(s => s.SourceIndex == index)?.StorageKey;
                if (key is null || _mediaWorkspaces is null)
                    continue;
                if (UserMediaInputFormats.IsListFile(key))
                    throw new RunTimelineCutRefusal(UserMediaInputFormats.RefusedCode, UserMediaInputFormats.RefusedMessage);
                double storedSec = artifact.Sources!.First(s => s.SourceIndex == index).Media.DurationSec;
                if (_scratchGuard is not null && storedSec > _scratchGuard.MaxSourceSeconds)
                    throw new RunTimelineCutRefusal(VideoSourceLimits.TooLongCode, "A source is longer than the platform can edit.");
                if (probe is null)
                {
                    using IServiceScope scope = _scopeFactory.CreateScope();
                    probe = scope.ServiceProvider.GetService(typeof(IMediaProbe)) as IMediaProbe;
                    if (probe is null)
                        return resolved;
                }

                if (lease is null)
                {
                    MediaWorkspaceOpenResult opened = await _mediaWorkspaces.OpenAsync(new MediaWorkspaceRequest(
                        ExecutionId: context.Execution.Id,
                        OrganizationId: context.Execution.OrganizationId,
                        ProjectId: context.Execution.ProjectId,
                        StepId: context.Step.Id,
                        StepOrder: context.Step.StepOrder,
                        JobType: RunnerJobType.MediaProcess,
                        Purpose: $"timeline.resolve.profile:{context.Step.StepOrder}",
                        RunnerEligible: false), ct).ConfigureAwait(false);
                    lease = opened.Lease;
                    if (lease is null)
                        return resolved;
                }

                string virtualPath = $"profile-source-{index}" + UserMediaInputFormats.SafeExtension(key, ".mp4");
                try
                {
                    await scratchLeases.ReserveAsync(_scratchGuard, _workspace, context.Execution.ProjectId, key, ct, lease.Workspace is LocalMediaWorkspace);
                }
                catch (SourceTooLargeException)
                {
                    throw new RunTimelineCutRefusal(VideoSourceLimits.TooLargeCode, "A source is larger than the platform can edit.");
                }

                await lease.Workspace.StageAsync(key, virtualPath, ct);
                MediaProbeResult probed;
                try
                {
                    probed = await probe.ProbeAsync(lease.Workspace, virtualPath, ct);
                }
                catch (MediaFormatNotAllowedException refusal)
                {
                    throw new RunTimelineCutRefusal(UserMediaInputFormats.RefusedCode, UserMediaInputFormats.MessageFor(refusal));
                }

                if (_scratchGuard is not null && probed.DurationSec > _scratchGuard.MaxSourceSeconds)
                    throw new RunTimelineCutRefusal(VideoSourceLimits.TooLongCode, "A source is longer than the platform can edit.");
                if (SourceCameraProfile.Pick(SourceCameraProfile.Auto, probed) is { } chosen)
                    resolved[index] = chosen.ProfileId;
            }
        }
        finally
        {
            if (lease is not null)
                await lease.DisposeAsync();
        }

        return resolved;
    }

    private async Task<RunTimelineCutMusic?> ResolveMusicAsync(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact, CancellationToken ct)
    {
        bool gridNeeded = config.BeatSync != VideoBeatSync.Off || (config.Dynamics is { Enabled: true } && config.Mode == RunTimelineMode.Reencode);
        if (!gridNeeded)
            return null;

        MusicGridChoice choice = MusicGridChoice.Pick(config, artifact, RunTimelinePlanner.PlannedMusicTrackId(context, config));
        MediaWorkspaceLease? lease = null;
        try
        {
            ResolvedMusicGrid grid;
            try
            {
                grid = await MusicGridResolver.ResolveAsync(choice, context.Execution.ProjectId, _workspace, async () =>
                {
                    if (_mediaWorkspaces is null)
                        return null;
                    MediaWorkspaceOpenResult opened = await _mediaWorkspaces.OpenAsync(new MediaWorkspaceRequest(
                        ExecutionId: context.Execution.Id,
                        OrganizationId: context.Execution.OrganizationId,
                        ProjectId: context.Execution.ProjectId,
                        StepId: context.Step.Id,
                        StepOrder: context.Step.StepOrder,
                        JobType: RunnerJobType.MediaProcess,
                        Purpose: $"timeline.resolve.beat:{context.Step.StepOrder}",
                        RunnerEligible: false), ct).ConfigureAwait(false);
                    lease = opened.Lease;
                    return lease?.Workspace;
                }, _audioExtractor!, _logger, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The music beat grid for the run-timeline resolver could not be read");
                grid = new ResolvedMusicGrid(null, MusicGridResolver.AnalysisSource, choice.TrackName, choice.FileId, "beat_grid_failed");
            }

            return new RunTimelineCutMusic(grid, await ColdOpenShiftAsync(context, config, artifact, ct));
        }
        finally
        {
            if (lease is not null)
                await lease.DisposeAsync();
        }
    }

    private async Task<double> ColdOpenShiftAsync(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact, CancellationToken ct)
    {
        if (!config.EnableGeneratedClips || !config.EnableMusic || config.Mode != RunTimelineMode.Reencode)
            return 0;
        (string? manifestJson, _) = await ReadGeneratedManifestAsync(context, config, ct);
        if (manifestJson is null)
            return 0;
        IMediaProbe? mediaProbe;
        using (IServiceScope probeScope = _scopeFactory.CreateScope())
            mediaProbe = probeScope.ServiceProvider.GetService(typeof(IMediaProbe)) as IMediaProbe;
        if (mediaProbe is null)
            return 0;
        RunTimelineGeneratedClipsResult pass = await new RunTimelineGeneratedClips(_workspace, mediaProbe, _scopeFactory)
            .ResolveAsync(context.Execution.ProjectId, config, artifact, [], manifestJson, ct);
        return MusicFilmTime.BodyShiftSec(pass.Spans.Where(s => s.Kind == AnchorResolvedSpanKinds.ColdOpen).Sum(s => s.OutputEndSec - s.OutputStartSec));
    }

    private async Task<StepExecutionResult> PlanAsync(StepExecutionContext context)
    {
        RunTimelinePlanner planner;
        using (IServiceScope scope = _scopeFactory.CreateScope())
            planner = scope.ServiceProvider.GetRequiredService<RunTimelinePlanner>();

        return await planner.PlanAsync(context);
    }

    private async Task<(string? Key, string? Error)> ResolveAnalysisKeyAsync(StepExecutionContext context, RunTimelineStepConfig config, CancellationToken ct)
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

    private async Task<(string? Json, string? Error)> ReadGeneratedManifestAsync(StepExecutionContext context, RunTimelineStepConfig config, CancellationToken ct)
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
            return JsonSerializer.Deserialize<VideoAnalysisArtifact>(json, RunTimelinePlanner.ArtifactJsonOptions);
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
            FailureClass = failureClass,
            FailureCode = code,
            Retryable = retryable
        };
    }
}
