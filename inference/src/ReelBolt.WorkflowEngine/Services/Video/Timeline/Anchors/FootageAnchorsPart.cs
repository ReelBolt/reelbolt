using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;

/// <summary>
/// The footage part: <see cref="FootageAnchors"/> from the run's newest completed, unsuperseded VideoAnalyze artifact (the
/// one the compile resolves). Held by the shared rules, like every other read of a run's content: the content quarantine
/// marker (<see cref="ContentQuarantineRule"/>) and the output hold (<see cref="ProjectOutputHold"/>: the stored CSAM marker,
/// or "now" when a flagged file exists without one; an unreadable state holds everything). A held run, a run with no artifact
/// and one whose artifact cannot be read all answer nothing, so the fold drops anchored actions rather than guess.
/// </summary>
public class FootageAnchorsPart(IServiceScopeFactory scopes, ILogger<FootageAnchorsPart> logger) : ITimelineAnchorsPart
{
    /// <summary>The largest artifact read (the analysis document is JSON, a few MB at most).</summary>
    public const long MaxArtifactBytes = 64L * 1024 * 1024;

    private const int MaxCached = 16;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);

    // A large artifact is read once per commit or refold, not once per call under the lease: a short cache by run and result.
    private readonly ConcurrentDictionary<(Guid Execution, Guid Result), (DateTime At, FootageAnchors Anchors, Guid KeptFrom)> _cache = new();

    public async Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

        var run = await db.WorkflowExecutions.AsNoTracking()
            .Where(e => e.Id == executionId && e.ProjectId == projectId)
            .Select(e => new { e.FirstStartedAt, e.StartedAt })
            .FirstOrDefaultAsync(ct);
        if (run is null) return null;

        DateTime? contentMarker = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId).Select(p => p.ContentQuarantinedAt).FirstOrDefaultAsync(ct);
        DateTime? start = ProjectOutputHold.RunStart(run.FirstStartedAt, run.StartedAt);
        if (ContentQuarantineRule.Predates(contentMarker, start)) return null;

        ProjectOutputHoldState hold = await ProjectOutputHold.ReadAsync(db, projectId, ct);
        if (hold.HoldsOutput(start, start)) return null;

        var analysis = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecutionId == executionId
                && r.Status == StepStatus.Completed
                && r.SupersededAt == null
                && r.WorkflowStep.StepType == StepType.VideoAnalyze
                && r.ArtifactStorageKey != null)
            .OrderByDescending(r => r.ExecutedAt)
            .Select(r => new { r.Id, r.ArtifactStorageKey, r.ExecutedAt, r.SupersededAt })
            .FirstOrDefaultAsync(ct);
        if (analysis?.ArtifactStorageKey is not { Length: > 0 } key) return null;
        if (hold.HoldsOutput(analysis.ExecutedAt, start)) return null;
        if (await ProjectQuarantineState.ResultPredatesAsync(db, projectId, analysis.ExecutedAt, run.FirstStartedAt, ct, analysis.SupersededAt))
            return null;

        // The run's latest timeline-edition compile keeps its graphics' windows and looks in its own output: they join the anchors so
        // every fold draws them as the compile did.
        var planningResults = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecutionId == executionId
                && r.Status == StepStatus.Completed
                && r.SupersededAt == null
                && (r.WorkflowStep.StepType == StepType.VideoCompile || r.WorkflowStep.StepType == StepType.ResolveRunTimeline)
                && r.OutputJson != null)
            .OrderByDescending(r => r.ExecutedAt)
            .Select(r => new { r.Id, r.OutputJson, r.WorkflowStep.StepType, r.WorkflowStep.PlanConfigJson })
            .ToListAsync(ct);
        var compile = planningResults.FirstOrDefault(r => NewEngine.IsStoredCompile(r.StepType, r.PlanConfigJson));
        RunTimelineGraphics.Kept? kept = RunTimelineGraphics.Read(compile?.OutputJson);
        IReadOnlyList<AnchorMediaOverlay>? keptOverlays = RunTimelineMediaOverlays.Read(compile?.OutputJson);
        IReadOnlyList<AnchorInsert>? keptInserts = RunTimelineInserts.Read(compile?.OutputJson);
        AnchorProgramPlan? keptPlan = RunTimelineProgramPlan.Read(compile?.OutputJson);
        AnchorVoiceMix? keptVoice = RunTimelineVoiceMix.Read(compile?.OutputJson);
        IReadOnlyList<AnchorWindow>? keptSilenceMute = RunTimelineSilenceMute.Read(compile?.OutputJson);
        var resolve = planningResults.FirstOrDefault(r => r.StepType == StepType.ResolveRunTimeline && !NewEngine.IsStoredCompile(r.StepType, r.PlanConfigJson));
        IReadOnlyList<AnchorResolvedSpan>? resolveSpans = RunTimelineResolvedSpans.Read(resolve?.OutputJson);
        IReadOnlyList<AnchorResolvedSpan>? keptSpans = resolveSpans ?? RunTimelineResolvedSpans.Read(compile?.OutputJson);
        AnchorCanvasFit? keptCanvasFit = resolveSpans is not null ? RunTimelineCanvasFit.Read(resolve?.OutputJson) : RunTimelineCanvasFit.Read(compile?.OutputJson);
        AnchorSoundMix? keptSound = RunTimelineSoundMix.Read(compile?.OutputJson);
        AnchorCanvasFit? keptCanvas = resolveSpans is not null ? RunTimelineCanvasFit.Read(resolve?.OutputJson) : RunTimelineCanvasFit.Read(compile?.OutputJson);
        AnchorCaptionLook? keptCaptionLook = RunTimelineCaptionLook.Read(compile?.OutputJson);
        IReadOnlyList<AnchorRegionEffect>? keptRegionEffects = RunTimelineRegionEffects.Read(compile?.OutputJson);
        Guid keptFrom = kept is null && keptOverlays is null && keptInserts is null && keptPlan is null && keptVoice is null && keptSpans is null
            && keptSound is null && keptCaptionLook is null && keptRegionEffects is null && keptSilenceMute is null
            && keptCanvasFit is null
            ? Guid.Empty
            : resolveSpans is not null ? resolve!.Id : compile!.Id;

        if (_cache.TryGetValue((executionId, analysis.Id), out var cached) && DateTime.UtcNow - cached.At < CacheFor && cached.KeptFrom == keptFrom)
            return cached.Anchors;

        try
        {
            VideoAnalysisArtifact? artifact = await ReadArtifactAsync(scope.ServiceProvider, projectId, key, ct);
            FootageAnchors? anchors = artifact is null ? null : FootageAnchors.TryCreate(artifact, null, logger);
            if (anchors is not null)
            {
                ApplyKept(anchors, kept, keptOverlays, keptPlan, keptVoice, keptSpans, keptSound, keptCaptionLook, keptInserts, keptRegionEffects, keptSilenceMute, keptCanvasFit);
                Remember((executionId, analysis.Id), anchors, keptFrom);
            }

            return anchors;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The analysis artifact of execution {ExecutionId} could not be read for timeline anchors", executionId);
            return null;
        }
    }

    /// <summary>Reads and parses the stored artifact. Virtual so a test can supply one without storage.</summary>
    protected virtual async Task<VideoAnalysisArtifact?> ReadArtifactAsync(IServiceProvider services, Guid projectId, string storageKey, CancellationToken ct)
    {
        string path = Path.Combine(Path.GetTempPath(), "shadow-anchors-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            IProjectFileWorkspace files = services.GetRequiredService<IProjectFileWorkspace>();
            await files.DownloadStorageKeyToFileAsync(projectId, storageKey, path, MaxArtifactBytes, ct);
            string json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<VideoAnalysisArtifact>(json, RunTimelinePlanner.ArtifactJsonOptions);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    /// <summary>Adds a compile's kept graphic windows and looks, and its kept media overlays, to <paramref name="anchors"/> (nothing when it kept none).</summary>
    internal static void ApplyKept(FootageAnchors anchors, RunTimelineGraphics.Kept? kept, IReadOnlyList<AnchorMediaOverlay>? overlays = null, AnchorProgramPlan? plan = null, AnchorVoiceMix? voice = null, IReadOnlyList<AnchorResolvedSpan>? spans = null, AnchorSoundMix? sound = null, AnchorCaptionLook? captionLook = null, IReadOnlyList<AnchorInsert>? inserts = null, IReadOnlyList<AnchorRegionEffect>? regionEffects = null, IReadOnlyList<AnchorWindow>? silenceMute = null, AnchorCanvasFit? canvasFit = null)
    {
        if (canvasFit is not null) anchors.SetCanvasFit(canvasFit);
        if (sound is not null) anchors.SetSoundMix(sound);
        if (sound?.Music is { TrackFileId: Guid musicFile } bed && anchors.Asset(bed.TrackId)?.DurationSec is null)
            anchors.AddAsset(bed.TrackId, new AnchorAsset(new ReelBolt.Shared.Editing.AssetRef(AssetRefKind.ProjectFile, musicFile), bed.TrackDurationSec));
        if (captionLook is not null) anchors.SetCaptionLook(captionLook);
        if (regionEffects is not null) anchors.SetRegionEffects(regionEffects);
        if (spans is not null) anchors.SetResolvedSpans(spans);
        if (voice is not null) anchors.SetVoiceMix(voice);
        if (silenceMute is not null) anchors.SetSilenceMutes(silenceMute);
        if (plan is not null) anchors.SetProgramPlan(plan);
        foreach (AnchorMediaOverlay overlay in overlays ?? []) anchors.AddMediaOverlay(overlay);
        foreach (AnchorInsert insert in inserts ?? []) anchors.AddInsert(insert);
        if (kept is null) return;
        foreach ((string id, double start, double end) in kept.Windows) anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, start, end));
        foreach ((string id, AnchorTitleLook look) in kept.Looks) anchors.AddTitleLook(id, look);
        foreach (GraphicAssetPlacement graphic in kept.Assets) anchors.AddGraphicAsset(graphic);
    }

    private void Remember((Guid Execution, Guid Result) key, FootageAnchors anchors, Guid keptFrom)
    {
        foreach (var stale in _cache.Where(e => DateTime.UtcNow - e.Value.At >= CacheFor).Select(e => e.Key).ToList())
            _cache.TryRemove(stale, out _);
        while (_cache.Count >= MaxCached && _cache.OrderBy(e => e.Value.At).Select(e => e.Key).FirstOrDefault() is { } oldest
            && _cache.TryRemove(oldest, out _)) { }
        _cache[key] = (DateTime.UtcNow, anchors, keptFrom);
    }
}
