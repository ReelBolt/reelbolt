using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.CutPlanning;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// What the generated-clip manifest resolved to: the spans to carry, the kinds refused by name, the clips dropped softly, and
/// <see cref="Error"/> set when the manifest itself cannot be read (a manifest that names nothing is not the same as one that is malformed).
/// </summary>
public sealed record RunTimelineGeneratedClipsResult(
    IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<string> RefusedKinds, IReadOnlyList<string> Dropped, string? Error = null)
{
    public static readonly RunTimelineGeneratedClipsResult Empty = new([], [], []);
}

/// <summary>
/// A generated clip a dynamics <c>BeatAlternate</c> or <c>StrobeCut</c> names as its other side, resolved as the compile resolves it: its own
/// source index after every analysed source, the stored object registered as a project file the timeline names, and its probed picture.
/// </summary>
public sealed record RunTimelineAlternationClip(string ClipId, int SourceIndex, Guid FileId, string StorageKey, VideoAnalysisMedia Media);

/// <summary>
/// Resolves the compile's generated-clip manifest for the run timeline: registers each delivered clip as a stored object the timeline can
/// name, probes it (never trusting the manifest's requested length), and carries it as an <see cref="AnchorResolvedSpan"/> of its own kind
/// with the output window the compile would lay it in — the body in film time, with cold opens before it, seam bridges spliced into it and
/// end cards after it. A screen-content clip is carried by the tracked-insert path instead, so it is skipped here. Each carried clip's
/// <see cref="AnchorResolvedSpan.Audio"/> follows <c>GeneratedClipAudio</c>: a cold open or end card plays its own sound unless the mode is
/// <c>Mute</c>, and a cutaway or seam bridge is picture only. Nothing here reads a number from the manifest except an opaque id and the purpose word.
/// </summary>
public sealed class RunTimelineGeneratedClips(IProjectFileWorkspace files, IMediaProbe probe, IServiceScopeFactory? scopes = null)
{
    /// <summary>The compile's shortest cutaway that reads as a shot: three frames at 30 fps.</summary>
    public const double MinCutawaySec = 0.0999;

    private static readonly Dictionary<string, string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cutaway"] = AnchorResolvedSpanKinds.Cutaway,
        ["coldopen"] = AnchorResolvedSpanKinds.ColdOpen,
        ["endcard"] = AnchorResolvedSpanKinds.EndCard,
        ["seambridge"] = AnchorResolvedSpanKinds.SeamBridge,
        ["screencontent"] = AnchorResolvedSpanKinds.ScreenContent
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".webm", ".mkv" };

    private const long MaxClipBytes = 512L * 1024 * 1024;

    private sealed record Pending(int Ordinal, string Kind, string ClipId, string? Anchor, double Duration, int? RequestedSec, bool Audio, Guid FileId);

    public static string KeyPrefix(Guid projectId) => $"projects/{projectId}/agentFiles/generated/";

    public async Task<RunTimelineGeneratedClipsResult> ResolveAsync(
        Guid projectId, RunTimelineStepConfig config, VideoAnalysisArtifact artifact,
        IReadOnlyList<AnchorResolvedSpan> footage, string manifestJson, CancellationToken ct,
        IReadOnlyList<string>? selectedTakeIds = null)
    {
        List<string> refused = [];
        List<string> dropped = [];

        if (probe is null)
        {
            refused.Add("generated clips cannot be measured");
            return new RunTimelineGeneratedClipsResult([], refused, dropped);
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(manifestJson);
        }
        catch (JsonException)
        {
            return new RunTimelineGeneratedClipsResult([], refused, dropped, "The generated-clip manifest is not valid JSON.");
        }

        if (root is not JsonObject manifest)
            return new RunTimelineGeneratedClipsResult([], refused, dropped, "The generated-clip manifest is not an object.");
        if (manifest["clips"] is not JsonArray clips)
            return new RunTimelineGeneratedClipsResult([], refused, dropped, "The generated-clip manifest has no clips list.");

        TakeSelectionFilter? takeFilter = selectedTakeIds is null ? null : new TakeSelectionFilter(selectedTakeIds);
        takeFilter?.Prime(clips);
        GeneratedAudioMode audioMode = config.GeneratedClipAudio ?? GeneratedAudioMode.Auto;

        HashSet<string> offered = config.KeepWholeSources
            ? new(artifact.Shots.Select(s => s.Id), StringComparer.Ordinal)
            : new(artifact.OfferedIds, StringComparer.Ordinal);
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes = RunTimelinePlanner.BuildIdTimeIndex(artifact);
        double maxBridgeSec = Math.Max(0.5, config.MaxSeamBridgeMs / 1000.0);
        int maxClips = Math.Max(0, config.MaxGeneratedClips);

        List<Pending> pending = [];
        int ordinal = 0;
        foreach (JsonNode? node in clips)
        {
            ordinal++;
            if (node is not JsonObject clip) continue;

            string clipId = clip["clipId"]?.GetValue<string>() is { Length: > 0 } id ? id : $"#{ordinal}";
            string purpose = clip["purpose"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;
            if (takeFilter is not null && purpose != "seambridge" && !takeFilter.Admits(clip, clipId, out _))
            {
                dropped.Add(clipId);
                continue;
            }

            if (!Kinds.TryGetValue(purpose, out string? kind))
            {
                refused.Add("an unknown purpose");
                continue;
            }

            if (kind == AnchorResolvedSpanKinds.ScreenContent)
                continue;

            string? storageKey = clip["storageKey"]?.GetValue<string>()?.Trim();
            if (!string.Equals(clip["status"]?.GetValue<string>(), "succeeded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(storageKey))
            {
                dropped.Add(clipId);
                continue;
            }

            if (!storageKey.StartsWith(KeyPrefix(projectId), StringComparison.Ordinal) || storageKey.Contains("..", StringComparison.Ordinal)
                || !AllowedExtensions.Contains(Path.GetExtension(storageKey)))
            {
                refused.Add("a generated clip outside the generated prefix");
                continue;
            }

            if (pending.Count >= maxClips)
            {
                dropped.Add(clipId);
                continue;
            }

            (double durationSec, bool audio, bool video) = await ProbeAsync(projectId, storageKey, ordinal, ct);
            if (durationSec <= 0 || !video)
            {
                dropped.Add(clipId);
                continue;
            }

            Guid fileId = await RegisterAsync(projectId, storageKey, ct);
            if (fileId == Guid.Empty)
            {
                dropped.Add(clipId);
                continue;
            }

            string? anchor = clip["anchor"]?.GetValue<string>()?.Trim();
            int? requestedSec = clip["durationSeconds"] is JsonValue requestedNode && requestedNode.TryGetValue(out int requested) && requested > 0
                ? requested
                : null;
            bool carriedAudio = kind is AnchorResolvedSpanKinds.ColdOpen or AnchorResolvedSpanKinds.EndCard
                && audioMode != GeneratedAudioMode.Mute && audio;
            pending.Add(new Pending(ordinal, kind, clipId, string.IsNullOrEmpty(anchor) ? null : anchor, durationSec, requestedSec, carriedAudio, fileId));
        }

        double coldOpenTotal = pending.Where(p => p.Kind == AnchorResolvedSpanKinds.ColdOpen).Sum(p => p.Duration);
        double bodySec = footage.Count == 0 ? 0 : footage.Max(s => s.OutputStartSec + (s.SourceEndSec - s.SourceStartSec) / Math.Max(1e-9, s.Speed));
        List<(double At, double Length, int Ordinal)> bridges = [];
        foreach (Pending p in pending.Where(p => p.Kind == AnchorResolvedSpanKinds.SeamBridge))
        {
            double? at = p.Anchor is { } anchor && offered.Contains(anchor) && idTimes.TryGetValue(anchor, out var times)
                ? BodyPosition(times.Start, times.SourceIndex, footage)
                : null;
            if (at is not { } position) continue;
            bridges.Add((position, Math.Min(p.Duration, maxBridgeSec), p.Ordinal));
        }

        bridges = [.. bridges.OrderBy(b => b.At).ThenBy(b => b.Ordinal)];
        double totalBridge = bridges.Sum(b => b.Length);

        List<AnchorResolvedSpan> spans = [];
        double coldCursor = 0;
        double endCursor = coldOpenTotal + bodySec + totalBridge;
        foreach (Pending p in pending)
        {
            (double start, double end) = p.Kind switch
            {
                AnchorResolvedSpanKinds.ColdOpen => (coldCursor, coldCursor + p.Duration),
                AnchorResolvedSpanKinds.EndCard => (endCursor, endCursor + p.Duration),
                AnchorResolvedSpanKinds.SeamBridge => BridgeWindow(p, bridges, coldOpenTotal),
                _ => CutawayWindow(p, offered, idTimes, footage, bridges, coldOpenTotal)
            };

            if (p.Kind == AnchorResolvedSpanKinds.ColdOpen) coldCursor += p.Duration;
            if (p.Kind == AnchorResolvedSpanKinds.EndCard) endCursor += p.Duration;
            if (end <= start) continue;

            spans.Add(new AnchorResolvedSpan(
                "gc" + p.Ordinal, p.Kind, 0, 0, p.Duration, start, 1, [p.ClipId],
                p.FileId, end, p.Audio, p.Kind, p.Anchor));
        }

        return new RunTimelineGeneratedClipsResult(spans, refused, dropped);
    }

    /// <summary>
    /// The generated clips named as the other side of an alternation, through the compile's own gates (a picture purpose, delivered, under the
    /// generated prefix with a video extension, admitted by the take selection, never more than <c>MaxGeneratedClips</c>), each probed (a
    /// picture with a length and a rate) and registered, numbered from <paramref name="firstSourceIndex"/> in manifest order. Soft, as the
    /// compile is: a clip that fails a gate is not offered, and the planner drops the entry naming it as an unknown id.
    /// </summary>
    public async Task<IReadOnlyList<RunTimelineAlternationClip>> ResolveAlternationAsync(
        Guid projectId, RunTimelineStepConfig config, IReadOnlyList<string> wantedClipIds, string manifestJson, int firstSourceIndex,
        CancellationToken ct, IReadOnlyList<string>? selectedTakeIds = null)
    {
        List<RunTimelineAlternationClip> resolved = [];
        if (probe is null || wantedClipIds.Count == 0) return resolved;
        JsonArray? clips;
        try
        {
            clips = JsonNode.Parse(manifestJson) is JsonObject { } manifest ? manifest["clips"] as JsonArray : null;
        }
        catch (JsonException)
        {
            return resolved;
        }

        if (clips is null) return resolved;
        TakeSelectionFilter? takeFilter = selectedTakeIds is null ? null : new TakeSelectionFilter(selectedTakeIds);
        takeFilter?.Prime(clips);
        foreach (JsonNode? node in clips)
        {
            if (node is not JsonObject clip || clip["clipId"]?.GetValue<string>() is not { Length: > 0 } clipId || !wantedClipIds.Contains(clipId, StringComparer.Ordinal))
                continue;
            string purpose = clip["purpose"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;
            if (purpose is not ("cutaway" or "coldopen" or "endcard") || resolved.Count >= Math.Max(0, config.MaxGeneratedClips))
                continue;
            string? storageKey = clip["storageKey"]?.GetValue<string>()?.Trim();
            if (!string.Equals(clip["status"]?.GetValue<string>(), "succeeded", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(storageKey))
                continue;
            if (!storageKey.StartsWith(KeyPrefix(projectId), StringComparison.Ordinal) || storageKey.Contains("..", StringComparison.Ordinal)
                || !AllowedExtensions.Contains(Path.GetExtension(storageKey)))
                continue;
            if (takeFilter is not null && !takeFilter.Admits(clip, clipId, out _))
                continue;
            if (await ProbeMediaAsync(projectId, storageKey, ct) is not { DurationSec: > 0, VideoCodec: not null, FpsNum: > 0, FpsDen: > 0 } media)
                continue;
            Guid fileId = await RegisterAsync(projectId, storageKey, ct);
            if (fileId == Guid.Empty)
                continue;
            resolved.Add(new RunTimelineAlternationClip(clipId, firstSourceIndex + resolved.Count, fileId, storageKey,
                new VideoAnalysisMedia(media.DurationSec, media.FpsNum, media.FpsDen, media.Width, media.Height)));
        }

        return resolved;
    }

    private static (double Start, double End) BridgeWindow(Pending p, IReadOnlyList<(double At, double Length, int Ordinal)> bridges, double coldOpenTotal)
    {
        int at = bridges.ToList().FindIndex(b => b.Ordinal == p.Ordinal);
        if (at < 0) return (0, 0);
        double before = bridges.Take(at).Sum(b => b.Length);
        double start = coldOpenTotal + bridges[at].At + before;
        return (start, start + bridges[at].Length);
    }

    private static (double Start, double End) CutawayWindow(
        Pending p, HashSet<string> offered, Dictionary<string, (double Start, double End, int SourceIndex)> idTimes,
        IReadOnlyList<AnchorResolvedSpan> footage, IReadOnlyList<(double At, double Length, int Ordinal)> bridges, double coldOpenTotal)
    {
        if (p.Anchor is not { } anchor || !offered.Contains(anchor) || !idTimes.TryGetValue(anchor, out var at))
            return (0, 0);
        if (MapWindow(at.Start, at.End, at.SourceIndex, footage) is not { } window)
            return (0, 0);
        double shift = bridges.Where(b => b.At <= window.Start + 1e-6).Sum(b => b.Length);
        double clipDurationSec = p.RequestedSec is { } requested ? requested : p.Duration;
        double start = coldOpenTotal + window.Start + shift;
        double end = Math.Min(start + clipDurationSec, coldOpenTotal + window.End + shift);
        return end - start < MinCutawaySec ? (0, 0) : (start, end);
    }

    private static double? BodyPosition(double sourceSec, int sourceIndex, IReadOnlyList<AnchorResolvedSpan> footage)
    {
        foreach (AnchorResolvedSpan span in footage.Where(s => s.SourceIndex == sourceIndex).OrderBy(s => s.OutputStartSec))
        {
            if (sourceSec < span.SourceStartSec || sourceSec >= span.SourceEndSec) continue;
            return span.OutputStartSec + (sourceSec - span.SourceStartSec) / Math.Max(1e-9, span.Speed);
        }

        return null;
    }

    private static (double Start, double End)? MapWindow(double start, double end, int sourceIndex, IReadOnlyList<AnchorResolvedSpan> footage)
    {
        foreach (AnchorResolvedSpan span in footage.Where(s => s.SourceIndex == sourceIndex).OrderBy(s => s.OutputStartSec))
        {
            double a = Math.Max(start, span.SourceStartSec);
            double b = Math.Min(end, span.SourceEndSec);
            if (b <= a) continue;
            double speed = Math.Max(1e-9, span.Speed);
            return (span.OutputStartSec + (a - span.SourceStartSec) / speed, span.OutputStartSec + (b - span.SourceStartSec) / speed);
        }

        return null;
    }

    private async Task<(double DurationSec, bool Audio, bool Video)> ProbeAsync(Guid projectId, string storageKey, int ordinal, CancellationToken ct) =>
        await ProbeMediaAsync(projectId, storageKey, ct) is { } result
            ? (result.DurationSec, result.AudioCodec is not null, result.VideoCodec is not null)
            : (0, false, false);

    private async Task<MediaProbeResult?> ProbeMediaAsync(Guid projectId, string storageKey, CancellationToken ct)
    {
        string directory = Path.Combine(Path.GetTempPath(), "rt-generated-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "clip" + Path.GetExtension(storageKey));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            await files.DownloadStorageKeyToFileAsync(projectId, storageKey, path, MaxClipBytes, ct);
            return await probe.ProbeAsync(path, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    /// <summary>The project file a stored generated clip is named by: the one already registered for its key, or a new one; empty when it cannot be registered.</summary>
    internal async Task<Guid> RegisterAsync(Guid projectId, string storageKey, CancellationToken ct)
    {
        try
        {
            if (scopes is not null)
            {
                using IServiceScope scope = scopes.CreateScope();
                if (scope.ServiceProvider.GetService(typeof(WorkflowEngineDbContext)) is WorkflowEngineDbContext db)
                {
                    Guid? existing = await db.ProjectFiles
                        .Where(f => f.ProjectId == projectId && f.StorageKey == storageKey)
                        .Select(f => (Guid?)f.Id)
                        .FirstOrDefaultAsync(ct);
                    if (existing is not null) return existing.Value;
                }
            }

            ProjectWorkspaceFile file = await files.RegisterStoredObjectAsync(
                projectId, storageKey, Path.GetFileName(storageKey), MimeOf(storageKey), 0,
                SummaryStatus.Done, FileIndexingStatus.NotIndexed, ct, category: "agentFiles");
            return file.Id;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Guid.Empty;
        }
    }

    private static string MimeOf(string storageKey) => Path.GetExtension(storageKey).ToLowerInvariant() switch
    {
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        _ => "video/mp4"
    };
}
