using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Resolves a compile's tracked screen-insert requests into render-ready
/// <see cref="ResolvedScreenInsert"/> values and the step's <c>inserts</c> report node.
/// </summary>
/// <remarks>
/// <b>Workspace lifetime.</b> Every <see cref="ResolvedScreenInsert"/> returned in
/// <see cref="ScreenInsertResolution.Inserts"/> names local scratch files materialized in the
/// <see cref="ScreenInsertResolutionRequest.Workspace"/> passed to <see cref="ResolveAsync"/>.
/// Those paths are valid only while that workspace is alive: they are released with it, so the
/// result must be rendered/consumed before the caller lets go of its <c>IMediaWorkspace</c>, and
/// must never be stored, cached or carried past it. A caller that needs the content beyond that
/// window must copy it out while the workspace is still open.
/// </remarks>
internal interface IScreenInsertResolver
{
    /// <summary>
    /// Resolves every insert request in <paramref name="request"/> (plan, config and generated
    /// content), applying the confidence floor, the insert cap, the output-timeline mapping,
    /// corner/mesh geometry, silhouette matting and plate guards. Soft-failure only: an unusable
    /// request is reported in <see cref="ScreenInsertResolution.Node"/> and never fails the caller.
    /// The returned inserts are workspace-scoped — see <see cref="IScreenInsertResolver"/>.
    /// </summary>
    Task<ScreenInsertResolution> ResolveAsync(ScreenInsertResolutionRequest request, CancellationToken ct);
}

/// <summary>
/// Everything one insert resolution needs. <see cref="Config"/> carries the insert requests
/// (manual content), the surface mode and the limits/fit settings; <see cref="PlannedInserts"/>
/// carries the agent plan's requests, already extracted from its JSON by the caller.
/// </summary>
internal sealed record ScreenInsertResolutionRequest(
    VideoCompileStepConfig Config,
    VideoAnalysisArtifact Artifact,
    OutputTimeline Timeline,
    IMediaWorkspace Workspace,
    VideoAnalysisMedia CanonicalMedia,
    Guid ProjectId,
    Guid ExecutionId,
    int StepOrder,
    IReadOnlyList<StepOutputHistoryEntry> StepOutputHistory,
    IReadOnlyList<ScreenInsert>? PlannedInserts,
    string? PlanProblem,
    ScreenInsertPlanOrigin PlanOrigin,
    bool SourcesNormalizedToCanvas,
    bool CoverFit = false,
    IReadOnlyDictionary<int, CropFocus>? CropFocus = null,
    IReadOnlyList<GeneratedScreenInsert>? GeneratedScreenContent = null,
    Func<int, ReframeFitTimeline?>? FitTimeline = null,
    Func<string, Task>? ReportProgress = null);

/// <summary>
/// The outcome of one resolution. The inserts are bound to the <c>IMediaWorkspace</c> supplied to
/// <see cref="IScreenInsertResolver.ResolveAsync"/>: their local scratch paths live exactly as
/// long as that workspace and are invalid once it is released.
/// </summary>
internal sealed class ScreenInsertResolution
{
    internal ScreenInsertResolution(IReadOnlyList<ResolvedScreenInsert> inserts, JsonObject node)
    {
        Inserts = inserts;
        Node = node;
    }

    public IReadOnlyList<ResolvedScreenInsert> Inserts { get; }

    public JsonObject Node { get; }
}

/// <summary>Where the agent plan's insert request came from: an ordinary plan or an accepted pin.</summary>
internal enum ScreenInsertPlanOrigin
{
    Plan,
    Pinned
}

/// <summary>The origin of one insert request, and the exact word the report node shows for it.</summary>
internal enum ScreenInsertOrigin
{
    Plan,
    Pinned,
    Config,
    Generated
}

internal static class ScreenInsertOriginWords
{
    internal static string Word(this ScreenInsertOrigin origin) => origin switch
    {
        ScreenInsertOrigin.Plan => "plan",
        ScreenInsertOrigin.Pinned => "pinned",
        ScreenInsertOrigin.Config => "config",
        _ => "generated"
    };
}

/// <summary>One generated ScreenContent clip offered to the resolver as an insert request.</summary>
internal sealed record GeneratedScreenInsert(string RegionId, string StorageKey);

/// <summary>
/// The shared tracked-screen-insert resolver: deterministic geometry and validation for every
/// plate, from the analyze artifact's tracking data mapped through <see cref="OutputTimeline"/>.
/// Never model-supplied numbers — the plan contributes only an offered region id and a rendered
/// asset it performed itself.
/// </summary>
internal sealed class ScreenInsertResolver : IScreenInsertResolver
{
    internal const double InsertDipMinSec = 0.08;

    private static readonly Regex BlackDetectPattern = new(
        @"black_start:\s*(?<start>[0-9.]+)\s+black_end:\s*(?<end>[0-9.]+)",
        RegexOptions.Compiled);

    private static bool? _perspectiveAvailableCache;

    private static readonly SemaphoreSlim PerspectiveProbeLock = new(1, 1);

    internal static void ResetPerspectiveAvailabilityCacheForTests() => _perspectiveAvailableCache = null;

    private readonly IProjectFileWorkspace _projectFiles;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMediaProbe _mediaProbe;
    private readonly IVideoToolRunner _videoToolRunner;
    private readonly VideoEditingOptions _options;
    private readonly ILogger<ScreenInsertResolver> _logger;

    public ScreenInsertResolver(
        IProjectFileWorkspace projectFiles,
        IServiceScopeFactory scopeFactory,
        IMediaProbe mediaProbe,
        IVideoToolRunner videoToolRunner,
        IOptions<VideoEditingOptions> options,
        ILogger<ScreenInsertResolver> logger)
    {
        _projectFiles = projectFiles;
        _scopeFactory = scopeFactory;
        _mediaProbe = mediaProbe;
        _videoToolRunner = videoToolRunner;
        _options = options.Value;
        _logger = logger;
    }

    private sealed record DroppedInsert(string RegionId, string Reason);

    private sealed record InsertRequest(string RegionId, string? AssetKey, Guid? ProjectFileId, ScreenInsertOrigin Origin, InsertContentFit? Fit = null, InsertContentRef? ContentRef = null);

    public async Task<ScreenInsertResolution> ResolveAsync(ScreenInsertResolutionRequest request, CancellationToken ct)
    {
        VideoCompileStepConfig config = request.Config;
        VideoAnalysisArtifact artifact = request.Artifact;
        OutputTimeline timeline = request.Timeline;
        IMediaWorkspace workspace = request.Workspace;
        VideoAnalysisMedia canonicalMedia = request.CanonicalMedia;
        bool sourcesNormalizedToCanvas = request.SourcesNormalizedToCanvas;
        bool coverFit = request.CoverFit;
        IReadOnlyDictionary<int, CropFocus>? cropFocus = request.CropFocus;
        Func<int, ReframeFitTimeline?>? fitTimeline = request.FitTimeline;

        Task ReportProgressAsync(string message) => request.ReportProgress?.Invoke(message) ?? Task.CompletedTask;

        var node = new JsonObject { ["enabled"] = true, ["applied"] = false, ["appliedInsertCount"] = 0, ["unavailable"] = false };
        List<DroppedInsert> dropped = new();
        var contentOrigins = new Dictionary<string, (string Origin, Guid? FileId)>(StringComparer.Ordinal);
        var contentFileIds = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        var registeredContentFiles = new Dictionary<string, ProjectWorkspaceFile>(StringComparer.Ordinal);
        var bridgedContent = new Dictionary<Guid, (string Path, JsonObject? Node)>();
        var contentDips = new Dictionary<string, JsonObject>(StringComparer.Ordinal);

        JsonObject Finish(List<ResolvedScreenInsert> resolved)
        {
            node["applied"] = resolved.Count > 0;
            node["appliedInsertCount"] = resolved.Count;
            node["appliedInserts"] = new JsonArray(resolved.Select(r => (JsonNode)AppliedInsertNode(r)).ToArray());
            node["droppedInserts"] = new JsonArray(dropped.Select(d => (JsonNode)new JsonObject
            {
                ["regionId"] = d.RegionId,
                ["reason"] = d.Reason
            }).ToArray());
            return node;
        }

        JsonObject AppliedInsertNode(ResolvedScreenInsert r)
        {
            var applied = new JsonObject
            {
                ["regionId"] = r.RegionId,
                ["surface"] = r.Mesh is null ? "planar" : "mesh",
                ["meshRows"] = r.Mesh?.Rows ?? 1,
                ["meshCols"] = r.Mesh?.Cols ?? 1,
                ["matted"] = r.Matte is not null,
                ["matteAgreement"] = r.Matte is null ? null : Math.Round(r.Matte.Score, 3),
                ["contentOrigin"] = contentOrigins.TryGetValue(r.RegionId, out var o) ? o.Origin : null,
                ["contentProjectFileId"] = contentOrigins.TryGetValue(r.RegionId, out var f) && f.FileId is Guid id ? id.ToString() : null,
                ["contentFileId"] = contentFileIds.TryGetValue(r.RegionId, out Guid? contentId) && contentId is Guid file ? file.ToString() : null,
                ["contentFit"] = r.ContentPrefilter is null ? "stretch" : r.ContentPrefilter.StartsWith("pad=", StringComparison.Ordinal) ? "contain" : "cover"
            };
            if (contentDips.TryGetValue(r.RegionId, out JsonObject? dips))
                applied["contentDips"] = dips.DeepClone();
            return applied;
        }

        var requests = new List<InsertRequest>();
        IReadOnlyList<ProjectWorkspaceFile>? projectFiles = null;
        async Task<IReadOnlyList<ProjectWorkspaceFile>> ProjectFilesAsync() =>
            projectFiles ??= await _projectFiles.ListFilesAsync(request.ProjectId, ct) ?? [];

        string? planProblem = request.PlanProblem;
        foreach (ScreenInsert planned in request.PlannedInserts ?? [])
            requests.Add(new InsertRequest(planned.RegionId, planned.RenderedAssetStorageKey, ProjectFileId: null,
                Origin: request.PlanOrigin == ScreenInsertPlanOrigin.Pinned ? ScreenInsertOrigin.Pinned : ScreenInsertOrigin.Plan));

        if (config.InsertContentProjectFileId is not null || config.InsertContentRef is not null || config.InsertContents is { Count: > 0 })
        {
            HashSet<string> planned = new(requests.Select(r => r.RegionId), StringComparer.Ordinal);
            HashSet<string> offered = new(artifact.OfferedInsertRegionIds ?? [], StringComparer.Ordinal);
            foreach (VideoInsertRegionTrack region in (artifact.InsertRegions ?? [])
                         .Where(r => r.Method != "feature" && offered.Contains(r.Id) && !planned.Contains(r.Id))
                         .OrderByDescending(r => r.Confidence)
                         .ThenBy(r => r.Id, StringComparer.Ordinal))
            {
                if (InsertContentSelector.Pick(config, region) is { } c)
                    requests.Add(c.Ref is { Kind: InsertContentRef.ProjectFileKind, ProjectFileId: not null }
                        ? new InsertRequest(region.Id, AssetKey: null, ProjectFileId: c.Ref.ProjectFileId, Origin: ScreenInsertOrigin.Config, Fit: c.Fit)
                        : new InsertRequest(region.Id, AssetKey: null, ProjectFileId: null, Origin: ScreenInsertOrigin.Config, Fit: c.Fit, ContentRef: c.Ref));
            }
        }

        foreach (GeneratedScreenInsert generated in request.GeneratedScreenContent ?? [])
        {
            if (requests.Any(r => string.Equals(r.RegionId, generated.RegionId, StringComparison.Ordinal)))
            {
                dropped.Add(new DroppedInsert(generated.RegionId, "region_already_requested"));
                continue;
            }

            requests.Add(new InsertRequest(generated.RegionId, generated.StorageKey, ProjectFileId: null, Origin: ScreenInsertOrigin.Generated));
        }

        node["requested"] = requests.Count;
        if (requests.Count == 0)
        {
            if (planProblem is not null)
                node["reason"] = planProblem;
            return new ScreenInsertResolution([], Finish([]));
        }

        if (!await IsPerspectiveAvailableAsync(ct))
        {
            _logger.LogWarning(
                "VideoCompile step {StepOrder}: perspective/alphamerge filters unavailable in this ffmpeg build; skipping all screen inserts.",
                request.StepOrder);
            node["unavailable"] = true;
            node["reason"] = "The ffmpeg build in this container does not expose the perspective and alphamerge filters.";
            return new ScreenInsertResolution([], Finish([]));
        }

        Dictionary<string, VideoInsertRegionTrack> trackById =
            (artifact.InsertRegions ?? []).ToDictionary(r => r.Id, StringComparer.Ordinal);
        HashSet<string> offeredInsertRegionIds = new(artifact.OfferedInsertRegionIds ?? [], StringComparer.Ordinal);

        double minConfidence = Math.Clamp(config.MinInsertConfidence, 0, 1);
        int maxInserts = Math.Max(0, config.MaxInserts);
        int maxExprKeyframes = Math.Clamp(config.MaxInsertExprKeyframes, 2, 5000);
        double overscan = Math.Clamp(config.InsertOverscan, 0, 0.1);
        double minCurvature = Math.Max(0, config.MinInsertCurvature);
        double meshTolerancePx = Math.Clamp(config.InsertMeshTolerancePx, 0.05, 8.0);
        int maxMeshCells = Math.Clamp(config.MaxInsertMeshCells, 1, 64);
        string expectedAssetKeyPrefix = $"projects/{request.ProjectId}/outputFiles/{request.ExecutionId:D}/";

        var seenRegionIds = new HashSet<string>(StringComparer.Ordinal);
        List<ResolvedScreenInsert> resolved = new();
        foreach (InsertRequest insert in requests)
        {
            if (!offeredInsertRegionIds.Contains(insert.RegionId) ||
                !trackById.TryGetValue(insert.RegionId, out VideoInsertRegionTrack? track))
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "unknown_region_id"));
                continue;
            }

            if (!seenRegionIds.Add(insert.RegionId))
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "duplicate_region_id"));
                continue;
            }

            if (resolved.Count >= maxInserts)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "max_inserts_exceeded"));
                continue;
            }

            if (track.Confidence < minConfidence)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "confidence_below_threshold"));
                continue;
            }

            if (track.Keyframes is not { Count: > 0 })
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "no_tracking_keyframes"));
                continue;
            }

            InsertContentRefResolver.Resolution? contentResolution = insert.ContentRef is { } contentRef
                ? await InsertContentRefResolver.ResolveDetailedAsync(contentRef, request.ProjectId, request.StepOutputHistory, _scopeFactory, ct)
                : null;
            ProjectWorkspaceFile? contentFile = contentResolution is not null
                ? contentResolution.File
                : await ResolveInsertContentFileAsync(insert, expectedAssetKeyPrefix, ProjectFilesAsync);
            if (contentFile is { Id: var contentFileId } && contentFileId == Guid.Empty)
            {
                contentFile = await RegisterInsertContentFileAsync(request.ProjectId, contentFile, ProjectFilesAsync, registeredContentFiles, ct);
                if (contentFile is null)
                {
                    dropped.Add(new DroppedInsert(insert.RegionId, "content_not_in_project"));
                    continue;
                }
            }

            ProjectWorkspaceFile? reportingFile = contentFile;
            if (reportingFile is null && insert.Origin == ScreenInsertOrigin.Generated && insert.AssetKey is { Length: > 0 } generatedKey)
                reportingFile = await RegisterGeneratedInsertFileAsync(
                    request.ProjectId, generatedKey, ProjectFilesAsync, registeredContentFiles, ct);

            string? insertAssetKey;
            if (contentFile is not null)
            {
                if (!IsInsertableMime(contentFile.MimeType))
                {
                    dropped.Add(new DroppedInsert(insert.RegionId, "content_not_video_or_image"));
                    continue;
                }

                insertAssetKey = contentFile.StorageKey;
            }
            else if (insert.ContentRef is not null)
            {
                dropped.Add(new DroppedInsert(insert.RegionId,
                    contentResolution?.FailureCode == StepResultSourceResolver.NotPlayableCode ? "content_not_playable" : "content_not_found"));
                continue;
            }
            else if (insert.ProjectFileId is not null)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "content_not_in_project"));
                continue;
            }
            else if (insert.Origin == ScreenInsertOrigin.Pinned)
            {
                insertAssetKey = PinnedPlanTrust.AcceptPinnedKey(insert.AssetKey, request.ProjectId);
                if (insertAssetKey is null)
                {
                    dropped.Add(new DroppedInsert(insert.RegionId, "invalid_asset_storage_key"));
                    continue;
                }
            }
            else if (insert.Origin == ScreenInsertOrigin.Generated)
            {
                insertAssetKey = insert.AssetKey!;
            }
            else
            {
                insertAssetKey = RenderedAssetKeyPolicy.NormalizeRenderedAssetKey(insert.AssetKey, expectedAssetKeyPrefix);
                if (insertAssetKey is null)
                {
                    dropped.Add(new DroppedInsert(insert.RegionId, "invalid_asset_storage_key"));
                    continue;
                }

                if (!string.Equals(insertAssetKey, insert.AssetKey, StringComparison.Ordinal))
                {
                    _logger.LogWarning(
                        "VideoCompile step {StepOrder}: insert for region {RegionId} named a RenderedAssetStorageKey outside this execution's own outputFiles prefix ({Named}); re-anchoring to this execution's prefix and using {Repaired}.",
                        request.StepOrder, insert.RegionId, insert.AssetKey, insertAssetKey);
                }
            }

            (double Start, double End)? outputWindow = timeline.MapWindowToOutput(track.StartSec, track.EndSec, track.SourceIndex);
            if (outputWindow is null)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "cut_away"));
                continue;
            }

            outputWindow = timeline.ExtendToSegmentEnd(outputWindow.Value, TrackEndHoldSec(canonicalMedia));

            outputWindow = timeline.ClipAwayTransitionOverlaps(outputWindow.Value.Start, outputWindow.Value.End);
            if (outputWindow is null)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "window_consumed_by_transition_overlap"));
                continue;
            }

            SourceCanvasFit fit = SourceCanvasFit.Identity(canonicalMedia);
            if (sourcesNormalizedToCanvas)
            {
                VideoAnalysisMedia? trackSourceMedia = (artifact.Sources ?? [])
                    .FirstOrDefault(s => s.SourceIndex == track.SourceIndex)?.Media;
                if (trackSourceMedia is not null)
                    fit = SourceCanvasFit.For(trackSourceMedia, canonicalMedia, coverFit, cropFocus?.GetValueOrDefault(track.SourceIndex));
            }

            fit = fit with
            {
                Timeline = fitTimeline?.Invoke(track.SourceIndex),
                ReframeBreakpoints = ReframeBreakpointsFor(config, track.SourceIndex)
            };

            VideoInsertChromaKey? matte = config.EnableInsertMatte ? track.ChromaKey : null;

            double effectiveOverscan = InsertCompositeGeometry.EffectiveOverscan(overscan, matte is not null);

            List<(long Frame, VideoInsertQuadKeyframe K)> sampled = SampleInsertKeyframes(
                track, timeline, canonicalMedia, outputWindow.Value, maxExprKeyframes);

            IReadOnlyList<InsertQuadFrame> keyframes = BuildInsertKeyframes(
                track, timeline, canonicalMedia, outputWindow.Value, maxExprKeyframes, effectiveOverscan, fit);
            if (keyframes.Count == 0)
            {
                dropped.Add(new DroppedInsert(insert.RegionId, "no_keyframes_survive_cut"));
                continue;
            }

            InsertMeshPlan? meshPlan = config.InsertSurface switch
            {
                InsertSurfaceMode.Planar => null,
                InsertSurfaceMode.Mesh => BuildInsertMeshPlan(sampled, canonicalMedia, effectiveOverscan, meshTolerancePx, maxMeshCells, fit),
                _ => track.MeanCurvature >= minCurvature
                    ? BuildInsertMeshPlan(sampled, canonicalMedia, effectiveOverscan, meshTolerancePx, maxMeshCells, fit)
                    : null
            };

            if (meshPlan is not null)
            {
                _logger.LogInformation(
                    "VideoCompile step {StepOrder}: insert region {RegionId} measured curved (curvature {Curvature:F4}); compositing with a {Rows}x{Cols} mesh warp.",
                    request.StepOrder, insert.RegionId, track.MeanCurvature, meshPlan.Rows, meshPlan.Cols);
            }

            await ReportProgressAsync(
                $"Insert {insert.RegionId}: " +
                (meshPlan is null ? "flat corner pin" : $"{meshPlan.Rows}x{meshPlan.Cols} mesh warp") +
                (matte is null ? ", no silhouette matte" : $", silhouette matte (agreement {matte.Score:P0})"));

            string rawExtension = Path.GetExtension(insertAssetKey);
            string extension = RenderedAssetKeyPolicy.AllowedRenderedAssetExtensions.Contains(rawExtension) || RenderedAssetKeyPolicy.AllowedInsertImageExtensions.Contains(rawExtension)
                ? rawExtension
                : ".mp4";
            string assetVirtualPath = $"insert-asset-{Guid.NewGuid():N}{extension}";
            MediaProbeResult contentProbe;
            try
            {
                await workspace.StageAsync(insertAssetKey, assetVirtualPath, ct);

                contentProbe = await _mediaProbe.ProbeAsync(workspace, assetVirtualPath, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "VideoCompile step {StepOrder}: rendered asset for insert region {RegionId} could not be downloaded/probed; dropping this insert.",
                    request.StepOrder, insert.RegionId);
                dropped.Add(new DroppedInsert(insert.RegionId, "asset_download_or_probe_failed"));
                continue;
            }

            string localAssetPath = await workspace.MaterializeAsync(assetVirtualPath, ct);

            string? contentAudioPath = contentProbe.AudioCodec is not null && contentProbe.DurationSec > 0
                ? localAssetPath
                : null;

            if (matte is not null)
            {
                _logger.LogInformation(
                    "VideoCompile step {StepOrder}: insert region {RegionId} matted to its own silhouette " +
                    "(key #{R:X2}{G:X2}{B:X2}, similarity {Similarity:F3}, agreement {Score:F3}).",
                    request.StepOrder, insert.RegionId, matte.R, matte.G, matte.B, matte.Similarity, matte.Score);
            }

            InsertContentFitFilter.InsertContentFitPlan? contentFit = InsertContentFitFilter.Resolve(
                insert.Fit ?? config.InsertFit, contentProbe.Width, contentProbe.Height, track.MeanAspectRatio,
                authoredForPlate: contentFile is null);
            string? contentPrefilter = InsertContentFitFilter.Build(contentFit);

            IReadOnlyList<(double StartSec, double EndSec)>? removedDips = null;
            if (contentFile is not null && config.InsertContentDips != InsertContentDipMode.Keep &&
                contentFile.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            {
                if (!bridgedContent.TryGetValue(contentFile.Id, out (string Path, JsonObject? Node) bridged))
                {
                    bridged = await BridgeInsertContentDipsAsync(workspace, localAssetPath, contentProbe, config.InsertContentDips, ct);
                    bridgedContent[contentFile.Id] = bridged;
                    if (bridged.Node is not null)
                    {
                        await ReportProgressAsync(
                            $"Insert content \"{contentFile.OriginalFileName}\": {bridged.Node["intervals"]!.AsArray().Count} dip(s) to black " +
                            (config.InsertContentDips == InsertContentDipMode.Cut ? "removed" : "bridged with the last good frame"));
                    }
                }

                localAssetPath = bridged.Path;
                if (bridged.Node is not null)
                {
                    contentDips[insert.RegionId] = bridged.Node;
                    if (bridged.Node["applied"]?.GetValue<bool>() == true &&
                        string.Equals(bridged.Node["treatment"]?.GetValue<string>(), nameof(InsertContentDipMode.Cut), StringComparison.Ordinal))
                    {
                        removedDips = bridged.Node["intervals"]!.AsArray()
                            .Select(i => (StartSec: i!["startSec"]!.GetValue<double>(), EndSec: i!["endSec"]!.GetValue<double>()))
                            .ToList();
                    }
                }
            }

            bool smearOverscan = matte is not null && effectiveOverscan > 0 && meshPlan is null;
            double contentOverscan = 0;
            if (matte is not null && effectiveOverscan > 0 && !smearOverscan)
            {
                contentPrefilter = InsertContentFitFilter.Append(
                    contentPrefilter, InsertContentFitFilter.OverscanPad(effectiveOverscan));
                contentOverscan = Math.Clamp(effectiveOverscan, 0, 1);
            }

            IReadOnlyList<InsertQuadFrame> plateKeyframes = BuildInsertKeyframes(
                track, timeline, canonicalMedia, outputWindow.Value, maxExprKeyframes, 0, fit);

            InsertPrescale? prescale = meshPlan is null
                ? ComputeInsertPrescale(track, timeline, canonicalMedia, outputWindow.Value, effectiveOverscan, smearOverscan, fit)
                : null;

            resolved.Add(new ResolvedScreenInsert(
                insert.RegionId, localAssetPath, outputWindow.Value.Start, outputWindow.Value.End,
                keyframes, canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30, canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1,
                meshPlan, matte, insertAssetKey, contentPrefilter, plateKeyframes,
                TransferReflections: matte is not null && config.InsertReflections,
                ContentKeyframes: smearOverscan ? plateKeyframes : null,
                ContentAudioLocalPath: contentAudioPath,
                ContentAudioDurationSec: contentAudioPath is null ? 0 : contentProbe.DurationSec,
                ContentName: VideoAnalyzeStepExecutor.SanitizeUserName(contentFile?.OriginalFileName, "insert content"),
                Prescale: prescale,
                RemovedContentDips: removedDips,
                ContentFit: contentFit,
                ContentOverscan: contentOverscan,
                ContentIsVideo: contentFile is not null && contentFile.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase)));
            contentOrigins[insert.RegionId] = (insert.Origin.Word(), insert.ContentRef is null ? reportingFile?.Id : null);
            contentFileIds[insert.RegionId] = reportingFile?.Id;
        }

        InsertPlateGuardPlanner.Plan guardPlan = InsertPlateGuardPlanner.Build(
            artifact.InsertRegions, timeline, canonicalMedia, resolved,
            track =>
            {
                SourceCanvasFit fit = sourcesNormalizedToCanvas && (artifact.Sources ?? []).FirstOrDefault(s => s.SourceIndex == track.SourceIndex)?.Media is { } media
                    ? SourceCanvasFit.For(media, canonicalMedia, coverFit, cropFocus?.GetValueOrDefault(track.SourceIndex))
                    : SourceCanvasFit.Identity(canonicalMedia);
                return fit with
                {
                    Timeline = fitTimeline?.Invoke(track.SourceIndex),
                    ReframeBreakpoints = ReframeBreakpointsFor(config, track.SourceIndex)
                };
            },
            config.EnableInsertMatte, minConfidence, maxExprKeyframes);
        JsonObject finished = Finish(resolved);
        if (guardPlan.Report.Count > 0)
            finished["unfilledPlates"] = guardPlan.Report;

        resolved.AddRange(guardPlan.Guards);
        return new ScreenInsertResolution(resolved, finished);
    }

    internal static (Guid FileId, InsertContentFit? Fit)? PickInsertContent(VideoCompileStepConfig config, VideoInsertRegionTrack region) =>
        InsertContentSelector.Pick(config, region) is { Ref.ProjectFileId: Guid id } c ? (id, c.Fit) : null;

    internal static bool IsInsertableMime(string? mime) =>
        mime is not null &&
        (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
         mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase));

    private async Task<ProjectWorkspaceFile?> RegisterInsertContentFileAsync(
        Guid projectId,
        ProjectWorkspaceFile resolved,
        Func<Task<IReadOnlyList<ProjectWorkspaceFile>>> files,
        Dictionary<string, ProjectWorkspaceFile> registered,
        CancellationToken ct)
    {
        string key = resolved.StorageKey;
        if (!key.StartsWith($"projects/{projectId}/", StringComparison.Ordinal) || key.Contains("..", StringComparison.Ordinal)) return null;
        if (registered.TryGetValue(key, out ProjectWorkspaceFile? known)) return known;
        ProjectWorkspaceFile? existing = (await files()).FirstOrDefault(f => string.Equals(f.StorageKey, key, StringComparison.Ordinal));
        ProjectWorkspaceFile file = existing ?? await _projectFiles.RegisterStoredObjectAsync(
            projectId, key, resolved.OriginalFileName, resolved.MimeType, resolved.SizeBytes,
            SummaryStatus.Done, FileIndexingStatus.NotIndexed, ct, category: resolved.Category);
        registered[key] = file;
        return file;
    }

    private async Task<ProjectWorkspaceFile?> RegisterGeneratedInsertFileAsync(
        Guid projectId,
        string storageKey,
        Func<Task<IReadOnlyList<ProjectWorkspaceFile>>> files,
        Dictionary<string, ProjectWorkspaceFile> registered,
        CancellationToken ct)
    {
        var candidate = new ProjectWorkspaceFile(
            Guid.Empty, projectId, Path.GetFileName(storageKey), null, "agentFiles", storageKey,
            InsertMimeOf(storageKey), 0, DateTime.UnixEpoch, null);
        return await RegisterInsertContentFileAsync(projectId, candidate, files, registered, ct);
    }

    private static string InsertMimeOf(string storageKey) => Path.GetExtension(storageKey).ToLowerInvariant() switch
    {
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        _ => "video/mp4"
    };

    private static async Task<ProjectWorkspaceFile?> ResolveInsertContentFileAsync(
        InsertRequest request, string ownRenderPrefix, Func<Task<IReadOnlyList<ProjectWorkspaceFile>>> files)
    {
        if (request.ProjectFileId is Guid id)
            return (await files()).FirstOrDefault(f => f.Id == id);

        string? named = request.AssetKey?.Trim();
        if (string.IsNullOrEmpty(named))
            return null;

        if (Guid.TryParse(named, out Guid namedId))
            return (await files()).FirstOrDefault(f => f.Id == namedId);

        if (named.StartsWith(ownRenderPrefix, StringComparison.Ordinal) ||
            (!named.Contains("/userFiles/", StringComparison.Ordinal) && !named.Contains("/outputFiles/", StringComparison.Ordinal)))
            return null;

        return (await files()).FirstOrDefault(f => string.Equals(f.StorageKey, named, StringComparison.Ordinal));
    }

    internal static IReadOnlyList<double> ReframeBreakpointsFor(VideoCompileStepConfig config, int sourceIndex)
    {
        if (config.Reframes is not { Count: > 0 } reframes)
            return [];
        List<double> breaks = [];
        foreach (VideoReframe reframe in reframes.Where(r => r.SourceIndex == sourceIndex))
        {
            breaks.Add(reframe.StartSec);
            foreach (ReframeKeyframe key in reframe.Keyframes)
                breaks.Add(reframe.StartSec + key.AtSec);
            if (reframe.ToSec is { } to)
                breaks.Add(to);
        }

        breaks.Sort();
        return breaks.Distinct().ToList();
    }

    internal static IReadOnlyList<InsertQuadFrame> BuildInsertKeyframes(
        VideoInsertRegionTrack track,
        OutputTimeline timeline,
        VideoAnalysisMedia canonicalMedia,
        (double Start, double End) outputWindow,
        int maxKeyframes,
        double overscan,
        SourceCanvasFit? sourceFit = null)
    {
        SourceCanvasFit fit = sourceFit ?? SourceCanvasFit.Identity(canonicalMedia);

        var result = new List<InsertQuadFrame>();
        foreach ((long frame, VideoInsertQuadKeyframe k) in
                 SampleInsertKeyframes(track, timeline, canonicalMedia, outputWindow, maxKeyframes, fit.ReframeBreakpoints))
        {
            VideoInsertSurfaceQuad q = k.SurfaceCorners
                ?? new VideoInsertSurfaceQuad(k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3);

            double cx = (q.X0 + q.X1 + q.X2 + q.X3) / 4.0;
            double cy = (q.Y0 + q.Y1 + q.Y2 + q.Y3) / 4.0;
            SourceCanvasFit at = fit.At(k.TimeSec);
            double Ex(double x) => at.OffsetX + (cx + (x - cx) * (1 + overscan)) * at.Width;
            double Ey(double y) => at.OffsetY + (cy + (y - cy) * (1 + overscan)) * at.Height;

            result.Add(new InsertQuadFrame(
                frame,
                Ex(q.X0), Ey(q.Y0), Ex(q.X1), Ey(q.Y1), Ex(q.X2), Ey(q.Y2), Ex(q.X3), Ey(q.Y3)));
        }

        return result;
    }

    internal static InsertPrescale ComputeInsertPrescale(
        VideoInsertRegionTrack track,
        OutputTimeline timeline,
        VideoAnalysisMedia canonicalMedia,
        (double Start, double End) outputWindow,
        double effectiveOverscan,
        bool smearOverscan,
        SourceCanvasFit fit)
    {
        int canvasW = Math.Max(2, canonicalMedia.Width), canvasH = Math.Max(2, canonicalMedia.Height);
        IReadOnlyList<InsertQuadFrame> everyWarpKey = BuildInsertKeyframes(
            track, timeline, canonicalMedia, outputWindow, int.MaxValue, effectiveOverscan, fit);
        (int maskW, int maskH) = ScreenInsertFilterBuilder.PrescaleSize(everyWarpKey, canvasW, canvasH);
        (int contentW, int contentH) = (maskW, maskH);
        IReadOnlyList<InsertQuadFrame>? everyPlateKey = null;
        if (smearOverscan)
        {
            everyPlateKey = BuildInsertKeyframes(
                track, timeline, canonicalMedia, outputWindow, int.MaxValue, 0, fit);
            (contentW, contentH) = ScreenInsertFilterBuilder.PrescaleSize(everyPlateKey, canvasW, canvasH);
        }

        return new InsertPrescale(maskW, maskH, contentW, contentH,
            ScreenInsertFilterBuilder.QuadBounds(everyWarpKey, everyPlateKey));
    }

    private static (double X, double Y) Centroid(VideoInsertQuadKeyframe k) =>
        ((k.X0 + k.X1 + k.X2 + k.X3) / 4.0, (k.Y0 + k.Y1 + k.Y2 + k.Y3) / 4.0);

    internal static InsertMeshPlan? BuildInsertMeshPlan(
        IReadOnlyList<(long Frame, VideoInsertQuadKeyframe K)> sampled,
        VideoAnalysisMedia canonicalMedia,
        double overscan,
        double tolerancePx,
        int maxCells,
        SourceCanvasFit? sourceFit = null)
    {
        if (sampled.Count == 0)
            return null;

        SourceCanvasFit fit = sourceFit ?? SourceCanvasFit.Identity(canonicalMedia);

        var expanded = new List<(long Frame, (double X, double Y)[] Corners, InsertPlateBows Bows)>(sampled.Count);
        foreach ((long frame, VideoInsertQuadKeyframe k) in sampled)
        {
            (double cx, double cy) = Centroid(k);

            VideoInsertSurfaceQuad c = k.SurfaceCorners
                ?? new VideoInsertSurfaceQuad(k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3);
            cx = (c.X0 + c.X1 + c.X2 + c.X3) / 4.0;
            cy = (c.Y0 + c.Y1 + c.Y2 + c.Y3) / 4.0;
            SourceCanvasFit at = fit.At(k.TimeSec);
            double Ex(double x) => at.OffsetX + (cx + (x - cx) * (1 + overscan)) * at.Width;
            double Ey(double y) => at.OffsetY + (cy + (y - cy) * (1 + overscan)) * at.Height;

            expanded.Add((
                frame,
                [(Ex(c.X0), Ey(c.Y0)), (Ex(c.X1), Ey(c.Y1)), (Ex(c.X2), Ey(c.Y2)), (Ex(c.X3), Ey(c.Y3))],
                FromDto(k.Bows)));
        }

        InsertPlateBows medianBows = MedianBows(expanded.Select(e => e.Bows).ToList());
        if (medianBows.IsFlat)
            return null;

        double meanAcrossWidth = expanded.Average(e => EdgeLength(e.Corners[0], e.Corners[1]) + EdgeLength(e.Corners[2], e.Corners[3])) / 2;
        double meanAcrossHeight = expanded.Average(e => EdgeLength(e.Corners[0], e.Corners[2]) + EdgeLength(e.Corners[1], e.Corners[3])) / 2;

        (int rows, int cols) = InsertSurfaceMesh.ChooseDensity(
            medianBows, meanAcrossWidth, meanAcrossHeight, tolerancePx, maxCells);
        if (rows <= 1 && cols <= 1)
            return null;

        var frames = new List<InsertMeshFrame>(expanded.Count);
        foreach ((long frame, (double X, double Y)[] corners, InsertPlateBows bows) in expanded)
        {
            (double X, double Y)[][]? grid = InsertSurfaceMesh.BuildControlPoints(
                corners[0], corners[1], corners[2], corners[3], bows, rows, cols);

            if (grid is null)
                return null;

            frames.Add(new InsertMeshFrame(frame, grid));
        }

        return new InsertMeshPlan(rows, cols, frames);

        static double EdgeLength((double X, double Y) a, (double X, double Y) b) =>
            Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
    }

    internal static InsertPlateBows MedianBows(IReadOnlyList<InsertPlateBows> bows)
    {
        if (bows.Count == 0)
            return InsertPlateBows.Flat;

        return new InsertPlateBows(
            Edge(b => b.Top), Edge(b => b.Right), Edge(b => b.Bottom), Edge(b => b.Left));

        InsertEdgeBow Edge(Func<InsertPlateBows, InsertEdgeBow> pick) => new(
            ChromaQuadTracker.Median(bows.Select(b => pick(b).Bow).ToList()),
            ChromaQuadTracker.Median(bows.Select(b => pick(b).Skew).ToList()));
    }

    internal static InsertPlateBows FromDto(VideoInsertEdgeBows? dto) =>
        dto is null
            ? InsertPlateBows.Flat
            : new InsertPlateBows(
                new InsertEdgeBow(dto.TopBow, dto.TopSkew),
                new InsertEdgeBow(dto.RightBow, dto.RightSkew),
                new InsertEdgeBow(dto.BottomBow, dto.BottomSkew),
                new InsertEdgeBow(dto.LeftBow, dto.LeftSkew));

    internal static List<(long Frame, VideoInsertQuadKeyframe K)> SampleInsertKeyframes(
        VideoInsertRegionTrack track,
        OutputTimeline timeline,
        VideoAnalysisMedia canonicalMedia,
        (double Start, double End) outputWindow,
        int maxKeyframes,
        IReadOnlyList<double>? reframeBreakpoints = null)
    {
        int fpsNum = canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30;
        int fpsDen = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1;
        double fps = fpsNum / (double)fpsDen;
        const double Epsilon = 1e-6;

        var surviving = new List<(long Frame, VideoInsertQuadKeyframe K)>();
        foreach (VideoInsertQuadKeyframe k in track.Keyframes)
        {
            double? outSec = timeline.MapToOutputSec(k.TimeSec, track.SourceIndex);
            if (outSec is null || outSec.Value < outputWindow.Start - Epsilon || outSec.Value > outputWindow.End + Epsilon)
                continue;

            long frame = (long)Math.Round(Math.Max(0, outSec.Value - outputWindow.Start) * fps);
            surviving.Add((frame, k));
        }

        if (reframeBreakpoints is { Count: > 0 } breaks && track.Keyframes.Count > 0)
        {
            HashSet<long> already = [.. surviving.Select(s => s.Frame)];
            var added = new List<(long Frame, VideoInsertQuadKeyframe K)>();
            foreach (double at in breaks)
            {
                if (timeline.MapToOutputSec(at, track.SourceIndex) is not { } knotOut ||
                    knotOut < outputWindow.Start - Epsilon || knotOut > outputWindow.End + Epsilon)
                {
                    continue;
                }

                long knotFrame = (long)Math.Round(Math.Max(0, knotOut - outputWindow.Start) * fps);
                if (knotFrame > 0 && !already.Contains(knotFrame - 1))
                    added.Add((knotFrame - 1, QuadAt(track, at - 1.0 / fps)));
                if (!already.Contains(knotFrame))
                    added.Add((knotFrame, QuadAt(track, at)));
            }

            if (added.Count > 0)
            {
                surviving.AddRange(added);
                surviving.Sort((a, b) => a.Frame.CompareTo(b.Frame));
            }
        }

        if (surviving.Count == 0)
        {
            VideoInsertQuadKeyframe nearest = track.Keyframes
                .OrderBy(k => Math.Abs(k.TimeSec - (track.StartSec + track.EndSec) / 2))
                .First();
            surviving.Add((0, nearest));
        }

        List<(long Frame, VideoInsertQuadKeyframe K)> sampled;
        if (surviving.Count <= maxKeyframes)
        {
            sampled = surviving;
        }
        else
        {
            sampled = new List<(long, VideoInsertQuadKeyframe)>(maxKeyframes);
            for (int i = 0; i < maxKeyframes; i++)
            {
                int idx = (int)Math.Round(i * (surviving.Count - 1) / (double)(maxKeyframes - 1));
                sampled.Add(surviving[idx]);
            }
        }

        var deduped = new List<(long Frame, VideoInsertQuadKeyframe K)>(sampled.Count);
        long lastFrame = -1;
        foreach ((long frame, VideoInsertQuadKeyframe k) in sampled)
        {
            if (frame <= lastFrame && deduped.Count > 0)
                continue;
            lastFrame = frame;
            deduped.Add((frame, k));
        }

        return deduped;
    }

    internal static VideoInsertQuadKeyframe QuadAt(VideoInsertRegionTrack track, double sourceSec)
    {
        IReadOnlyList<VideoInsertQuadKeyframe> keys = track.Keyframes;
        if (sourceSec <= keys[0].TimeSec)
            return keys[0] with { TimeSec = sourceSec };
        if (sourceSec >= keys[^1].TimeSec)
            return keys[^1] with { TimeSec = sourceSec };

        for (int i = 0; i < keys.Count - 1; i++)
        {
            VideoInsertQuadKeyframe a = keys[i], b = keys[i + 1];
            if (sourceSec < a.TimeSec || sourceSec > b.TimeSec)
                continue;

            double span = b.TimeSec - a.TimeSec;
            double u = span <= 0 ? 0 : (sourceSec - a.TimeSec) / span;
            return new VideoInsertQuadKeyframe(
                sourceSec,
                Lerp(a.X0, b.X0, u), Lerp(a.Y0, b.Y0, u),
                Lerp(a.X1, b.X1, u), Lerp(a.Y1, b.Y1, u),
                Lerp(a.X2, b.X2, u), Lerp(a.Y2, b.Y2, u),
                Lerp(a.X3, b.X3, u), Lerp(a.Y3, b.Y3, u),
                a.Bows is { } ab && b.Bows is { } bb
                    ? new VideoInsertEdgeBows(
                        Lerp(ab.TopBow, bb.TopBow, u), Lerp(ab.TopSkew, bb.TopSkew, u),
                        Lerp(ab.RightBow, bb.RightBow, u), Lerp(ab.RightSkew, bb.RightSkew, u),
                        Lerp(ab.BottomBow, bb.BottomBow, u), Lerp(ab.BottomSkew, bb.BottomSkew, u),
                        Lerp(ab.LeftBow, bb.LeftBow, u), Lerp(ab.LeftSkew, bb.LeftSkew, u))
                    : null,
                a.SurfaceCorners is { } aq && b.SurfaceCorners is { } bq
                    ? new VideoInsertSurfaceQuad(
                        Lerp(aq.X0, bq.X0, u), Lerp(aq.Y0, bq.Y0, u),
                        Lerp(aq.X1, bq.X1, u), Lerp(aq.Y1, bq.Y1, u),
                        Lerp(aq.X2, bq.X2, u), Lerp(aq.Y2, bq.Y2, u),
                        Lerp(aq.X3, bq.X3, u), Lerp(aq.Y3, bq.Y3, u))
                    : null);
        }

        return keys[^1] with { TimeSec = sourceSec };
    }

    private static double Lerp(double a, double b, double u) => a + (b - a) * u;

    internal static double TrackEndHoldSec(VideoAnalysisMedia canvas) =>
        2.0 * (canvas.FpsDen > 0 ? canvas.FpsDen : 1) / (canvas.FpsNum > 0 ? canvas.FpsNum : 30);

    internal static List<(double Start, double End)> ParseBlackDetect(string? stderr)
    {
        var intervals = new List<(double Start, double End)>();
        foreach (Match m in BlackDetectPattern.Matches(stderr ?? string.Empty))
        {
            if (double.TryParse(m.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                double.TryParse(m.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) &&
                e > s)
            {
                intervals.Add((s, e));
            }
        }

        return intervals;
    }

    internal static string BuildInsertDipFilter(
        IReadOnlyList<(double Start, double End)> dips, InsertContentDipMode mode, int fpsNum, int fpsDen, double durationSec)
    {
        string terms = string.Join("+", dips.Select(d =>
            $"between(t,{FfmpegArgvFormat.Number(Math.Round(d.Start, 3))},{FfmpegArgvFormat.Number(Math.Round(d.End, 3))})"));
        string select = $"select='not({terms})'";
        if (mode == InsertContentDipMode.Cut)
            return (durationSec > 0 && VfrNormalize.Rate(fpsNum, fpsDen) is { } cutRate ? VfrNormalize.Head(cutRate, durationSec) : "")
                + $"{select},setpts=N/FRAME_RATE/TB";

        string filter = $"{select},fps=fps={fpsNum}/{fpsDen}:start_time=0";
        (double lastStart, double lastEnd) = dips.MaxBy(d => d.End);
        if (durationSec > 0 && lastEnd >= durationSec - 0.05)
            filter += $",tpad=stop_mode=clone:stop_duration={FfmpegArgvFormat.Number(Math.Round(durationSec - lastStart, 3))}";
        return filter;
    }

    private async Task<(string Path, JsonObject? Node)> BridgeInsertContentDipsAsync(
        IMediaWorkspace workspace, string localPath, MediaProbeResult probe, InsertContentDipMode mode, CancellationToken ct)
    {
        try
        {
            TimeSpan timeout = SourceTimeoutPolicy.Compile(_options);
            VideoToolResult detect = await workspace.RunFfmpegAsync(
                [
                    "-nostdin", "-hide_banner", "-nostats", "-loglevel", "info",
                    .. UserMediaInputFormats.InputOptions(), "-i", localPath, "-an",
                    "-vf", $"blackdetect=d={FfmpegArgvFormat.Number(InsertDipMinSec)}:pic_th=0.98:pix_th=0.10",
                    "-f", "null", "-"
                ],
                timeout, ct);
            List<(double Start, double End)> dips = detect.Succeeded ? ParseBlackDetect(detect.StdErr) : [];
            if (dips.Count == 0)
                return (localPath, null);

            var node = new JsonObject
            {
                ["treatment"] = mode.ToString(),
                ["intervals"] = new JsonArray(dips.Select(d => (JsonNode)new JsonObject
                {
                    ["startSec"] = Math.Round(d.Start, 3),
                    ["endSec"] = Math.Round(d.End, 3)
                }).ToArray()),
                ["totalSec"] = Math.Round(dips.Sum(d => d.End - d.Start), 3)
            };

            double blackSec = dips.Sum(d => d.End - d.Start);
            if (probe.DurationSec > 0 && blackSec >= probe.DurationSec * 0.9)
            {
                node["applied"] = false;
                node["reason"] = "content_mostly_black";
                return (localPath, node);
            }

            int fpsNum = probe.FpsNum > 0 ? probe.FpsNum : 30;
            int fpsDen = probe.FpsDen > 0 ? probe.FpsDen : 1;
            string outPath = await workspace.MaterializeAsync($"insert-content-{Guid.NewGuid():N}.mp4", ct);
            VideoToolResult bridge = await workspace.RunFfmpegAsync(
                [
                    "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
                    .. UserMediaInputFormats.InputOptions(), "-i", localPath, "-an",
                    "-vf", BuildInsertDipFilter(dips, mode, fpsNum, fpsDen, probe.DurationSec),
                    "-c:v", "libx264", "-crf", "16", "-preset", "veryfast", "-pix_fmt", "yuv420p", outPath
                ],
                timeout, ct);
            if (!bridge.Succeeded)
            {
                _logger.LogWarning(
                    "VideoCompile: bridging dips in insert content failed (exitCode={ExitCode}); compositing the content unchanged.",
                    bridge.ExitCode);
                node["applied"] = false;
                node["reason"] = "bridge_failed";
                return (localPath, node);
            }

            node["applied"] = true;
            return (outPath, node);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "VideoCompile: dip detection on insert content failed; compositing the content unchanged.");
            return (localPath, null);
        }
    }

    private async Task<bool> IsPerspectiveAvailableAsync(CancellationToken ct)
    {
        if (_perspectiveAvailableCache.HasValue)
            return _perspectiveAvailableCache.Value;

        await PerspectiveProbeLock.WaitAsync(ct);
        try
        {
            if (_perspectiveAvailableCache.HasValue)
                return _perspectiveAvailableCache.Value;

            try
            {
                VideoToolResult result = await _videoToolRunner.RunFfmpegAsync(
                    new[] { "-hide_banner", "-filters" }, TimeSpan.FromSeconds(15), ct);
                _perspectiveAvailableCache = result.Succeeded &&
                    result.StdOut.Contains("perspective", StringComparison.Ordinal) &&
                    result.StdOut.Contains("alphamerge", StringComparison.Ordinal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "VideoCompile: perspective/alphamerge availability probe failed; treating as unavailable.");
                _perspectiveAvailableCache = false;
            }

            return _perspectiveAvailableCache.Value;
        }
        finally
        {
            PerspectiveProbeLock.Release();
        }
    }
}
