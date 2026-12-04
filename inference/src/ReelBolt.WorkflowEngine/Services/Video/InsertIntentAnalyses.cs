using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// N41: loads the video analysis an insert intent names by its media reference — the same newest project-scoped
/// VideoAnalyze artifact the insert-regions reader lists regions from. Missing or unreadable answers as absent, and
/// the render stage fails the intent by name.
/// </summary>
internal static class InsertIntentAnalyses
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public const int MaxCandidates = 16;

    public static async Task<IReadOnlyDictionary<string, InsertIntentAnalysis>> LoadAsync(
        WorkflowEngineDbContext db,
        IProjectFileWorkspace workspace,
        Guid projectId,
        IReadOnlyCollection<string> mediaRefs,
        string scratchDirectory,
        CancellationToken ct)
    {
        Dictionary<string, InsertIntentAnalysis> analyses = new(StringComparer.Ordinal);
        if (mediaRefs.Count == 0)
            return analyses;

        string prefix = SegmentationTrackIdLookup.ArtifactPrefix(projectId);
        List<Candidate> candidates = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecution.ProjectId == projectId
                && r.WorkflowStep.StepType == StepType.VideoAnalyze
                && r.ArtifactStorageKey != null
                && r.ArtifactStorageKey.StartsWith(prefix)
                && !r.ArtifactStorageKey.Contains("..")
                && r.SupersededAt == null)
            .OrderByDescending(r => r.CompletedAt ?? r.ExecutedAt)
            .Take(MaxCandidates)
            .Select(r => new Candidate(r.Id, r.ArtifactStorageKey!, r.WorkflowStep.VideoAnalyzeConfigJson))
            .ToListAsync(ct);

        foreach (string mediaRef in mediaRefs.Distinct(StringComparer.Ordinal))
        {
            if (analyses.ContainsKey(mediaRef))
                continue;

            Candidate? chosen = null;
            foreach (Candidate candidate in candidates)
            {
                if (candidate.ArtifactStorageKey.Contains("..", StringComparison.Ordinal))
                    continue;

                VideoAnalyzeStepConfig? config = ParseConfig(candidate.ConfigJson);
                if (config is null || !SourceMatches(config.Source, mediaRef))
                    continue;

                chosen = candidate;
                break;
            }

            if (chosen is null)
                continue;

            string local = Path.Combine(scratchDirectory, $"insert-intent-analysis-{Guid.NewGuid():N}.json");
            try
            {
                await workspace.DownloadStorageKeyToFileAsync(
                    projectId, chosen.ArtifactStorageKey, local, SegmentationTrackIdLookup.MaxArtifactBytes, ct);
                await using FileStream stream = File.OpenRead(local);
                VideoAnalysisArtifact? artifact = await SegmentationTrackIdLookup.ParseAsync(stream, ct);
                if (artifact is not null)
                    analyses[mediaRef] = new InsertIntentAnalysis(artifact, CanonicalMedia(artifact));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            finally
            {
                TryDelete(local);
            }
        }

        return analyses;
    }

    private static VideoAnalysisMedia CanonicalMedia(VideoAnalysisArtifact artifact)
    {
        VideoAnalysisMedia? best = artifact.Sources is { Count: > 0 } sources
            ? sources.Select(s => s.Media).OrderByDescending(m => (long)Math.Max(2, m.Width) * Math.Max(2, m.Height)).First()
            : null;
        return best ?? artifact.Media;
    }

    private static VideoAnalyzeStepConfig? ParseConfig(string? json)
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

    private static bool SourceMatches(VideoSourceRef source, string mediaRef)
    {
        (string Kind, Guid Id)? parsed = ParseRef(mediaRef);
        if (parsed is null)
            return false;

        return parsed.Value.Kind switch
        {
            InsertContentRef.ProjectFileKind => source.Kind == VideoSourceKind.ProjectFile && source.ProjectFileId == parsed.Value.Id,
            InsertContentRef.StepResultKind => source.Kind == VideoSourceKind.StepResult && source.StepResultId == parsed.Value.Id,
            _ => false
        };
    }

    private static (string Kind, Guid Id)? ParseRef(string mediaRef)
    {
        string trimmed = mediaRef.Trim();
        foreach (string kind in new[] { InsertContentRef.ProjectFileKind, InsertContentRef.StepResultKind })
        {
            string prefix = kind + ":";
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParse(trimmed[prefix.Length..].Trim(), out Guid prefixed))
            {
                return (kind, prefixed);
            }
        }

        return Guid.TryParse(trimmed, out Guid id) ? (InsertContentRef.ProjectFileKind, id) : null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record Candidate(Guid Id, string ArtifactStorageKey, string? ConfigJson);
}
