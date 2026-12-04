using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;

/// <summary>Measures the length of the promo's composition render. Null = could not be measured (the film then has no clip).</summary>
public interface IPromoFilmLength
{
    Task<double?> ProbeSecAsync(WorkflowExecution execution, WorkflowStep step, string storageKey, CancellationToken ct);
}

/// <summary>The film's length by the engine's own ffprobe through the media workspace; a measured length is kept per object.</summary>
public sealed class FfprobePromoFilmLength(IMediaWorkspaceFactory workspaces, IMediaProbe probe, ILogger<FfprobePromoFilmLength> logger) : IPromoFilmLength
{
    private const int MaxMeasured = 32;
    private static readonly Dictionary<string, (DateTime At, double Sec)> Measured = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    private static bool TryKnown(string key, out double sec)
    {
        lock (Gate)
        {
            if (Measured.TryGetValue(key, out (DateTime At, double Sec) hit)) { sec = hit.Sec; return true; }
        }

        sec = 0;
        return false;
    }

    /// <summary>Keeps the newest <see cref="MaxMeasured"/> lengths: the cache cannot grow with the number of runs.</summary>
    private static void Remember(string key, double sec)
    {
        lock (Gate)
        {
            while (Measured.Count >= MaxMeasured && Measured.OrderBy(e => e.Value.At).Select(e => e.Key).FirstOrDefault() is { } oldest)
                Measured.Remove(oldest);
            Measured[key] = (DateTime.UtcNow, sec);
        }
    }

    public async Task<double?> ProbeSecAsync(WorkflowExecution execution, WorkflowStep step, string storageKey, CancellationToken ct)
    {
        if (TryKnown(storageKey, out double known)) return known;
        using CancellationTokenSource bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            MediaWorkspaceOpenResult opened = await workspaces.OpenAsync(
                new MediaWorkspaceRequest(
                    ExecutionId: execution.Id,
                    OrganizationId: execution.OrganizationId,
                    ProjectId: execution.ProjectId,
                    StepId: step.Id,
                    StepOrder: step.StepOrder,
                    JobType: RunnerJobType.VideoCompile,
                    Purpose: $"promo.timeline-film:{step.StepOrder.ToString(CultureInfo.InvariantCulture)}",
                    Iteration: 0,
                    RunnerEligible: false),
                bounded.Token).ConfigureAwait(false);
            if (opened.Refused || opened.Lease is null) return null;

            await using MediaWorkspaceLease lease = opened.Lease;
            string path = "promo-film/source" + Path.GetExtension(storageKey).ToLowerInvariant();
            await lease.Workspace.StageAsync(storageKey, path, bounded.Token).ConfigureAwait(false);
            MediaProbeResult result = await probe.ProbeAsync(lease.Workspace, path, bounded.Token).ConfigureAwait(false);
            if (result.DurationSec <= 0 || !double.IsFinite(result.DurationSec)) return null;
            Remember(storageKey, result.DurationSec);
            return result.DurationSec;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The promo film could not be measured for the timeline");
            return null;
        }
    }
}

/// <summary>
/// The promo part: <see cref="PromoAnchors"/> of a run that has a scriptwriter and an author. The film is the author step's newest
/// playable output with the length ffprobe measures; each spoken line is the Voiceover step's stored line, named by the project file
/// the line's own audio is registered as (a timeline edition registers them; a shadow-only run has none, so those clips drop). A run
/// the project's content quarantine or CSAM output hold covers, and a run that is not a promo, answer nothing.
/// </summary>
public sealed class PromoAnchorsPart(IServiceScopeFactory scopes, IPromoFilmLength filmLength, ILogger<PromoAnchorsPart> logger) : ITimelineAnchorsPart
{
    private static readonly string[] PlayableExtensions = [".mp4", ".mov", ".m4v", ".webm", ".mkv"];

    /// <summary>True when the output hold or the content quarantine covers the result (it predates a marker): its output is not served.</summary>
    private static async Task<bool> Judged(WorkflowEngineDbContext db, Guid projectId, ProjectOutputHoldState hold, WorkflowStepResult result, DateTime? runStart, DateTime? firstStartedAt, CancellationToken ct) =>
        hold.HoldsOutput(result.ExecutedAt, runStart)
        || await ProjectQuarantineState.ResultPredatesAsync(db, projectId, result.ExecutedAt, firstStartedAt, ct, result.SupersededAt);

    public async Task<ITimelineAnchors?> TryResolveAsync(Guid executionId, Guid projectId, CancellationToken ct)
    {
        using IServiceScope scope = scopes.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

        WorkflowExecution? run = await db.WorkflowExecutions.AsNoTracking().FirstOrDefaultAsync(e => e.Id == executionId && e.ProjectId == projectId, ct);
        if (run is null) return null;

        // The same judgement as the footage part: the content quarantine marker, then the output hold (the stored CSAM marker, or "now"
        // when a flagged file exists without one; an unreadable state holds everything), then each result judged by its own time.
        DateTime? contentMarker = await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId).Select(p => p.ContentQuarantinedAt).FirstOrDefaultAsync(ct);
        DateTime? start = ProjectOutputHold.RunStart(run.FirstStartedAt, run.StartedAt);
        if (ContentQuarantineRule.Predates(contentMarker, start)) return null;
        ProjectOutputHoldState hold = await ProjectOutputHold.ReadAsync(db, projectId, ct);
        if (hold.HoldsOutput(start, start)) return null;

        List<WorkflowStepResult> results = await db.WorkflowStepResults.AsNoTracking()
            .Include(r => r.WorkflowStep).ThenInclude(s => s.AgentDefinition)
            .Where(r => r.WorkflowExecutionId == executionId && r.Status == StepStatus.Completed && r.SupersededAt == null)
            .OrderByDescending(r => r.ExecutedAt)
            .ToListAsync(ct);
        WorkflowStepResult? author = results.FirstOrDefault(r => r.WorkflowStep.AgentDefinition?.AgentType == AgentType.AuthorAgent && r.WorkflowStep.StepType == StepType.Agent);
        if (author is null || results.All(r => r.WorkflowStep.AgentDefinition?.AgentType != AgentType.ScriptwriterAgent)) return null;
        if (await Judged(db, projectId, hold, author, start, run.FirstStartedAt, ct)) return null;

        try
        {
            PromoAnchors anchors = new();
            if (author.OutputStorageKey is { Length: > 0 } key && PlayableExtensions.Any(x => key.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
                anchors.WithFilm(author.Id, await filmLength.ProbeSecAsync(run, author.WorkflowStep, key, ct));

            WorkflowStepResult? voice = results.FirstOrDefault(r => r.WorkflowStep.StepType == StepType.Voiceover);
            if (voice is not null && !await Judged(db, projectId, hold, voice, start, run.FirstStartedAt, ct))
            {
                IReadOnlyList<PromoVoiceLine> lines = PromoShadowTimelineWriter.ReadVoiceLines(voice.OutputJson);
                string[] keys = [.. lines.Select(l => l.StorageKey).OfType<string>()];
                Dictionary<string, Guid> files = (await db.ProjectFiles.AsNoTracking()
                    .Where(f => f.ProjectId == projectId && keys.Contains(f.StorageKey))
                    .Select(f => new { f.StorageKey, f.Id })
                    .ToListAsync(ct)).GroupBy(f => f.StorageKey).ToDictionary(g => g.Key, g => g.First().Id);
                anchors.WithVoice(lines.Select(l => l.StorageKey is { } k && files.TryGetValue(k, out Guid id) ? l with { ProjectFileId = id } : l));
            }

            return anchors;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The promo anchors of execution {ExecutionId} could not be built", executionId);
            return null;
        }
    }
}
