using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The consent check for a spoken-line file placed in a timeline by hand: it must be one the compile kept, or sit in a voice's folder
/// whose voice may be spoken now. Shared by every render that stages a document's media.
/// </summary>
internal static class HandPlacedVoiceConsent
{
    /// <summary>True when any project file in <paramref name="references"/> is a spoken line that is not kept and whose voice may not be spoken now.</summary>
    public static async Task<bool> AnyRefusedAsync(
        WorkflowEngineDbContext db, Guid projectId, IReadOnlyCollection<AssetRef> references, IReadOnlyList<AnchorVoiceLine> keptLines, CancellationToken ct)
    {
        Guid[] placedFiles = [.. references.Where(r => r.Kind == AssetRefKind.ProjectFile && r.ProjectFileId is not null).Select(r => r.ProjectFileId!.Value)];
        if (placedFiles.Length == 0)
            return false;

        HashSet<Guid> kept = [.. keptLines.Select(l => l.FileId)];
        List<(Guid Id, string Key)> byHand = [.. (await db.ProjectFiles.AsNoTracking()
            .Where(f => f.ProjectId == projectId && (f.SourceKind == VoiceLineStorage.SourceKind || f.SourceKind == VoiceLineStorage.PickupSourceKind) && placedFiles.Contains(f.Id))
            .Select(f => new { f.Id, f.StorageKey }).ToListAsync(ct)).Where(f => !kept.Contains(f.Id)).Select(f => (f.Id, f.StorageKey))];
        if (byHand.Count == 0)
            return false;

        Dictionary<Guid, ProjectVoice> handVoices = await db.ProjectVoices.AsNoTracking().Where(v => v.ProjectId == projectId).ToDictionaryAsync(v => v.Id, ct);
        return RunTimelineVoiceMix.AnyHandPlacedRefused(projectId, byHand.Select(f => f.Key), handVoices, DateTime.UtcNow);
    }
}
