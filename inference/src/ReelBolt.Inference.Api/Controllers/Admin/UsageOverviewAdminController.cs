using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.Admin;

/// <summary>One organization's platform-borne cost and estimated bring-your-own spend over the window.</summary>
public sealed record OrgUsageOverviewDto(
    Guid OrganizationId,
    string? OrganizationName,
    double PlatformCostUsd,
    double StorageGbDays,
    double ComputeSeconds,
    double ModerationCostUsd,
    double AsrSeconds,
    double AsrCostUsd,
    double EstimatedByoUsd);

/// <summary>The operator's view of what the free open beta costs to host.</summary>
public sealed record UsageOverviewResponse(
    DateTime From,
    DateTime To,
    int Days,
    double PlatformCostUsd,
    double EstimatedByoUsd,
    IReadOnlyList<OrgUsageOverviewDto> Organizations);

/// <summary>
/// Platform-admin-only report of what each organization costs the platform while the free open beta runs: storage
/// GB-days, compute and render seconds, moderation and transcription cost, plus the estimated spend on the
/// organization's own providers. Served only while <c>OpenBeta:Enabled</c> is on.
/// </summary>
[ApiController]
[Route("api/v1/billing/admin/usage-overview")]
[Authorize]
public class UsageOverviewAdminController(
    InferenceApiDbContext db,
    ICurrentUser currentUser,
    IOptions<OpenBetaOptions> openBeta) : ControllerBase
{
    public const int DefaultDays = 30;
    public const int MaxDays = 366;
    public const int MaxOrganizations = 500;

    private static readonly UsageKind[] ComputeKinds =
        [UsageKind.RenderOutputSeconds, UsageKind.EncodeOutputSeconds, UsageKind.AnalyzeMediaSeconds];

    /// <summary>Per-organization platform-borne cost over the last <paramref name="days"/> days, dearest first.</summary>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int? days = null, CancellationToken ct = default)
    {
        if (!openBeta.Value.Enabled) return NotFound();
        if (!currentUser.IsPlatformAdmin) return Forbid();

        int window = Math.Clamp(days ?? DefaultDays, 1, MaxDays);
        DateTime to = DateTime.UtcNow;
        DateTime from = to.AddDays(-window);

        var raw = await db.UsageEvents.AsNoTracking()
            .Where(e => e.OccurredAt >= from && e.OccurredAt < to)
            .GroupBy(e => new { e.OrganizationId, e.Source, e.Kind, e.BillingMode })
            .Select(g => new
            {
                g.Key.OrganizationId,
                g.Key.Source,
                g.Key.Kind,
                g.Key.BillingMode,
                Quantity = g.Sum(e => e.Quantity),
                Cost = g.Sum(e => e.CostUsd),
                Estimated = g.Sum(e => e.EstimatedCostUsd) ?? 0m
            })
            .ToListAsync(ct);

        List<OrgUsageOverviewDto> orgs = raw
            .GroupBy(r => r.OrganizationId)
            .Select(g =>
            {
                var platform = g.Where(r => r.BillingMode == UsageBillingMode.Platform).ToList();
                return new
                {
                    OrganizationId = g.Key,
                    Platform = platform.Sum(r => r.Cost),
                    Storage = platform.Where(r => r.Kind == UsageKind.StorageGbDay).Sum(r => r.Quantity),
                    Compute = platform.Where(r => ComputeKinds.Contains(r.Kind)).Sum(r => r.Quantity),
                    Moderation = platform.Where(r => r.Source == UsageSource.Moderation).Sum(r => r.Cost),
                    AsrSeconds = platform.Where(r => r.Kind == UsageKind.AsrAudioSeconds).Sum(r => r.Quantity),
                    AsrCost = platform.Where(r => r.Kind == UsageKind.AsrAudioSeconds).Sum(r => r.Cost),
                    Byo = g.Where(r => r.BillingMode == UsageBillingMode.Byo).Sum(r => r.Estimated)
                };
            })
            .OrderByDescending(o => o.Platform).ThenByDescending(o => o.Byo)
            .Take(MaxOrganizations)
            .Select(o => new OrgUsageOverviewDto(
                o.OrganizationId, null,
                OpenBetaMeter.RoundUsd(o.Platform), (double)decimal.Round(o.Storage, 6), (double)decimal.Round(o.Compute, 3),
                OpenBetaMeter.RoundUsd(o.Moderation), (double)decimal.Round(o.AsrSeconds, 3), OpenBetaMeter.RoundUsd(o.AsrCost),
                OpenBetaMeter.RoundUsd(o.Byo)))
            .ToList();

        List<Guid> ids = [.. orgs.Select(o => o.OrganizationId)];
        Dictionary<Guid, string> names = await db.Organizations.AsNoTracking()
            .Where(o => ids.Contains(o.Id))
            .Select(o => new { o.Id, o.Name })
            .ToDictionaryAsync(o => o.Id, o => o.Name, ct);

        List<OrgUsageOverviewDto> named = [.. orgs.Select(o => o with { OrganizationName = names.GetValueOrDefault(o.OrganizationId) })];
        return Ok(new UsageOverviewResponse(
            from, to, window,
            OpenBetaMeter.RoundUsd(raw.Where(r => r.BillingMode == UsageBillingMode.Platform).Sum(r => r.Cost)),
            OpenBetaMeter.RoundUsd(raw.Where(r => r.BillingMode == UsageBillingMode.Byo).Sum(r => r.Estimated)),
            named));
    }
}
