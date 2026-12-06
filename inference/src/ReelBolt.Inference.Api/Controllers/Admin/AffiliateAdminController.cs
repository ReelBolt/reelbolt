using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Shared.Auth;

namespace ReelBolt.Inference.Api.Controllers.Admin;

public sealed record AffiliateResolveRequest(long? NetMinor);

/// <summary>
/// Affiliate partners, platform admin only (docs/design/affiliate-partners.md section 6). With the programme
/// off every action answers a bare 404 before anything else; with it on, the platform admin flag is re-read
/// first in every action.
/// </summary>
[ApiController]
[Route("api/v1/affiliates/admin")]
[Authorize]
[TypeFilter(typeof(AffiliatesEnabledFilter))]
public class AffiliateAdminController(
    AffiliateAdminService service,
    IOptions<AffiliatesOptions> options,
    ICurrentUser currentUser) : ControllerBase
{
    [HttpGet("partners")]
    public async Task<IActionResult> ListPartners(CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(new { items = await service.ListPartnersAsync(ct) }));
    }

    [HttpPost("partners")]
    public async Task<IActionResult> CreatePartner([FromBody] AffiliatePartnerCreateInput body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.CreatePartnerAsync(body, Audit(), ct)));
    }

    [HttpGet("partners/{id:guid}")]
    public async Task<IActionResult> GetPartner(Guid id, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.GetPartnerAsync(id, ct)));
    }

    [HttpPatch("partners/{id:guid}")]
    public async Task<IActionResult> PatchPartner(Guid id, [FromBody] AffiliatePartnerPatchInput body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.PatchPartnerAsync(id, body, Audit(), ct)));
    }

    [HttpGet("organizations")]
    public async Task<IActionResult> SearchOrganizations([FromQuery] string? q, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(new { items = await service.SearchOrganizationsAsync(q, ct) }));
    }

    [HttpGet("partners/{id:guid}/terms")]
    public async Task<IActionResult> ListTerms(Guid id, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(new { items = await service.ListTermsAsync(id, ct) }));
    }

    [HttpPost("partners/{id:guid}/terms")]
    public async Task<IActionResult> AppendTerms(Guid id, [FromBody] AffiliateTermsInput body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.AppendTermsAsync(id, body, Audit(), ct)));
    }

    [HttpGet("partners/{id:guid}/links")]
    public async Task<IActionResult> ListLinks(Guid id, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(new { items = await service.ListLinksAsync(id, ct) }));
    }

    [HttpPost("partners/{id:guid}/links")]
    public async Task<IActionResult> CreateLink(Guid id, [FromBody] AffiliateLinkCreateInput body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.CreateLinkAsync(id, body, Audit(), ct)));
    }

    [HttpPatch("partners/{id:guid}/links/{linkId:guid}")]
    public async Task<IActionResult> PatchLink(Guid id, Guid linkId, [FromBody] JsonElement body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.PatchLinkAsync(id, linkId, body, Audit(), ct)));
    }

    [HttpGet("partners/{id:guid}/periods")]
    public async Task<IActionResult> ListPeriods(Guid id, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(new { items = await service.ListPeriodsAsync(id, ct) }));
    }

    [HttpGet("partners/{id:guid}/periods/{start}/entries")]
    public async Task<IActionResult> ListEntries(Guid id, string start, [FromQuery] string? cursor, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.ListEntriesAsync(id, PeriodStart(start), cursor, ct)));
    }

    [HttpPost("partners/{id:guid}/periods/{start}/payouts")]
    public async Task<IActionResult> RecordPayout(Guid id, string start, [FromBody] AffiliatePayoutInput body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.RecordPayoutAsync(id, PeriodStart(start), body, Audit(), ct)));
    }

    [HttpPost("partners/{id:guid}/entries/{entryId:guid}/resolve")]
    public async Task<IActionResult> ResolveEntry(Guid id, Guid entryId, [FromBody] AffiliateResolveRequest body, CancellationToken ct)
    {
        if (Gate() is { } denied) return denied;
        return await Run(async () => Ok(await service.ResolveEntryAsync(id, entryId, body.NetMinor, Audit(), ct)));
    }

    private IActionResult? Gate()
    {
        if (!options.Value.Enabled) return NotFound();
        if (!currentUser.IsPlatformAdmin) return Forbid();
        return null;
    }

    private AffiliateAuditContext Audit() => new(
        currentUser.UserId,
        HttpContext?.Connection.RemoteIpAddress?.ToString(),
        Request?.Headers.UserAgent.ToString());

    private static DateOnly PeriodStart(string start)
        => DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            ? parsed
            : throw new AffiliateRefusal(400, "PERIOD_START_INVALID");

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (AffiliateRefusal refusal)
        {
            return StatusCode(refusal.Status, new { message = refusal.Message, code = refusal.Code });
        }
    }
}
