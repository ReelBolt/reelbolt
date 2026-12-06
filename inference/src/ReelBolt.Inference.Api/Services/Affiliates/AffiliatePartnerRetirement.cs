using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models.Affiliates;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// What happens to a partner when its workspace is purged (docs/design/affiliate-partners.md section 10): refused with
/// <see cref="ActivePartnershipCode"/> while the partnership is active, otherwise the workspace goes and the partner keeps
/// its row with a null organization, its balance still payable and visible to the platform admin.
/// </summary>
public static class AffiliatePartnerRetirement
{
    public const string ActivePartnershipCode = "PARTNERSHIP_ACTIVE";

    public static Task<bool> HasActivePartnershipAsync(InferenceApiDbContext db, Guid organizationId, CancellationToken ct) =>
        db.AffiliatePartners.AsNoTracking().AnyAsync(p => p.OrganizationId == organizationId && p.ArchivedAt == null, ct);

    public static async Task DetachOrganizationsAsync(InferenceApiDbContext db, IReadOnlyCollection<Guid> organizationIds, CancellationToken ct)
    {
        List<AffiliatePartner> partners = await db.AffiliatePartners
            .Where(p => p.OrganizationId != null && organizationIds.Contains(p.OrganizationId.Value) && p.ArchivedAt != null)
            .ToListAsync(ct);
        foreach (AffiliatePartner partner in partners)
        {
            partner.OrganizationId = null;
        }
    }
}
