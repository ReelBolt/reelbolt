using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;

namespace ReelBolt.Inference.Api.Controllers.Admin;

/// <summary>The suspension state of one user or organization.</summary>
public sealed record SuspensionResponse(Guid Id, string Kind, DateTime? SuspendedAt);

/// <summary>
/// Platform-admin suspend and unsuspend of a user or an organization. A suspended account's authenticated requests
/// answer 403 <c>ACCOUNT_SUSPENDED</c> within the 30 second membership cache window; nothing is deleted.
/// </summary>
[ApiController]
[Route("api/v1/admin/suspensions")]
[Authorize]
public class AccountSuspensionAdminController(InferenceApiDbContext db, ICurrentUser currentUser, ReelBolt.Inference.Api.Services.Auth.MembershipValidator? validator = null, TimeProvider? time = null, ReelBolt.Inference.Api.Services.Account.IGoSessionEvictor? evictor = null) : ControllerBase
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    [HttpPut("users/{userId:guid}")]
    public Task<IActionResult> SuspendUser(Guid userId, CancellationToken ct) => SetUserAsync(userId, true, ct);

    [HttpDelete("users/{userId:guid}")]
    public Task<IActionResult> UnsuspendUser(Guid userId, CancellationToken ct) => SetUserAsync(userId, false, ct);

    [HttpPut("organizations/{organizationId:guid}")]
    public Task<IActionResult> SuspendOrganization(Guid organizationId, CancellationToken ct) => SetOrganizationAsync(organizationId, true, ct);

    [HttpDelete("organizations/{organizationId:guid}")]
    public Task<IActionResult> UnsuspendOrganization(Guid organizationId, CancellationToken ct) => SetOrganizationAsync(organizationId, false, ct);

    private async Task<IActionResult> SetUserAsync(Guid userId, bool suspend, CancellationToken ct)
    {
        if (!currentUser.IsPlatformAdmin) return Forbid();
        if (suspend && userId == currentUser.UserId) return BadRequest(new { error = "CANNOT_SUSPEND_SELF" });

        var user = await db.ApplicationUsers.FirstOrDefaultAsync(u => u.Id == userId && !u.IsServiceAccount, ct);
        if (user is null) return NotFound();
        if (suspend && user.IsAdmin) return BadRequest(new { error = "CANNOT_SUSPEND_PLATFORM_ADMIN" });

        user.SuspendedAt = suspend ? user.SuspendedAt ?? _time.GetUtcNow().UtcDateTime : null;
        await db.SaveChangesAsync(ct);
        validator?.EvictAll();
        if (evictor is not null) await evictor.EvictAsync(user.Id, null, ct);
        return Ok(new SuspensionResponse(user.Id, "user", user.SuspendedAt));
    }

    private async Task<IActionResult> SetOrganizationAsync(Guid organizationId, bool suspend, CancellationToken ct)
    {
        if (!currentUser.IsPlatformAdmin) return Forbid();

        var org = await db.Organizations.IgnoreQueryFilters().FirstOrDefaultAsync(o => o.Id == organizationId && o.DeletedAt == null, ct);
        if (org is null) return NotFound();

        org.SuspendedAt = suspend ? org.SuspendedAt ?? _time.GetUtcNow().UtcDateTime : null;
        await db.SaveChangesAsync(ct);
        validator?.EvictAll();
        if (evictor is not null) await evictor.EvictAsync(null, org.Id, ct);
        return Ok(new SuspensionResponse(org.Id, "organization", org.SuspendedAt));
    }
}
