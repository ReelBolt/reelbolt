using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>Referral counts of a partner workspace. Carries no monetary member, so a role without money access can receive it.</summary>
public sealed record PartnerCountsDto(int Links, long Clicks, int Signups, int PayingCustomers, int ReferredCustomers);

/// <summary>One partner link with its funnel counts. Carries no monetary member.</summary>
public sealed record PartnerLinkDto(
    Guid Id,
    string Code,
    string Campaign,
    string Placement,
    string DestinationPath,
    DateTime CreatedAt,
    DateTime? ArchivedAt,
    long Clicks,
    int Signups,
    int PayingCustomers);

public sealed record PartnerMoneyDto(string CurrencyCode, long AmountMinor);

public sealed record PartnerClosedPeriodDto(DateOnly Start, DateOnly End, DateOnly DueDate, IReadOnlyList<PartnerMoneyDto> Amounts);

public sealed record PartnerEarningsDto(
    DateOnly CurrentPeriodStart,
    DateOnly CurrentPeriodEnd,
    IReadOnlyList<PartnerMoneyDto> CurrentPeriodAccrued,
    DateOnly? NextPayoutDate,
    IReadOnlyList<PartnerMoneyDto> NextPayout,
    IReadOnlyList<PartnerClosedPeriodDto> ClosedUnpaid);

public sealed record PartnerPeriodTotalDto(string CurrencyCode, long TotalMinor, long CarryInMinor, long PayableMinor);

public sealed record PartnerPayoutDto(string CurrencyCode, long AmountMinor, string Reference, DateOnly PaidAt);

public sealed record PartnerPeriodDto(
    DateOnly Start,
    DateOnly End,
    string State,
    DateOnly DueDate,
    IReadOnlyList<PartnerPeriodTotalDto> Totals,
    IReadOnlyList<PartnerPayoutDto> Payouts);

public sealed record PartnerCustomerDto(
    string Label,
    string SignedUpMonth,
    IReadOnlyList<PartnerMoneyDto> Revenue,
    IReadOnlyList<PartnerMoneyDto> Commission);

public sealed record PartnerCustomersDto(IReadOnlyList<PartnerCustomerDto> Items, bool HasMore, string? NextCursor);

/// <summary>
/// The partner workspace of the caller's active organization. The caller's role is read from the
/// database on every call, never from the token. No active organization, an organization that is not
/// a partner and no membership answer 404; a membership whose role may not see the data answers 403.
/// Money is served to Owner and Billing only.
/// </summary>
[ApiController]
[Route("api/v1/partner")]
[Authorize]
[TypeFilter(typeof(AffiliatesEnabledFilter))]
public class PartnerController(
    InferenceApiDbContext db,
    ICurrentUser currentUser,
    IOptions<AffiliatesOptions> options,
    TimeProvider? time = null) : ControllerBase
{
    private const int DefaultCustomerPageSize = 100;
    private const int MaxCustomerPageSize = 500;

    private DateOnly Today => DateOnly.FromDateTime((time ?? TimeProvider.System).GetUtcNow().UtcDateTime);

    private sealed record Access(AffiliatePartner? Partner, IActionResult? Refusal);

    [HttpGet("overview")]
    public async Task<IActionResult> Overview(CancellationToken ct)
    {
        var access = await ResolveAsync(moneyRequired: false, ct);
        if (access.Partner is not { } partner) return access.Refusal!;

        var links = await LinkRowsAsync(partner.Id, ct);
        var referred = await db.AffiliateReferrals.AsNoTracking().CountAsync(r => r.PartnerId == partner.Id, ct);
        var paying = await PayingReferralsByLinkAsync(partner.Id, ct);
        return Ok(new PartnerCountsDto(
            links.Count,
            links.Sum(l => l.Clicks),
            links.Sum(l => l.Signups),
            paying.Values.Sum(),
            referred));
    }

    [HttpGet("links")]
    public async Task<IActionResult> Links(CancellationToken ct)
    {
        var access = await ResolveAsync(moneyRequired: false, ct);
        if (access.Partner is not { } partner) return access.Refusal!;

        var rows = await LinkRowsAsync(partner.Id, ct);
        var paying = await PayingReferralsByLinkAsync(partner.Id, ct);
        return Ok(rows
            .Select(l => new PartnerLinkDto(
                l.Id, l.Code, l.Campaign, l.Placement, l.DestinationPath, l.CreatedAt, l.ArchivedAt,
                l.Clicks, l.Signups, paying.GetValueOrDefault(l.Id)))
            .ToList());
    }

    [HttpGet("earnings")]
    public async Task<IActionResult> Earnings(CancellationToken ct)
    {
        var access = await ResolveAsync(moneyRequired: true, ct);
        if (access.Partner is not { } partner) return access.Refusal!;

        var periods = await ComputePeriodsAsync(partner.Id, ct);
        var current = periods.LastOrDefault(p => p.State == PayoutPeriodState.Open) ?? periods[^1];

        var owedByPeriod = periods
            .Select(p => (Period: p, Owed: Owed(p)))
            .Where(x => x.Owed.Count > 0)
            .ToList();
        var next = owedByPeriod.FirstOrDefault();
        var closedUnpaid = owedByPeriod
            .Where(x => x.Period.State != PayoutPeriodState.Open)
            .Select(x => new PartnerClosedPeriodDto(x.Period.Period.Start, x.Period.Period.End, x.Period.DueDate, x.Owed))
            .ToList();

        return Ok(new PartnerEarningsDto(
            current.Period.Start,
            current.Period.End,
            current.Figures.Where(f => f.TotalMinor != 0).Select(f => new PartnerMoneyDto(f.CurrencyCode, f.TotalMinor)).ToList(),
            next.Owed is null ? null : next.Period.DueDate,
            next.Owed ?? [],
            closedUnpaid));
    }

    [HttpGet("periods")]
    public async Task<IActionResult> Periods(CancellationToken ct)
    {
        var access = await ResolveAsync(moneyRequired: true, ct);
        if (access.Partner is not { } partner) return access.Refusal!;

        var periods = await ComputePeriodsAsync(partner.Id, ct);
        return Ok(periods
            .Where(p => p.State != PayoutPeriodState.Open)
            .Reverse()
            .Select(p => new PartnerPeriodDto(
                p.Period.Start,
                p.Period.End,
                p.State.ToString().ToLowerInvariant(),
                p.DueDate,
                p.Figures.Select(f => new PartnerPeriodTotalDto(f.CurrencyCode, f.TotalMinor, f.CarryInMinor, f.PayableMinor)).ToList(),
                p.Payouts.Select(o => new PartnerPayoutDto(o.CurrencyCode, o.AmountMinor, o.Reference, o.PaidAt)).ToList()))
            .ToList());
    }

    [HttpGet("customers")]
    public async Task<IActionResult> Customers([FromQuery] string? cursor, [FromQuery] int? limit, CancellationToken ct)
    {
        var access = await ResolveAsync(moneyRequired: true, ct);
        if (access.Partner is not { } partner) return access.Refusal!;

        var afterOrdinal = 0;
        if (!string.IsNullOrEmpty(cursor) && !TryDecodeCustomerCursor(cursor, out afterOrdinal))
            return BadRequest(new { error = "INVALID_CURSOR" });
        var pageSize = Math.Clamp(limit ?? DefaultCustomerPageSize, 1, MaxCustomerPageSize);

        var referrals = await db.AffiliateReferrals.AsNoTracking()
            .Where(r => r.PartnerId == partner.Id && r.Ordinal > afterOrdinal)
            .OrderBy(r => r.Ordinal)
            .Take(pageSize + 1)
            .Select(r => new { r.Id, r.Ordinal, r.SignedUpAt })
            .ToListAsync(ct);
        var hasMore = referrals.Count > pageSize;
        if (hasMore) referrals.RemoveAt(referrals.Count - 1);
        var nextCursor = hasMore ? EncodeCustomerCursor(referrals[^1].Ordinal) : null;
        var pageReferralIds = referrals.Select(r => r.Id).ToList();
        var figures = await db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.PartnerId == partner.Id && e.State == AffiliateVocabulary.StateCounted && pageReferralIds.Contains(e.ReferralId))
            .GroupBy(e => new { e.ReferralId, e.CurrencyCode })
            .Select(g => new { g.Key.ReferralId, g.Key.CurrencyCode, Revenue = g.Sum(e => e.BaseMinor), Commission = g.Sum(e => e.AmountMinor) })
            .ToListAsync(ct);
        var byReferral = figures.ToLookup(f => f.ReferralId);

        return Ok(new PartnerCustomersDto(
            referrals
                .Select(r => new PartnerCustomerDto(
                    $"Customer {r.Ordinal}",
                    r.SignedUpAt.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
                    byReferral[r.Id].Select(f => new PartnerMoneyDto(f.CurrencyCode, f.Revenue)).ToList(),
                    byReferral[r.Id].Select(f => new PartnerMoneyDto(f.CurrencyCode, f.Commission)).ToList()))
                .ToList(),
            hasMore,
            nextCursor));
    }

    private static string EncodeCustomerCursor(int ordinal) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static bool TryDecodeCustomerCursor(string cursor, out int ordinal)
    {
        ordinal = 0;
        try
        {
            var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static List<PartnerMoneyDto> Owed(ComputedPeriod period) =>
        period.Figures
            .Where(f => f.PayableMinor > 0 && period.Payouts.All(o => o.CurrencyCode != f.CurrencyCode))
            .Select(f => new PartnerMoneyDto(f.CurrencyCode, f.PayableMinor))
            .ToList();

    private async Task<Access> ResolveAsync(bool moneyRequired, CancellationToken ct)
    {
        if (!options.Value.Enabled) return new Access(null, NotFound());
        if (currentUser.OrganizationId is not { } orgId) return new Access(null, NotFound());

        var userId = currentUser.UserId;
        OrganizationRole? role = await db.OrganizationMemberships.AsNoTracking()
            .Where(m => m.OrganizationId == orgId && m.UserId == userId)
            .Select(m => (OrganizationRole?)m.Role)
            .FirstOrDefaultAsync(ct);
        if (role is null) return new Access(null, NotFound());

        var partner = await db.AffiliatePartners.AsNoTracking().FirstOrDefaultAsync(p => p.OrganizationId == orgId, ct);
        if (partner is null) return new Access(null, NotFound());

        var allowed = moneyRequired
            ? role is OrganizationRole.Owner or OrganizationRole.Billing
            : role is OrganizationRole.Owner or OrganizationRole.Billing or OrganizationRole.Admin;
        return allowed
            ? new Access(partner, null)
            : new Access(null, StatusCode(StatusCodes.Status403Forbidden, new { message = "Forbidden.", code = "FORBIDDEN" }));
    }

    private sealed record LinkRow(Guid Id, string Code, string Campaign, string Placement, string DestinationPath, DateTime CreatedAt, DateTime? ArchivedAt, long Clicks, int Signups);

    private async Task<List<LinkRow>> LinkRowsAsync(Guid partnerId, CancellationToken ct)
    {
        var links = await db.MarketingLinks.AsNoTracking()
            .Where(l => l.AffiliatePartnerId == partnerId)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(ct);
        var ids = links.Select(l => l.Id).ToList();
        var clicks = await db.MarketingLinkDailyStats.AsNoTracking()
            .Where(s => ids.Contains(s.LinkId))
            .GroupBy(s => s.LinkId)
            .Select(g => new { LinkId = g.Key, Clicks = g.Sum(s => (long)s.Clicks) })
            .ToDictionaryAsync(x => x.LinkId, x => x.Clicks, ct);
        var signups = await db.AffiliateReferrals.AsNoTracking()
            .Where(r => r.PartnerId == partnerId)
            .GroupBy(r => r.LinkId)
            .Select(g => new { LinkId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LinkId, x => x.Count, ct);
        return links
            .Select(l => new LinkRow(
                l.Id, l.Code, l.Campaign, l.Placement, l.DestinationPath, l.CreatedAt, l.ArchivedAt,
                clicks.GetValueOrDefault(l.Id), signups.GetValueOrDefault(l.Id)))
            .ToList();
    }

    private async Task<Dictionary<Guid, int>> PayingReferralsByLinkAsync(Guid partnerId, CancellationToken ct)
    {
        var payingIds = db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.PartnerId == partnerId && e.Kind == AffiliateVocabulary.EntryCommission)
            .Select(e => e.ReferralId);
        return await db.AffiliateReferrals.AsNoTracking()
            .Where(r => r.PartnerId == partnerId && payingIds.Contains(r.Id))
            .GroupBy(r => r.LinkId)
            .Select(g => new { LinkId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LinkId, x => x.Count, ct);
    }

    private async Task<IReadOnlyList<ComputedPeriod>> ComputePeriodsAsync(Guid partnerId, CancellationToken ct)
    {
        var terms = (await db.AffiliatePartnerTerms.AsNoTracking()
                .Where(t => t.PartnerId == partnerId)
                .ToListAsync(ct))
            .Select(t => new PayoutTerms(t.EffectiveFrom, t.MonthsPerPeriod, t.AnchorDate, t.PayoutDelayDays))
            .ToList();
        var entries = await db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.PartnerId == partnerId && e.State == AffiliateVocabulary.StateCounted)
            .Select(e => new LedgerEntryInput(e.CountedAt, e.CurrencyCode, e.AmountMinor))
            .ToListAsync(ct);
        var payouts = await db.AffiliatePayouts.AsNoTracking()
            .Where(p => p.PartnerId == partnerId)
            .Select(p => new LedgerPayoutInput(p.PeriodStart, p.CurrencyCode, p.AmountMinor, p.Reference, p.PaidAt))
            .ToListAsync(ct);
        return PartnerPeriodLedger.Compute(terms, entries, payouts, Today);
    }
}
