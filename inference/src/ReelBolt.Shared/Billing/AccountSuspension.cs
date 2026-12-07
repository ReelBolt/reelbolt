using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Billing;

/// <summary>
/// The one rule for every request, queued run, delivery or timer that acts for an account: it is refused while
/// the organization is suspended or the acting user is suspended. A platform admin acting user is exempt (and
/// then the organization suspension does not apply to them either).
/// </summary>
public static class AccountSuspension
{
    /// <summary>The sites that apply the rule when a deferred or queued action starts (asserted by a guard test).</summary>
    public static readonly string[] DeferredStartSites =
    [
        "ApiRunQueueDispatcher",
        "WebhookDeliveryWorker",
        "AssistantRunWakeSweeper",
        "ExecutionAdmissionGuard",
        "SocialPublishingService.ClaimDueAsync",
        "SocialPublishingService.PublishClaimedAsync",
        "OutputLinkResolver",
        "ReviewLinkResolver",
        "DeviceRequestAuthenticator",
        "PublicOAuthService"
    ];

    /// <summary>Ids of suspended organizations, composable into a query so suspended rows never fill a batch window.</summary>
    public static IQueryable<Guid> SuspendedOrganizationIds(DbContext db) =>
        db.Set<Organization>().IgnoreQueryFilters().AsNoTracking().Where(o => o.SuspendedAt != null).Select(o => o.Id);

    /// <summary>Ids of suspended users who are not platform admins, composable into a query.</summary>
    public static IQueryable<Guid> SuspendedUserIds(DbContext db) =>
        db.Set<ApplicationUser>().AsNoTracking().Where(u => u.SuspendedAt != null && !u.IsAdmin).Select(u => u.Id);

    /// <summary>True when the action must not start for <paramref name="organizationId"/> acting as <paramref name="userId"/>.</summary>
    public static async Task<bool> IsSuspendedAsync(DbContext db, Guid? organizationId, Guid? userId, CancellationToken ct)
    {
        bool userSuspended = false;
        if (userId is { } id)
        {
            var user = await db.Set<ApplicationUser>().AsNoTracking()
                .Where(u => u.Id == id)
                .Select(u => new { u.IsAdmin, u.SuspendedAt })
                .FirstOrDefaultAsync(ct);
            if (user is { IsAdmin: true }) return false;
            userSuspended = user?.SuspendedAt is not null;
        }

        if (userSuspended) return true;
        return organizationId is { } org
            && await db.Set<Organization>().IgnoreQueryFilters().AsNoTracking().AnyAsync(o => o.Id == org && o.SuspendedAt != null, ct);
    }
}
