using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The one placement rule for a source's camera sound. It acts only on the clips placed in THIS request: an
/// agent-driven placement links a companion audio clip at the picture's range and mutes the picture's own audio;
/// a human placement links the companion and leaves the picture on <c>mix</c>. A still, a source whose probe says
/// it has no audio, or an unknown probe gets no companion, and an existing clip is never touched.
/// </summary>
public static class TimelineAudioCompanion
{
    public const string CameraAudioTrackName = "Camera audio";

    /// <summary>The document with the companion/link/mute ops applied, plus the ops themselves so the caller can keep them in the same change-set and undo.</summary>
    public sealed record Result(EditTimeline Document, IReadOnlyList<JsonObject> Ops, IReadOnlyList<JsonObject> UndoProgram);

    public static async Task<Result> EnsureAsync(
        InferenceApiDbContext db,
        Guid projectId,
        EditTimeline document,
        IReadOnlyCollection<Guid> placedClipIds,
        TimelineEditOrigin origin,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(placedClipIds);
        if (document.ProjectId != projectId || placedClipIds.Count == 0) return Unchanged(document);

        HashSet<Guid> placed = [.. placedClipIds];
        List<MediaClip> pictures = [.. document.Tracks
            .Where(t => t.Kind == TrackKind.Video)
            .SelectMany(t => t.Items)
            .OfType<MediaClip>()
            .Where(c => placed.Contains(c.Id) && c.Enabled && !c.Hold)];

        if (pictures.Count == 0) return Unchanged(document);

        Dictionary<AssetRef, bool?> hasAudio = await ResolveAudioAsync(db, projectId, pictures, ct);
        List<JsonObject> ops = [];

        foreach (MediaClip picture in pictures)
        {
            if (hasAudio.GetValueOrDefault(picture.AssetRef) is not true) continue;

            string linkId = AudioCompanionBuilder.LinkIdFor(picture);
            if (document.Tracks
                .Where(t => t.Kind == TrackKind.Audio)
                .SelectMany(t => t.Items)
                .OfType<MediaClip>()
                .Any(c => string.Equals(c.LinkId, linkId, StringComparison.Ordinal)))
            {
                if (origin == TimelineEditOrigin.Agent && picture.Audio != "muted")
                    ops.Add(SetProperty(picture.Id, "audio", "muted"));
                continue;
            }

            if (picture.LinkId is null) ops.Add(SetProperty(picture.Id, "linkId", linkId));
            if (origin == TimelineEditOrigin.Agent && picture.Audio != "muted")
                ops.Add(SetProperty(picture.Id, "audio", "muted"));

            MediaClip companion = AudioCompanionBuilder.CompanionOf(picture, linkId);
            Track? room = document.Tracks.FirstOrDefault(t => t.Kind == TrackKind.Audio && t.Enabled && !t.Locked
                && t.Items.All(i => i.RecordOut <= companion.RecordIn || i.RecordIn >= companion.RecordOut));
            if (room is not null)
            {
                long index = room.Items.Count(i => i.RecordIn <= companion.RecordIn);
                ops.Add(AudioCompanionBuilder.InsertOp(room.Id.ToString(), companion, index));
            }
            else
            {
                Track created = new(
                    Guid.NewGuid(), TrackKind.Audio, CameraAudioTrackName, null, 100, false, true, false, false, null, [companion]);
                ops.Add(new JsonObject
                {
                    ["type"] = "addTrack",
                    ["index"] = document.Tracks.Count,
                    ["track"] = JsonSerializer.SerializeToNode(created, EditTimelineJson.Options),
                });
            }
        }

        if (ops.Count == 0) return Unchanged(document);

        OpBatchResult batch = new EditTimelineOpsApplier().ApplyBatch(document, ops);
        return batch.Applied
            ? new Result(batch.Document!, ops, batch.Inverses.SelectMany(i => i).ToList())
            : Unchanged(document);
    }

    private static Result Unchanged(EditTimeline document) => new(document, [], []);

    /// <summary>The mediaClip ids an op batch places (insert/append/overwrite/replace, and addTrack items).</summary>
    public static IReadOnlyCollection<Guid> PlacedClipIds(IEnumerable<JsonObject>? ops)
    {
        HashSet<Guid> ids = [];
        foreach (JsonObject op in ops ?? [])
        {
            string? type = op["type"] is JsonValue tv && tv.TryGetValue(out string? word) ? word : null;
            switch (type)
            {
                case "insert":
                case "append":
                case "overwrite":
                case "replace":
                case "placeOnTop":
                    AddIfClip(op["item"], ids);
                    break;
                case "addTrack":
                    if (op["track"] is JsonObject track && track["items"] is JsonArray items)
                        foreach (JsonNode? item in items) AddIfClip(item, ids);
                    break;
            }
        }

        return ids;
    }

    /// <summary>The mediaClip ids a raw request <c>ops</c> element places.</summary>
    public static IReadOnlyCollection<Guid> PlacedClipIds(JsonElement? ops)
    {
        if (ops is not { ValueKind: JsonValueKind.Array } element) return [];
        return PlacedClipIds(element.EnumerateArray().Select(o => JsonNode.Parse(o.GetRawText())).OfType<JsonObject>());
    }

    private static void AddIfClip(JsonNode? item, HashSet<Guid> ids)
    {
        if (item is not JsonObject itemObject) return;
        if (itemObject["type"] is JsonValue type && type.TryGetValue(out string? word) && word == "mediaClip"
            && itemObject["id"] is JsonValue id && Guid.TryParse(id.ToString(), out Guid parsed))
        {
            ids.Add(parsed);
        }
    }

    private static JsonObject SetProperty(Guid itemId, string key, string value) => new()
    {
        ["type"] = "setProperty",
        ["itemId"] = itemId.ToString(),
        ["key"] = key,
        ["value"] = value,
    };

    private static async Task<Dictionary<AssetRef, bool?>> ResolveAudioAsync(
        InferenceApiDbContext db, Guid projectId, IReadOnlyList<MediaClip> pictures, CancellationToken ct)
    {
        Dictionary<AssetRef, bool?> result = [];
        List<Guid> fileIds = [.. pictures.Select(p => p.AssetRef.ProjectFileId).OfType<Guid>().Distinct()];
        List<Guid> resultIds = [.. pictures.Select(p => p.AssetRef.StepResultId).OfType<Guid>().Distinct()];

        Dictionary<Guid, string> fileKeys = fileIds.Count == 0
            ? []
            : await db.ProjectFiles.AsNoTracking()
                .Where(f => fileIds.Contains(f.Id) && f.ProjectId == projectId)
                .Select(f => new { f.Id, f.StorageKey })
                .ToDictionaryAsync(row => row.Id, row => row.StorageKey, ct);
        Dictionary<Guid, string> resultKeys = resultIds.Count == 0
            ? []
            : await db.WorkflowStepResults.AsNoTracking()
                .Where(r => resultIds.Contains(r.Id) && r.WorkflowExecution.ProjectId == projectId && r.OutputStorageKey != null)
                .Select(r => new { r.Id, StorageKey = r.OutputStorageKey! })
                .ToDictionaryAsync(row => row.Id, row => row.StorageKey, ct);

        Dictionary<string, MediaSourceProbe> probes = await StoredMediaProbes.LoadAsync(
            db, projectId, [.. fileKeys.Values, .. resultKeys.Values], ct);

        foreach (MediaClip picture in pictures)
        {
            string? key = picture.AssetRef.ProjectFileId is { } fileId && fileKeys.TryGetValue(fileId, out string? fk) ? fk
                : picture.AssetRef.StepResultId is { } resultId && resultKeys.TryGetValue(resultId, out string? rk) ? rk
                : null;
            result[picture.AssetRef] = key is not null && probes.TryGetValue(key, out MediaSourceProbe? probe) ? probe.HasAudio : null;
        }

        return result;
    }
}
