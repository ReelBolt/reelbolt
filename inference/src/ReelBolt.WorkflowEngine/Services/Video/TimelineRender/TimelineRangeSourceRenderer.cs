using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>What to render: one pinned revision of one edit timeline, optionally a frame range of it.</summary>
/// <param name="Revision">The pinned revision; null reads the timeline's current one.</param>
/// <param name="InFrame">First timeline frame (inclusive); null with no out frame is the whole timeline.</param>
/// <param name="OutFrame">End timeline frame (exclusive).</param>
/// <param name="StepId">The step the range is rendered for; only names a scratch folder.</param>
public sealed record TimelineRangeRenderRequest(
    Guid ProjectId,
    Guid TimelineId,
    int? Revision,
    long? InFrame,
    long? OutFrame,
    Guid ExecutionId,
    Guid StepId,
    Guid OrganizationId,
    Guid? UserId,
    Guid? StepResultId,
    Func<string, int, Task>? Progress = null);

/// <summary>The outcome of a range render: the stored mezzanine and its time map, or a named failure.</summary>
public sealed record TimelineRangeRenderResult(
    string? StorageKey,
    TimelineTimeMap? TimeMap,
    int? Revision,
    bool Reused,
    string? Code,
    string? Message)
{
    /// <summary>True when the mezzanine exists and the map describes it.</summary>
    public bool Succeeded => Code is null && StorageKey is not null && TimeMap is not null;

    /// <summary>A failure with a named code.</summary>
    public static TimelineRangeRenderResult Fail(string code, string message, int? revision = null) => new(null, null, revision, false, code, message);
}

/// <summary>Renders a timeline range once to a Master-quality mezzanine other steps analyse as a normal source.</summary>
public interface ITimelineRangeSourceRenderer
{
    /// <summary>Renders (or finds) the mezzanine of the request's range and returns its storage key and time map.</summary>
    Task<TimelineRangeRenderResult> RenderAsync(TimelineRangeRenderRequest request, CancellationToken ct);
}

/// <summary>Turns a document into the mezzanine file; the one place the renderer touches ffmpeg, replaceable in tests.</summary>
public interface ITimelineRangeEncoder
{
    /// <summary>Encodes <paramref name="document"/> by <paramref name="config"/> into <paramref name="outputPath"/>.</summary>
    Task EncodeAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        CancellationToken ct);
}

/// <summary>The production encoder: <see cref="TimelineRenderer"/> to an mp4, then a stream copy into matroska.</summary>
public sealed class TimelineRendererRangeEncoder : ITimelineRangeEncoder
{
    private readonly ILogger<TimelineRendererRangeEncoder> _logger;
    private readonly IContentModerationGate? _moderation;
    private readonly int _moderationMaxChars;

    public TimelineRendererRangeEncoder(
        ILogger<TimelineRendererRangeEncoder> logger,
        IContentModerationGate? moderation = null,
        IOptions<ContentModerationOptions>? moderationOptions = null)
    {
        _logger = logger;
        _moderation = moderation;
        _moderationMaxChars = moderationOptions?.Value.MaxTextChars ?? 8000;
    }

    public async Task EncodeAsync(
        EditTimeline document,
        TimelineRenderStepConfig config,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets,
        string outputPath,
        TimelineRenderEnvironment environment,
        CancellationToken ct)
    {
        string rendered = Path.Combine(Path.GetDirectoryName(outputPath)!, "range-render.mp4");
        await new TimelineRenderer(_logger, _moderation, _moderationMaxChars)
            .RenderAsync(document, config, assets, rendered, environment, ct);

        VideoToolResult remux = await environment.Runner.RunFfmpegAsync(
            ["-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-i", rendered, "-map", "0", "-c", "copy", outputPath],
            environment.Timeout, ct);
        if (!remux.Succeeded)
            throw new TimelineRenderException("The range render could not be packaged.");
    }
}

/// <summary>
/// Renders <c>[in, out)</c> of one pinned timeline revision through <see cref="TimelineRenderer"/> (the same planner, region cache
/// and asset checks as the TimelineRender step) as a Master-quality mezzanine stored under
/// <c>projects/{p}/agentFiles/timeline-range/{hash}.mkv</c>, where the hash covers the timeline, revision, range and
/// <see cref="RendererVersion"/>. An object already there is reused after a HEAD.
/// </summary>
public sealed class TimelineRangeSourceRenderer : ITimelineRangeSourceRenderer
{
    /// <summary>Bump when the mezzanine or its time map would differ for the same timeline, revision and range.</summary>
    public const string RendererVersion = "timeline-range-1";

    /// <summary>The folder under the project's agentFiles the mezzanines live in.</summary>
    public const string FolderName = "timeline-range";

    /// <summary>The end of a manifest's object name, beside the mezzanine it describes.</summary>
    public const string ManifestSuffix = ".manifest.json";

    private const long MaxManifestBytes = 4096;

    private sealed record MezzanineManifest(string Sha256, string? Version);

    private static readonly JsonSerializerOptions DocumentJsonOptions = EditTimelineJson.Options;

    private readonly IProjectFileWorkspace _workspace;
    private readonly IMediaProbe _probe;
    private readonly IVideoToolRunner _runner;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly VideoEditingOptions _options;
    private readonly ITimelineRangeEncoder _encoder;
    private readonly IScratchDiskGuard? _scratchGuard;
    private readonly IMediaWorkspaceFactory? _mediaWorkspaces;
    private readonly ILogger<TimelineRangeSourceRenderer> _logger;

    public TimelineRangeSourceRenderer(
        IProjectFileWorkspace workspace,
        IMediaProbe probe,
        IVideoToolRunner runner,
        IServiceScopeFactory scopeFactory,
        IOptions<VideoEditingOptions> options,
        ITimelineRangeEncoder encoder,
        ILogger<TimelineRangeSourceRenderer> logger,
        IScratchDiskGuard? scratchGuard = null,
        IMediaWorkspaceFactory? mediaWorkspaces = null)
    {
        _workspace = workspace;
        _probe = probe;
        _runner = runner;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _encoder = encoder;
        _logger = logger;
        _scratchGuard = scratchGuard;
        _mediaWorkspaces = mediaWorkspaces;
    }

    /// <summary>The content hash naming a mezzanine: timeline, revision, resolved range and renderer version.</summary>
    public static string ContentHash(Guid timelineId, int revision, long inFrame, long outFrame, string inputsDigest = "") =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{timelineId:D}|{revision}|{inFrame}|{outFrame}|{RendererVersion}|{inputsDigest}"))).ToLowerInvariant();

    /// <summary>True when <paramref name="storageKey"/> has exactly the shape of a mezzanine key of <paramref name="projectId"/>.</summary>
    public static bool IsMezzanineKey(Guid projectId, string storageKey) =>
        storageKey.StartsWith($"projects/{projectId:D}/agentFiles/{FolderName}/", StringComparison.Ordinal)
        && System.Text.RegularExpressions.Regex.IsMatch(
            storageKey[$"projects/{projectId:D}/agentFiles/{FolderName}/".Length..], "^[0-9a-f]{64}\\.mkv$");

    /// <summary>The storage key of the manifest binding the mezzanine with <paramref name="contentHash"/> to the bytes the renderer wrote.</summary>
    public static string ManifestKeyFor(Guid projectId, string contentHash) =>
        $"projects/{projectId:D}/agentFiles/{FolderName}/{contentHash}{ManifestSuffix}";

    /// <summary>The storage key of the mezzanine with <paramref name="contentHash"/>.</summary>
    public static string StorageKeyFor(Guid projectId, string contentHash) =>
        $"projects/{projectId:D}/agentFiles/{FolderName}/{contentHash}.mkv";

    public async Task<TimelineRangeRenderResult> RenderAsync(TimelineRangeRenderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Guid projectId = request.ProjectId;

        using IServiceScope scope = _scopeFactory.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

        EditTimelineEntity? timeline = await db.EditTimelines.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == request.TimelineId && t.ProjectId == projectId && t.DeletedAt == null, ct);
        if (timeline is null)
            return TimelineRangeRenderResult.Fail(AppsOnTimeline.TimelineNotFoundCode, "The timeline does not exist in this project.");

        int revision = request.Revision ?? timeline.Revision;
        string? documentJson = revision == timeline.Revision
            ? timeline.DocumentJson
            : await db.EditTimelineSnapshots.AsNoTracking()
                .Where(s => s.TimelineId == timeline.Id && s.Revision == revision)
                .Select(s => s.DocumentJson)
                .FirstOrDefaultAsync(ct);
        if (documentJson is null)
            return TimelineRangeRenderResult.Fail(
                AppsOnTimeline.TimelineChangedCode, $"Revision {revision} of the timeline is no longer stored.", revision);

        EditTimeline? document;
        try
        {
            document = JsonSerializer.Deserialize<EditTimeline>(documentJson, DocumentJsonOptions);
        }
        catch (JsonException ex)
        {
            return TimelineRangeRenderResult.Fail("DOCUMENT_UNREADABLE", ex.Message, revision);
        }

        if (document is null)
            return TimelineRangeRenderResult.Fail("DOCUMENT_UNREADABLE", "The stored document is null.", revision);

        if (timeline.Id != document.Id || string.Equals(document.Name, RunTimelineDocumentNames.Shadow, StringComparison.Ordinal))
        {
            return TimelineRangeRenderResult.Fail(RunTimelineCensorGuard.RefusalCode, RunTimelineCensorGuard.RefusalMessage, revision);
        }

        CensorClearance? clearance = null;

        EditTimelineValidationContext validationContext =
            await TimelineRenderStepExecutor.BuildValidationContextAsync(_workspace, db, projectId, document, ct);
        ValidationResult validation = EditTimelineValidator.Validate(document, validationContext);
        if (!validation.IsValid)
        {
            string violations = string.Join("; ", validation.Violations.Select(v => $"{v.Path}: {v.Message}"));
            return TimelineRangeRenderResult.Fail(
                validation.Violations.All(v => EditTimelineValidator.IsNotFoundInProject(v.Message)) ? "ASSET_UNRESOLVED" : "DOCUMENT_INVALID",
                violations,
                revision);
        }

        document = TimelineFlattener.Flatten(document);

        long timelineEnd = SegmentPlanner.TimelineEndFrame(document);
        TimelineRenderRange? range = request.InFrame is { } inFrame && request.OutFrame is { } outFrame
            ? new TimelineRenderRange(inFrame, outFrame)
            : null;
        if (range is not null && (range.InFrame < 0 || range.OutFrame <= range.InFrame || range.InFrame >= timelineEnd || range.OutFrame > timelineEnd))
            return TimelineRangeRenderResult.Fail(AppsOnTimeline.RangeInvalidCode, "The range is empty, backwards or past the end of the timeline.", revision);

        TimelineTimeMap timeMap = TimelineRangeTimeMapBuilder.Build(document, range);
        TimelineRenderRange resolved = new(timeMap.InFrame, timeMap.OutFrame);

        HashSet<AssetRef> lutReferences = TimelineAssetReferences.LutFiles(document).ToHashSet();
        List<AssetRef> references = [.. TimelineAssetReferences.MediaSources(document).Concat(lutReferences).Distinct()];
        string projectPrefix = $"projects/{projectId:D}/";

        if (await HandPlacedVoiceConsent.AnyRefusedAsync(db, projectId, references, [], ct))
            return TimelineRangeRenderResult.Fail(RunTimelineVoiceMix.ConsentCode, RunTimelineVoiceMix.LineGoneMessage, revision);

        Dictionary<AssetRef, (string Key, string? Fingerprint)> resolvedAssets = [];
        foreach (AssetRef reference in references)
        {
            (string? assetKey, string? fingerprint) = await TimelineRenderStepExecutor.ResolveStorageKeyAsync(db, projectId, reference, ct);
            if (assetKey is null)
                return TimelineRangeRenderResult.Fail("ASSET_UNRESOLVED", "An asset of the timeline does not resolve to a file or render in this project.", revision);
            if (!assetKey.StartsWith(projectPrefix, StringComparison.Ordinal))
                return TimelineRangeRenderResult.Fail("ASSET_OUTSIDE_PROJECT", "An asset of the timeline resolves outside this project's storage prefix.", revision);
            resolvedAssets[reference] = (assetKey, fingerprint);
        }

        string? quarantineState;
        try
        {
            quarantineState = await ProjectQuarantineState.ReadAsync(db, projectId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TimelineRangeRenderResult.Fail("RENDER_FAILED", "The project's file state could not be read, so nothing was rendered.", revision);
        }

        string inputsDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', resolvedAssets.Select(a => $"{a.Value.Key}|{a.Value.Fingerprint}").Order(StringComparer.Ordinal)) + "\nq=" + quarantineState))).ToLowerInvariant();
        string hash = ContentHash(timeline.Id, revision, resolved.InFrame, resolved.OutFrame, inputsDigest);
        string storageKey = StorageKeyFor(projectId, hash);

        if (!IsMezzanineKey(projectId, storageKey)
            || await db.ProjectFiles.AsNoTracking().AnyAsync(f => f.ProjectId == projectId && f.StorageKey == storageKey, ct))
            return TimelineRangeRenderResult.Fail("RENDER_FAILED", "The range's storage key is not usable.", revision);

        string manifestKey = ManifestKeyFor(projectId, hash);
        if (await _workspace.ArtifactExistsAsync(projectId, storageKey, ct))
        {
            if (await IsBoundToItsRenderAsync(projectId, storageKey, manifestKey, request.ExecutionId, ct))
                return new TimelineRangeRenderResult(storageKey, timeMap, revision, true, null, null);

            _logger.LogWarning("Timeline range object {StorageKey} does not match what the renderer wrote; discarding it.", storageKey);
            await DiscardAsync(projectId, storageKey, manifestKey);
        }

        TimelineRangeRenderResult? failure = null;
        using VideoScratchSpace scratch = VideoScratchSpace.Create(_options, request.ExecutionId, Guid.NewGuid(), _logger);
        Dictionary<AssetRef, LocalAsset> assets = [];
        using ScratchLeases scratchLeases = new();
        using ScopeSet timeoutScopes = new();
        await ReportAsync(request, "Loading timeline range", 1);
        int assetIndex = 0;
        foreach (AssetRef reference in references)
        {
            ct.ThrowIfCancellationRequested();
            (string assetKey, string? fingerprint) = resolvedAssets[reference];

            await ReportAsync(request, $"Downloading source {assetIndex + 1}/{references.Count}", 2);
            bool isLut = lutReferences.Contains(reference);
            if (!isLut && UserMediaInputFormats.IsListFile(assetKey))
                return TimelineRangeRenderResult.Fail(UserMediaInputFormats.RefusedCode, UserMediaInputFormats.RefusedMessage, revision);

            string extension;
            if (isLut)
            {
                extension = Path.GetExtension(assetKey);
                if (string.IsNullOrEmpty(extension) || extension.Length > 8) extension = ".bin";
            }
            else
            {
                extension = UserMediaInputFormats.SafeExtension(assetKey, ".bin");
            }

            string localPath = scratch.GetPath($"asset-{assetIndex:D3}{extension}");
            long assetBytes;
            try
            {
                assetBytes = await scratchLeases.ReserveAsync(_scratchGuard, _workspace, projectId, assetKey, ct);
            }
            catch (SourceTooLargeException)
            {
                return TimelineRangeRenderResult.Fail(VideoSourceLimits.TooLargeCode, "A source is larger than the platform can edit.", revision);
            }

            await _workspace.DownloadStorageKeyToFileAsync(projectId, assetKey, localPath, ct);
            if (isLut)
            {
                assets[reference] = new LocalAsset(localPath, $"{assetKey}|{fingerprint}", new MediaProbeResult(0, 0, 1, 0, 0, null, null, null));
                assetIndex++;
                continue;
            }

            MediaProbeResult probe;
            try
            {
                probe = await _probe.ProbeAsync(localPath, ct);
            }
            catch (MediaFormatNotAllowedException refusal)
            {
                return TimelineRangeRenderResult.Fail(UserMediaInputFormats.RefusedCode, UserMediaInputFormats.MessageFor(refusal), revision);
            }

            if (_scratchGuard is not null && probe is not null && probe.DurationSec > _scratchGuard.MaxSourceSeconds)
                return TimelineRangeRenderResult.Fail(VideoSourceLimits.TooLongCode, "A source is longer than the platform can edit.", revision);
            if (probe is not null)
                timeoutScopes.Add(SourceTimeoutPolicy.Begin(
                    probe.DurationSec, probe.Width, probe.Height, assetBytes,
                    _scratchGuard?.MaxSourceSeconds ?? VideoSourceLimits.DefaultMaxSeconds,
                    SourceTimeoutPolicy.FpsOf(probe.FpsNum, probe.FpsDen)));
            assets[reference] = new LocalAsset(localPath, $"{assetKey}|{fingerprint}", probe!);
            assetIndex++;
        }

        TimelineSegmentationMasks.Resolution segmentation = await TimelineSegmentationMasks.ResolveAsync(
            document, projectId, assets,
            (ids, token) => TimelineRenderStepExecutor.ReadAnalysisArtifactsAsync(db, projectId, ids, token),
            async (key, token) =>
            {
                string artifactLocal = scratch.GetPath($"analysis-{Guid.NewGuid():N}.json");
                await _workspace.DownloadStorageKeyToFileAsync(projectId, key, artifactLocal, SegmentationTrackIdLookup.MaxArtifactBytes, token);
                await using FileStream stream = File.OpenRead(artifactLocal);
                return await SegmentationTrackIdLookup.ParseAsync(stream, token);
            },
            (key, local, token) => _workspace.DownloadStorageKeyToFileAsync(projectId, key, local, token),
            (local, token) => _probe.ProbeAsync(local, token),
            n => scratch.GetPath($"segmentation-{n:D2}.mkv"),
            ct);
        if (segmentation.Refusal is { } maskRefusal)
            return TimelineRangeRenderResult.Fail("DOCUMENT_INVALID", maskRefusal, revision);

        TimelineRenderStepConfig config = new(
            timeline.Id,
            Revision: revision,
            Range: resolved,
            Preset: TimelineRenderPreset.Master,
            OutputFileName: "timeline-range.mp4",
            RegisterProjectFile: false,
            Captions: TimelineRenderCaptions.None);

        await using InsertIntentRenderSetup insertIntents = await InsertIntentRenderSetup.OpenAsync(
            document, db, _workspace, _scopeFactory, _probe, _runner, _options, _mediaWorkspaces, scratch,
            projectId, request.OrganizationId, request.ExecutionId, request.StepId, 0, assets, _logger, ct);
        if (insertIntents.Failed)
            return TimelineRangeRenderResult.Fail(insertIntents.FailureCode!, insertIntents.FailureMessage!, revision);

        TimelineRenderEnvironment environment = new(
            Runner: _runner,
            ScratchDirectory: scratch.GetPath("render"),
            FontFilePath: _options.FontFilePath,
            Timeout: TimeSpan.FromSeconds(Math.Max(30, SourceTimeoutPolicy.CompileSeconds(_options))),
            Threads: Math.Max(1, _options.FfmpegThreads),
            Cache: new ObjectStoreRegionCache(_workspace),
            ProjectId: projectId,
            Progress: (stage, percent) => request.Progress?.Invoke(stage, percent) ?? Task.CompletedTask,
            Moderation: new ModerationAttribution(
                request.OrganizationId,
                projectId,
                request.UserId,
                request.ExecutionId,
                request.StepResultId,
                ModerationSurface.GeneratedText,
                ModerationContentKind.Text),
            SegmentationMasks: segmentation.Masks.Count == 0 ? null : segmentation.Masks,
            CaptionFontsDir: _options.CaptionFontsDir,
            InsertContentDipCacheDirectory: Path.Combine(
                Path.GetFullPath(_options.ScratchPath), "insert-content-dips", projectId.ToString("D")))
        {
            Clearance = clearance,
            InsertResolver = insertIntents.Resolver,
            InsertIntents = insertIntents.Context
        };

        string outputPath = scratch.GetPath("timeline-range.mkv");
        try
        {
            await _encoder.EncodeAsync(document, config, assets, outputPath, environment, ct);
        }
        catch (TimelineContentBlockedException ex)
        {
            failure = TimelineRangeRenderResult.Fail("CONTENT_BLOCKED", ex.Message, revision);
        }
        catch (RenderLutException ex)
        {
            failure = TimelineRangeRenderResult.Fail("RENDER_FAILED", ex.Message, revision);
        }
        catch (TimelineRenderLimitException ex)
        {
            failure = TimelineRangeRenderResult.Fail("DOCUMENT_INVALID", ex.Message, revision);
        }
        catch (InsertContentUnreadableException ex)
        {
            failure = TimelineRangeRenderResult.Fail(UserMediaInputFormats.RefusedCode, ex.Message, revision);
        }
        catch (InsertIntentException ex)
        {
            failure = TimelineRangeRenderResult.Fail(ex.Code, ex.Message, revision);
        }
        catch (TimelineRenderException ex)
        {
            failure = TimelineRangeRenderResult.Fail("RENDER_FAILED", ex.Message, revision);
        }

        if (failure is not null)
        {
            _logger.LogWarning("Timeline range render of {TimelineId} revision {Revision} failed with {Code}.", timeline.Id, revision, failure.Code);
            return failure;
        }

        await ReportAsync(request, "Uploading timeline range", 96);
        string sha256 = await Sha256OfAsync(outputPath, ct);
        await _workspace.UploadArtifactAsync(projectId, outputPath, $"{FolderName}/{hash}.mkv", "video/x-matroska", ct);
        string? version = await _workspace.GetObjectVersionAsync(projectId, storageKey, ct);
        string manifestPath = scratch.GetPath("timeline-range.manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new MezzanineManifest(sha256, version)), ct);
        await _workspace.UploadArtifactAsync(projectId, manifestPath, $"{FolderName}/{hash}{ManifestSuffix}", "application/json", ct);
        return new TimelineRangeRenderResult(storageKey, timeMap, revision, false, null, null);
    }

    private async Task<bool> IsBoundToItsRenderAsync(Guid projectId, string storageKey, string manifestKey, Guid executionId, CancellationToken ct)
    {
        if (!await _workspace.ArtifactExistsAsync(projectId, manifestKey, ct))
            return false;

        using VideoScratchSpace scratch = VideoScratchSpace.Create(_options, executionId, Guid.NewGuid(), _logger);
        string manifestPath = scratch.GetPath("manifest.json");
        MezzanineManifest? manifest;
        try
        {
            await _workspace.DownloadStorageKeyToFileAsync(projectId, manifestKey, manifestPath, MaxManifestBytes, ct);
            manifest = JsonSerializer.Deserialize<MezzanineManifest>(await File.ReadAllTextAsync(manifestPath, ct));
        }
        catch (Exception ex) when (ex is JsonException or StorageObjectTooLargeException)
        {
            return false;
        }

        if (manifest is null || string.IsNullOrEmpty(manifest.Sha256))
            return false;

        string? version = await _workspace.GetObjectVersionAsync(projectId, storageKey, ct);
        if (version is not null && manifest.Version is not null)
            return string.Equals(version, manifest.Version, StringComparison.Ordinal);

        string mezzaninePath = scratch.GetPath("mezzanine.mkv");
        await _workspace.DownloadStorageKeyToFileAsync(projectId, storageKey, mezzaninePath, ct);
        return string.Equals(await Sha256OfAsync(mezzaninePath, ct), manifest.Sha256, StringComparison.Ordinal);
    }

    private async Task DiscardAsync(Guid projectId, string storageKey, string manifestKey)
    {
        foreach (string key in new[] { storageKey, manifestKey })
        {
            try
            {
                await _workspace.DeleteArtifactAsync(projectId, key, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Timeline range object {StorageKey} could not be deleted; the new render overwrites it.", key);
            }
        }
    }

    private static async Task<string> Sha256OfAsync(string path, CancellationToken ct)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private static Task ReportAsync(TimelineRangeRenderRequest request, string stage, int percent) =>
        request.Progress?.Invoke(stage, percent) ?? Task.CompletedTask;
}
