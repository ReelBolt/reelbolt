using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Assistant;

public static class PictureExportFiles
{
    public static async Task<Dictionary<Guid, string>> ServableNamesAsync(
        DbContext db, Guid projectId, IEnumerable<EditImageExportDto> exports, CancellationToken ct)
    {
        List<Guid> fileIds = [.. exports.Where(e => e.ProjectFileId != null).Select(e => e.ProjectFileId!.Value).Distinct()];
        List<ProjectFile> files = await db.Set<ProjectFile>().AsNoTracking()
            .Where(f => f.ProjectId == projectId && fileIds.Contains(f.Id)
                        && f.CsamStatus != CsamScanStatus.Quarantined && f.ModerationStatus != FileModerationStatus.Quarantined)
            .ToListAsync(ct);
        HashSet<Guid> held = await OutputGate.HeldFileIdsAsync(db, projectId, files, ct);
        return files.Where(f => !held.Contains(f.Id)).ToDictionary(f => f.Id, f => f.OriginalFileName);
    }
}
