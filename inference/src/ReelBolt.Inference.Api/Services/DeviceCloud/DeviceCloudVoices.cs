using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Services.DeviceCloud;

public static class DeviceCloudVoices
{
    public static IQueryable<ProjectVoice> InWorkspace(InferenceApiDbContext db, Guid organizationId) =>
        db.ProjectVoices.IgnoreQueryFilters().AsNoTracking()
            .Where(v => db.Projects.IgnoreQueryFilters().Any(p => p.Id == v.ProjectId && p.OrganizationId == organizationId));

    public static async Task<ProjectVoice?> UsableAsync(
        InferenceApiDbContext db, Guid organizationId, Guid voiceId, DateTime now, CancellationToken ct)
    {
        ProjectVoice? voice = await InWorkspace(db, organizationId).FirstOrDefaultAsync(v => v.Id == voiceId, ct);
        return voice is not null && voice.IsSelectable(now) && !string.IsNullOrWhiteSpace(voice.RemoteVoiceId) ? voice : null;
    }
}
