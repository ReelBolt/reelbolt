using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Services.Follow;

/// <summary>One corner of a tracked screen, in normalized frame coordinates (0..1).</summary>
public sealed record InsertRegionCornerResponse(double X, double Y);

/// <summary>One tracked quad on one source frame, corners in TL, TR, BL, BR order.</summary>
public sealed record InsertRegionQuadResponse(int Frame, IReadOnlyList<InsertRegionCornerResponse> Corners);

/// <summary>A tracked screen insert (<c>r{n}</c>) as the editor lists it: source times, fps, quads and plate color.</summary>
public sealed record InsertRegionResponse(
    string Id,
    double SourceInSec,
    double SourceOutSec,
    double Fps,
    IReadOnlyList<InsertRegionQuadResponse> QuadKeyframes,
    string? PlateColor);

/// <summary>Every tracked screen of one media file; <see cref="Analysed"/> is false when no screen analysis answered.</summary>
public sealed record InsertRegionsResponse(
    IReadOnlyList<InsertRegionResponse> Regions,
    bool Analysed,
    string? Reason);

/// <summary>The answer of <see cref="InsertRegionsReader"/>: a response, or a media that is absent from this project.</summary>
public sealed record InsertRegionsRead(InsertRegionsResponse? Response)
{
    public bool Found => Response is not null;

    public static InsertRegionsRead NotFound() => new((InsertRegionsResponse?)null);

    public static InsertRegionsRead Ok(InsertRegionsResponse response) => new(response);
}

/// <summary>
/// Reads the tracked screen inserts of one media file from the newest <see cref="StepType.VideoAnalyze"/> artifact that
/// analysed it. The lookup mirrors the follow/subject readers: project-scoped results only, artifact keys under the
/// project's video-analysis prefix, quarantine/CSAM and output holds honoured. No storage key or artifact is returned.
/// </summary>
public static class InsertRegionsReader
{
    public const string NotAnalysedReason =
        "This file has not been analysed for tracked screens yet. Run its video analysis with screen inserts (detectInsertRegions) turned on.";

    public const string OlderAnalysesReason =
        "The newest video analyses of this project do not cover this file; older analyses are not read. Run its video analysis again with screen inserts (detectInsertRegions) turned on.";

    public const string DetectorOffReason =
        "This file was analysed without tracked screens. Turn on detectInsertRegions in its video analysis step and run it again.";

    public const string NoSourceReason =
        "The newest video analysis of this file does not include its tracked screens.";

    public const string ReadFailedReason =
        "The video analysis of this file could not be read right now. Try again in a moment.";

    /// <summary>The newest project video analyses read before matching the source; older ones are never scanned.</summary>
    public const int MaxCandidates = 16;

    public static async Task<InsertRegionsRead> ReadAsync(
        InferenceApiDbContext db,
        IFileStorageService storage,
        ILogger logger,
        Guid projectId,
        string mediaRef,
        CancellationToken ct)
    {
        if (!TryParseRef(mediaRef, out string kind, out Guid mediaId)) return InsertRegionsRead.NotFound();

        MediaAnalysisAccess.SourceLookup source = await MediaAnalysisAccess.FindSourceAsync(db, projectId, mediaRef, ct);
        if (source.Status != MediaAnalysisAccess.SourceStatus.Found) return InsertRegionsRead.NotFound();

        if (await MediaAnalysisAccess.IsHeldAsync(db, projectId, mediaRef, ct))
        {
            return InsertRegionsRead.Ok(Empty(OutputHoldResponse.Message));
        }

        string prefix = SegmentationTrackIdLookup.ArtifactPrefix(projectId);
        string mediaKey = source.Source?.StorageKey ?? string.Empty;
        List<Candidate> candidates = await db.WorkflowStepResults.AsNoTracking()
            .Where(r => r.WorkflowExecution.ProjectId == projectId
                && r.WorkflowStep.StepType == StepType.VideoAnalyze
                && r.ArtifactStorageKey != null
                && r.ArtifactStorageKey.StartsWith(prefix)
                && !r.ArtifactStorageKey.Contains(".."))
            .OrderByDescending(r => r.CompletedAt ?? r.ExecutedAt)
            .Take(MaxCandidates)
            .Select(r => new Candidate(r.Id, r.ArtifactStorageKey!, r.WorkflowStep.VideoAnalyzeConfigJson))
            .ToListAsync(ct);

        Candidate? chosen = null;
        ConfigFacts? facts = null;
        VideoAnalysisArtifact? artifact = null;
        foreach (Candidate candidate in candidates)
        {
            if (candidate.ArtifactStorageKey.Contains("..", StringComparison.Ordinal)) continue;
            ConfigFacts? parsed = ConfigFacts.Parse(candidate.ConfigJson);
            if (parsed is null) continue;

            if (parsed.DirectMatch(kind, mediaId))
            {
                chosen = candidate;
                facts = parsed;
                break;
            }

            if (IsDirectKind(parsed.Kind)) continue;

            VideoAnalysisArtifact? candidateArtifact =
                await TryReadArtifactAsync(storage, logger, projectId, candidate.ArtifactStorageKey, ct);
            if (candidateArtifact is null || !ArtifactHasSource(candidateArtifact, kind, mediaId, mediaKey)) continue;

            chosen = candidate;
            facts = parsed;
            artifact = candidateArtifact;
            break;
        }

        if (chosen is null)
        {
            bool olderExist = await db.WorkflowStepResults.AsNoTracking()
                .Where(r => r.WorkflowExecution.ProjectId == projectId
                    && r.WorkflowStep.StepType == StepType.VideoAnalyze
                    && r.ArtifactStorageKey != null
                    && r.ArtifactStorageKey.StartsWith(prefix)
                    && !r.ArtifactStorageKey.Contains(".."))
                .OrderByDescending(r => r.CompletedAt ?? r.ExecutedAt)
                .Skip(MaxCandidates)
                .AnyAsync(ct);
            return InsertRegionsRead.Ok(Empty(olderExist ? OlderAnalysesReason : NotAnalysedReason));
        }
        if (!facts!.DetectInsertRegions) return InsertRegionsRead.Ok(Empty(DetectorOffReason));

        if (await OutputGate.IsResultHeldAsync(db, chosen.Id, ct))
        {
            return InsertRegionsRead.Ok(Empty(OutputHoldResponse.Message));
        }

        artifact ??= await TryReadArtifactAsync(storage, logger, projectId, chosen.ArtifactStorageKey, ct);
        if (artifact is null) return InsertRegionsRead.Ok(Empty(ReadFailedReason));

        int sourceIndex;
        double fps;
        if (artifact.Sources is { Count: > 0 } sources)
        {
            VideoAnalysisSourceInfo? entry = sources.FirstOrDefault(s => SourceMatches(s, kind, mediaId, mediaKey));
            if (entry is null) return InsertRegionsRead.Ok(Empty(NoSourceReason));
            sourceIndex = entry.SourceIndex;
            fps = FpsOf(entry.Media);
        }
        else
        {
            sourceIndex = 0;
            fps = FpsOf(artifact.Media);
        }

        List<InsertRegionResponse> regions = (artifact.InsertRegions ?? [])
            .Where(t => !string.IsNullOrEmpty(t.Id)
                && t.SourceIndex == sourceIndex
                && double.IsFinite(t.StartSec)
                && double.IsFinite(t.EndSec))
            .OrderBy(t => t.StartSec)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .Select(t => ToResponse(t, fps))
            .ToList();

        return InsertRegionsRead.Ok(new InsertRegionsResponse(regions, Analysed: true, Reason: null));
    }

    private static InsertRegionsResponse Empty(string reason) => new([], Analysed: false, Reason: reason);

    private static async Task<VideoAnalysisArtifact?> TryReadArtifactAsync(
        IFileStorageService storage,
        ILogger logger,
        Guid projectId,
        string key,
        CancellationToken ct)
    {
        try
        {
            await using Stream stream = await storage.DownloadAsync(projectId, key, ct);
            return await SegmentationTrackIdLookup.ParseAsync(stream, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the video-analysis artifact of project {ProjectId}", projectId);
            return null;
        }
    }

    private static bool IsDirectKind(string? kind) =>
        string.Equals(kind, "ProjectFile", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "StepResult", StringComparison.OrdinalIgnoreCase);

    private static bool ArtifactHasSource(VideoAnalysisArtifact artifact, string kind, Guid mediaId, string mediaKey) =>
        (artifact.Sources ?? []).Any(s => SourceMatches(s, kind, mediaId, mediaKey));

    private static bool SourceMatches(VideoAnalysisSourceInfo source, string kind, Guid mediaId, string mediaKey) =>
        (kind == "file" ? source.ProjectFileId == mediaId : source.StepResultId == mediaId)
        || (!string.IsNullOrEmpty(mediaKey) && string.Equals(source.StorageKey, mediaKey, StringComparison.Ordinal));

    private static InsertRegionResponse ToResponse(VideoInsertRegionTrack track, double fps)
    {
        List<InsertRegionQuadResponse> quads = (track.Keyframes ?? [])
            .Where(k => double.IsFinite(k.TimeSec)
                && double.IsFinite(k.X0) && double.IsFinite(k.Y0)
                && double.IsFinite(k.X1) && double.IsFinite(k.Y1)
                && double.IsFinite(k.X2) && double.IsFinite(k.Y2)
                && double.IsFinite(k.X3) && double.IsFinite(k.Y3))
            .Select(k => new InsertRegionQuadResponse(
                FrameAt(k.TimeSec, fps),
                [
                    new InsertRegionCornerResponse(k.X0, k.Y0),
                    new InsertRegionCornerResponse(k.X1, k.Y1),
                    new InsertRegionCornerResponse(k.X2, k.Y2),
                    new InsertRegionCornerResponse(k.X3, k.Y3)
                ]))
            .ToList();

        string? plate = string.IsNullOrWhiteSpace(track.ColorName) ? null : track.ColorName;
        return new InsertRegionResponse(track.Id, track.StartSec, track.EndSec, fps, quads, plate);
    }

    private static int FrameAt(double timeSec, double fps)
    {
        double frame = timeSec * fps;
        if (!double.IsFinite(frame) || frame <= 0) return 0;
        return frame >= int.MaxValue ? int.MaxValue : (int)Math.Round(frame);
    }

    private static double FpsOf(VideoAnalysisMedia media)
    {
        if (media is null || media.FpsNum <= 0 || media.FpsDen <= 0) return 30;
        double fps = (double)media.FpsNum / media.FpsDen;
        return double.IsFinite(fps) && fps > 0 ? fps : 30;
    }

    private static bool TryParseRef(string mediaRef, out string kind, out Guid id)
    {
        kind = string.Empty;
        id = Guid.Empty;
        if (string.IsNullOrWhiteSpace(mediaRef)) return false;
        string[] parts = mediaRef.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParse(parts[1], out id)) return false;
        if (parts[0] == "file") kind = "file";
        else if (parts[0] == "step_result") kind = "step_result";
        else return false;
        return true;
    }

    private sealed record Candidate(Guid Id, string ArtifactStorageKey, string? ConfigJson);

    private sealed record ConfigFacts(string? Kind, Guid? MediaId, bool DetectInsertRegions)
    {
        public bool DirectMatch(string kind, Guid id) =>
            MediaId == id && string.Equals(Kind, kind == "file" ? "ProjectFile" : "StepResult", StringComparison.OrdinalIgnoreCase);

        public static ConfigFacts? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!document.RootElement.TryGetProperty("source", out JsonElement source)
                    || source.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                string? kind = ReadKind(source);
                Guid? id = kind switch
                {
                    "ProjectFile" => ReadId(source, "projectFileId"),
                    "StepResult" => ReadId(source, "stepResultId"),
                    _ => null
                };

                bool detect = document.RootElement.TryGetProperty("detectInsertRegions", out JsonElement flag)
                    && flag.ValueKind == JsonValueKind.True;
                return new ConfigFacts(kind, id, detect);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static Guid? ReadId(JsonElement source, string property) =>
            source.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out Guid id)
                ? id
                : null;

        private static string? ReadKind(JsonElement source)
        {
            if (!source.TryGetProperty("kind", out JsonElement kind)) return null;
            if (kind.ValueKind == JsonValueKind.String) return kind.GetString();
            if (kind.ValueKind != JsonValueKind.Number || !kind.TryGetInt32(out int numeric)) return null;
            return numeric switch
            {
                (int)VideoSourceKind.ProjectFile => "ProjectFile",
                (int)VideoSourceKind.StepResult => "StepResult",
                _ => null
            };
        }
    }
}
