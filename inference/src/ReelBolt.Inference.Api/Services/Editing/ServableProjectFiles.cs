using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.Editing;

/// <summary>
/// The one status filter for project files an editing route or tool may offer: not CSAM-quarantined, not moderation-quarantined and not
/// under a quarantine key. The OTIO import route, the proposal route's sound list and the MCP timeline host all use it, so no surface
/// offers a file the others refuse.
/// </summary>
public static class ServableProjectFiles
{
    public static IQueryable<ProjectFile> Servable(this IQueryable<ProjectFile> files) =>
        files.Where(f => f.CsamStatus != CsamScanStatus.Quarantined
            && f.ModerationStatus != FileModerationStatus.Quarantined
            && !f.StorageKey.Contains("/quarantine/"));
}
