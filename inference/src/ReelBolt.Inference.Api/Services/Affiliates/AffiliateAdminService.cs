using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Marketing.Links;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Acquisition;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// The platform admin side of the affiliate programme (docs/design/affiliate-partners.md sections 2, 5 and 6).
/// Authority is the controller's job; nothing here is scoped to an organization.
/// </summary>
public sealed partial class AffiliateAdminService(
    InferenceApiDbContext db,
    TrackedLinkService links,
    AffiliateLedgerService ledger,
    TimeProvider? clock = null)
{
    public const int DisplayNameMaxLength = 80;
    public const int ReferenceMaxLength = 200;
    public const int EntriesPageSize = 50;
    public const int OrganizationSearchLimit = 20;
    public const string PartnerChannel = "partner";
    public const string ReferralMedium = "referral";

    private const int MaxPeriods = 1200;
    private const string OpenState = "open";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"^[A-Z]{3}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyShape();

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private DateOnly Today => DateOnly.FromDateTime(Now);

    public async Task<IReadOnlyList<AffiliatePartnerDto>> ListPartnersAsync(CancellationToken ct)
    {
        List<AffiliatePartner> partners = await db.AffiliatePartners.AsNoTracking()
            .OrderBy(p => p.DisplayName).ThenBy(p => p.Id).ToListAsync(ct);
        List<AffiliatePartnerDto> result = [];
        foreach (AffiliatePartner partner in partners) result.Add(await ViewAsync(partner, ct));
        return result;
    }

    public async Task<AffiliatePartnerDto> GetPartnerAsync(Guid id, CancellationToken ct)
        => await ViewAsync(await RequirePartnerAsync(id, ct, track: false), ct);

    public async Task<AffiliatePartnerDto> CreatePartnerAsync(
        AffiliatePartnerCreateInput input, AffiliateAuditContext audit, CancellationToken ct)
    {
        string kind = RequireKind(input.Kind);
        string displayName = RequireDisplayName(input.DisplayName);
        if (input.OrganizationId is not { } organizationId || organizationId == Guid.Empty)
            throw new AffiliateRefusal(400, "ORGANIZATION_REQUIRED");
        if (input.Terms is null) throw new AffiliateRefusal(400, "TERMS_REQUIRED");
        DateOnly effectiveFrom = input.Terms.EffectiveFrom ?? Today;
        if (effectiveFrom > Today) throw new AffiliateRefusal(400, "EFFECTIVE_FROM_FUTURE");

        Organization? organization = await db.Organizations.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == organizationId && o.DeletedAt == null, ct);
        if (organization is null) throw new AffiliateRefusal(404, "ORGANIZATION_NOT_FOUND");
        if (organization.Kind != OrganizationKind.Team) throw new AffiliateRefusal(400, "PARTNER_ORG_KIND");
        if (await db.AffiliatePartners.AsNoTracking().AnyAsync(p => p.OrganizationId == organizationId, ct))
            throw new AffiliateRefusal(409, "ALREADY_PARTNER");

        DateTime now = Now;
        AffiliatePartner partner = new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            Kind = kind,
            DisplayName = displayName,
            CreatedAt = now,
            CreatedByUserId = audit.ActorUserId,
        };
        AffiliatePartnerTerms terms = BuildTerms(partner.Id, input.Terms, effectiveFrom, now, audit.ActorUserId);
        db.AffiliatePartners.Add(partner);
        db.AffiliatePartnerTerms.Add(terms);
        db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.partner.create", new { partnerId = partner.Id, organizationId, kind }, now));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ProjectOrganizationRules.IsUniqueViolation(ex))
        {
            throw new AffiliateRefusal(409, "ALREADY_PARTNER");
        }

        return await ViewAsync(partner, ct);
    }

    public async Task<AffiliatePartnerDto> PatchPartnerAsync(
        Guid id, AffiliatePartnerPatchInput input, AffiliateAuditContext audit, CancellationToken ct)
    {
        AffiliatePartner partner = await RequirePartnerAsync(id, ct, track: true);
        List<string> changed = [];
        if (input.DisplayName is not null)
        {
            partner.DisplayName = RequireDisplayName(input.DisplayName);
            changed.Add("displayName");
        }

        if (input.Kind is not null)
        {
            partner.Kind = RequireKind(input.Kind);
            changed.Add("kind");
        }

        if (input.Archived is { } archived)
        {
            await ApplyPartnerArchiveAsync(partner, archived, ct);
            changed.Add("archived");
        }

        if (changed.Count > 0)
        {
            db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.partner.update", new { partnerId = id, changed }, Now));
            await db.SaveChangesAsync(ct);
        }

        return await ViewAsync(partner, ct);
    }

    private async Task ApplyPartnerArchiveAsync(AffiliatePartner partner, bool archive, CancellationToken ct)
    {
        DateTime now = Now;
        if (archive && partner.ArchivedAt is null)
        {
            partner.ArchivedAt = now;
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod { Id = Guid.NewGuid(), PartnerId = partner.Id, StartedAt = now });
        }
        else if (!archive && partner.ArchivedAt is { } archivedAt)
        {
            if (await IsWorkspaceRemovedAsync(partner.OrganizationId, ct)) throw new AffiliateRefusal(409, "PARTNER_WORKSPACE_REMOVED");
            await CloseArchivePeriodsAsync(partner.Id, null, archivedAt, now, ct);
            partner.ArchivedAt = null;
        }
    }

    private async Task<bool> IsWorkspaceRemovedAsync(Guid? organizationId, CancellationToken ct)
        => organizationId is not { } id
            || await db.Organizations.AsNoTracking().AnyAsync(o => o.Id == id && o.DeletedAt != null, ct);

    private async Task CloseArchivePeriodsAsync(Guid partnerId, Guid? linkId, DateTime archivedAt, DateTime now, CancellationToken ct)
    {
        List<AffiliateArchivePeriod> open = await db.AffiliateArchivePeriods
            .Where(a => a.PartnerId == partnerId && a.LinkId == linkId && a.EndedAt == null).ToListAsync(ct);
        foreach (AffiliateArchivePeriod period in open) period.EndedAt = now;
        if (open.Count == 0)
        {
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                LinkId = linkId,
                StartedAt = archivedAt,
                EndedAt = now,
            });
        }
    }

    private async Task RecordLinkArchiveChangeAsync(Guid partnerId, Guid linkId, DateTime? before, DateTime? after, CancellationToken ct)
    {
        DateTime now = Now;
        if (before is null && after is { } startedAt)
        {
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                LinkId = linkId,
                StartedAt = startedAt,
            });
        }
        else if (before is { } archivedAt && after is null)
        {
            await CloseArchivePeriodsAsync(partnerId, linkId, archivedAt, now, ct);
        }
    }

    private async Task<IDbContextTransaction?> BeginUnitOfWorkAsync(CancellationToken ct)
        => db.Database.CurrentTransaction is null && db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

    public async Task<IReadOnlyList<AffiliateOrganizationDto>> SearchOrganizationsAsync(string? query, CancellationToken ct)
    {
        string q = (query ?? string.Empty).Trim().ToLowerInvariant();
        if (q.Length == 0) throw new AffiliateRefusal(400, "QUERY_REQUIRED");
        List<Organization> rows = await db.Organizations.AsNoTracking()
            .Where(o => o.Kind == OrganizationKind.Team && o.DeletedAt == null
                && (o.Name.ToLower().Contains(q) || o.Slug.ToLower().Contains(q)))
            .OrderBy(o => o.Name).ThenBy(o => o.Id)
            .Take(OrganizationSearchLimit)
            .ToListAsync(ct);
        HashSet<Guid> ids = rows.Select(o => o.Id).ToHashSet();
        HashSet<Guid> partnered = (await db.AffiliatePartners.AsNoTracking()
            .Where(p => p.OrganizationId != null && ids.Contains(p.OrganizationId.Value)).Select(p => p.OrganizationId!.Value).ToListAsync(ct)).ToHashSet();
        return [.. rows.Select(o => new AffiliateOrganizationDto(o.Id, o.Name, o.Slug, partnered.Contains(o.Id)))];
    }

    public async Task<IReadOnlyList<AffiliateTermsDto>> ListTermsAsync(Guid partnerId, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        List<AffiliatePartnerTerms> rows = await db.AffiliatePartnerTerms.AsNoTracking()
            .Where(t => t.PartnerId == partnerId).ToListAsync(ct);
        return [.. rows.OrderByDescending(t => t.EffectiveFrom).Select(TermsView)];
    }

    public async Task<AffiliateTermsDto> AppendTermsAsync(
        Guid partnerId, AffiliateTermsInput input, AffiliateAuditContext audit, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        if (input.EffectiveFrom is not { } effectiveFrom) throw new AffiliateRefusal(400, "EFFECTIVE_FROM_INVALID");
        if (effectiveFrom < Today) throw new AffiliateRefusal(400, "EFFECTIVE_FROM_PAST");
        DateTime now = Now;
        AffiliatePartnerTerms terms = BuildTerms(partnerId, input, effectiveFrom, now, audit.ActorUserId);
        if (await db.AffiliatePartnerTerms.AsNoTracking().AnyAsync(t => t.PartnerId == partnerId && t.EffectiveFrom == effectiveFrom, ct))
            throw new AffiliateRefusal(409, "TERMS_DATE_TAKEN");

        db.AffiliatePartnerTerms.Add(terms);
        db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.terms.append", new { partnerId, effectiveFrom = effectiveFrom.ToString("yyyy-MM-dd") }, now));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ProjectOrganizationRules.IsUniqueViolation(ex))
        {
            throw new AffiliateRefusal(409, "TERMS_DATE_TAKEN");
        }

        return TermsView(terms);
    }

    public async Task<IReadOnlyList<AffiliateLinkDto>> ListLinksAsync(Guid partnerId, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        List<MarketingLink> rows = await db.MarketingLinks.AsNoTracking()
            .Where(l => l.AffiliatePartnerId == partnerId)
            .OrderByDescending(l => l.CreatedAt).ThenBy(l => l.Code)
            .ToListAsync(ct);
        return await LinkViewsAsync(partnerId, rows, ct);
    }

    public async Task<AffiliateLinkDto> CreateLinkAsync(
        Guid partnerId, AffiliateLinkCreateInput input, AffiliateAuditContext audit, CancellationToken ct)
    {
        AffiliatePartner partner = await RequirePartnerAsync(partnerId, ct, track: false);
        if (partner.ArchivedAt is not null) throw new AffiliateRefusal(409, "PARTNER_ARCHIVED");

        bool generated = string.IsNullOrWhiteSpace(input.Code);
        string campaign = CampaignSlug(partner.DisplayName);
        string placement = string.IsNullOrWhiteSpace(input.Placement) ? partner.DisplayName : input.Placement;
        string destination = string.IsNullOrWhiteSpace(input.DestinationPath) ? TrackedLinkRules.FallbackPath : input.DestinationPath;
        string persona = string.IsNullOrWhiteSpace(input.Persona) ? AcquisitionVocabulary.OtherPersona : input.Persona;

        for (int attempt = 0; ; attempt++)
        {
            string code = generated ? GenerateCode() : input.Code!;
            await using IDbContextTransaction? unit = await BeginUnitOfWorkAsync(ct);
            try
            {
                MarketingLink link = await links.CreateAsync(
                    new TrackedLinkInput(code, PartnerChannel, ReferralMedium, campaign, placement, destination, persona, null, null),
                    audit.ActorUserId,
                    ct,
                    partnerId);
                db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.link.create", new { partnerId, linkId = link.Id, code = link.Code }, Now));
                await db.SaveChangesAsync(ct);
                if (unit is not null) await unit.CommitAsync(ct);
                return (await LinkViewsAsync(partnerId, [link], ct))[0];
            }
            catch (TrackedLinkRefusal refusal) when (generated && refusal.Code == "link_code_taken" && attempt < 4)
            {
            }
            catch (TrackedLinkRefusal refusal)
            {
                throw FromLinkRefusal(refusal);
            }
        }
    }

    public async Task<AffiliateLinkDto> PatchLinkAsync(
        Guid partnerId, Guid linkId, JsonElement body, AffiliateAuditContext audit, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        if (body.ValueKind != JsonValueKind.Object) throw new AffiliateRefusal(400, "invalid_body");
        foreach (JsonProperty property in body.EnumerateObject())
        {
            if (property.Name is not ("archived" or "placement" or "destinationPath"))
                throw new AffiliateRefusal(400, "field_not_editable", property.Name);
        }

        DateTime? archivedBefore = await db.MarketingLinks.AsNoTracking()
            .Where(l => l.Id == linkId && l.AffiliatePartnerId == partnerId)
            .Select(l => l.ArchivedAt)
            .FirstOrDefaultAsync(ct);
        bool owned = await db.MarketingLinks.AsNoTracking().AnyAsync(l => l.Id == linkId && l.AffiliatePartnerId == partnerId, ct);
        if (!owned) throw new AffiliateRefusal(404, "LINK_NOT_FOUND");
        await using IDbContextTransaction? unit = await BeginUnitOfWorkAsync(ct);
        try
        {
            TrackedLinkWithClicks? row = await links.PatchAsync(linkId, body, ct);
            if (row is null) throw new AffiliateRefusal(404, "LINK_NOT_FOUND");
            await RecordLinkArchiveChangeAsync(partnerId, linkId, archivedBefore, row.Link.ArchivedAt, ct);
            db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.link.update", new { partnerId, linkId }, Now));
            await db.SaveChangesAsync(ct);
            if (unit is not null) await unit.CommitAsync(ct);
            return (await LinkViewsAsync(partnerId, [row.Link], ct))[0];
        }
        catch (TrackedLinkRefusal refusal)
        {
            throw FromLinkRefusal(refusal);
        }
    }

    public async Task<IReadOnlyList<AffiliatePeriodDto>> ListPeriodsAsync(Guid partnerId, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        PeriodBook book = await BuildBookAsync(partnerId, ct);
        return [.. book.Periods.Select(p => p.View).Reverse()];
    }

    public async Task<AffiliateEntryPage> ListEntriesAsync(Guid partnerId, DateOnly start, string? cursor, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        PeriodBook book = await BuildBookAsync(partnerId, ct);
        PayoutPeriod period = RequirePeriod(book, start).Period;
        int skip = ParseCursor(cursor);
        DateTime from = period.Start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        DateTime to = period.End.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        List<AffiliateCommissionEntry> rows = await db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.PartnerId == partnerId && e.CountedAt >= from && e.CountedAt < to)
            .OrderBy(e => e.CountedAt).ThenBy(e => e.Id)
            .Skip(skip).Take(EntriesPageSize + 1)
            .ToListAsync(ct);
        bool more = rows.Count > EntriesPageSize;
        if (more) rows.RemoveAt(rows.Count - 1);
        HashSet<Guid> referralIds = rows.Select(e => e.ReferralId).ToHashSet();
        Dictionary<Guid, int> ordinals = await db.AffiliateReferrals.AsNoTracking()
            .Where(r => referralIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Ordinal, ct);
        return new AffiliateEntryPage(
            [.. rows.Select(e => new AffiliateEntryDto(
                e.Id,
                ordinals.TryGetValue(e.ReferralId, out int ordinal) ? $"Customer {ordinal}" : "Customer",
                e.Kind, e.State, e.HoldReason, e.Provider, e.SourceKind, e.CurrencyCode,
                e.BaseMinor, e.CommissionBps, e.AmountMinor, e.OccurredAt, e.CountedAt))],
            more ? (skip + EntriesPageSize).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public async Task<AffiliatePayoutDto> RecordPayoutAsync(
        Guid partnerId, DateOnly start, AffiliatePayoutInput input, AffiliateAuditContext audit, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        string currency = input.CurrencyCode?.Trim() ?? string.Empty;
        if (!CurrencyShape().IsMatch(currency)) throw new AffiliateRefusal(400, "CURRENCY_INVALID");
        if (input.AmountMinor is not >= 0) throw new AffiliateRefusal(400, "AMOUNT_INVALID");
        string reference = input.Reference?.Trim() ?? string.Empty;
        if (reference.Length is 0 or > ReferenceMaxLength || reference.Any(char.IsControl))
            throw new AffiliateRefusal(400, "REFERENCE_INVALID");
        if (input.PaidAt is not { } paidAt) throw new AffiliateRefusal(400, "PAID_AT_INVALID");
        if (string.IsNullOrWhiteSpace(input.TotalDigest)) throw new AffiliateRefusal(400, "TOTAL_DIGEST_REQUIRED");

        await using AffiliatePartnerScope scope = await AffiliatePartnerScope.BeginAsync(db, partnerId, ct);
        PeriodBook book = await BuildBookAsync(partnerId, ct);
        BookPeriod bookPeriod = RequirePeriod(book, start);
        if (Today < bookPeriod.Period.End) throw new AffiliateRefusal(400, "PERIOD_NOT_ENDED");
        AffiliatePeriodCurrencyDto? line = bookPeriod.View.Currencies.FirstOrDefault(c => c.CurrencyCode == currency);
        if (line is null) throw new AffiliateRefusal(400, "NOTHING_TO_PAY");
        if (line.Payout is not null) throw new AffiliateRefusal(409, "ALREADY_PAID");
        if (line.PayableMinor != input.AmountMinor
            || !string.Equals(line.TotalDigest, input.TotalDigest.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new AffiliateRefusal(409, "STALE_TOTAL");

        DateTime now = Now;
        AffiliatePayout payout = new()
        {
            Id = Guid.NewGuid(),
            PartnerId = partnerId,
            PeriodStart = bookPeriod.Period.Start,
            PeriodEnd = bookPeriod.Period.End,
            CurrencyCode = currency,
            AmountMinor = line.PayableMinor,
            Reference = reference,
            PaidAt = paidAt,
            RecordedByUserId = audit.ActorUserId,
            CreatedAt = now,
        };
        db.AffiliatePayouts.Add(payout);
        db.AdminAuditEvents.Add(AffiliateAudit.Event(
            audit, "affiliate.payout.record",
            new { partnerId, periodStart = start.ToString("yyyy-MM-dd"), currency, amountMinor = payout.AmountMinor }, now));
        try
        {
            await db.SaveChangesAsync(ct);
            await scope.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ProjectOrganizationRules.IsUniqueViolation(ex))
        {
            throw new AffiliateRefusal(409, "ALREADY_PAID");
        }

        return new AffiliatePayoutDto(currency, payout.AmountMinor, reference, paidAt, now);
    }

    public async Task<AffiliateEntryDto> ResolveEntryAsync(
        Guid partnerId, Guid entryId, long? netMinor, AffiliateAuditContext audit, CancellationToken ct)
    {
        await RequirePartnerAsync(partnerId, ct, track: false);
        if (netMinor is not > 0) throw new AffiliateRefusal(400, "NET_INVALID");
        await using AffiliatePartnerScope scope = await AffiliatePartnerScope.BeginAsync(db, partnerId, ct);
        AffiliateResolveResult outcome = await ledger.ResolveHeldAsync(partnerId, entryId, netMinor.Value, ct);
        switch (outcome.Outcome)
        {
            case AffiliateResolveOutcome.NotFound:
                throw new AffiliateRefusal(404, "ENTRY_NOT_FOUND");
            case AffiliateResolveOutcome.NotHeld:
                throw new AffiliateRefusal(409, "ENTRY_NOT_HELD");
            case AffiliateResolveOutcome.InvalidNet:
                throw new AffiliateRefusal(400, "NET_INVALID");
        }

        db.AdminAuditEvents.Add(AffiliateAudit.Event(audit, "affiliate.entry.resolve", new { partnerId, entryId, netMinor }, Now));
        await db.SaveChangesAsync(ct);
        await scope.CommitAsync(ct);
        AffiliateCommissionEntry entry = await db.AffiliateCommissionEntries.AsNoTracking().FirstAsync(e => e.Id == entryId, ct);
        string label = await db.AffiliateReferrals.AsNoTracking()
            .Where(r => r.Id == entry.ReferralId).Select(r => "Customer " + r.Ordinal).FirstOrDefaultAsync(ct) ?? "Customer";
        return new AffiliateEntryDto(
            entry.Id, label, entry.Kind, entry.State, entry.HoldReason, entry.Provider, entry.SourceKind,
            entry.CurrencyCode, entry.BaseMinor, entry.CommissionBps, entry.AmountMinor, entry.OccurredAt, entry.CountedAt);
    }

    public static string TotalDigest(IEnumerable<Guid> entryIds, long totalMinor)
    {
        string ids = string.Join(',', entryIds.Select(i => i.ToString("D")).OrderBy(i => i, StringComparer.Ordinal));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(ids + "|" + totalMinor.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string CampaignSlug(string displayName)
    {
        StringBuilder slug = new();
        foreach (char c in displayName.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }

        string text = slug.ToString().Trim('-');
        if (text.Length > AcquisitionVocabulary.UtmValueMaxLength) text = text[..AcquisitionVocabulary.UtmValueMaxLength].Trim('-');
        return text.Length == 0 ? "partner" : text;
    }

    private static string GenerateCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private static AffiliateRefusal FromLinkRefusal(TrackedLinkRefusal refusal)
        => new(refusal.Code == "link_code_taken" ? 409 : 400, refusal.Code, refusal.Field);

    private static int ParseCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor)) return 0;
        if (!int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int skip))
            throw new AffiliateRefusal(400, "CURSOR_INVALID");
        return skip;
    }

    private static string RequireKind(string? kind)
    {
        string value = kind?.Trim() ?? string.Empty;
        if (!AffiliateVocabulary.PartnerKinds.Contains(value)) throw new AffiliateRefusal(400, "KIND_INVALID");
        return value;
    }

    private static string RequireDisplayName(string? displayName)
    {
        string value = displayName?.Trim() ?? string.Empty;
        if (value.Length is 0 or > DisplayNameMaxLength || value.Any(char.IsControl))
            throw new AffiliateRefusal(400, "DISPLAY_NAME_INVALID");
        return value;
    }

    private static AffiliatePartnerTerms BuildTerms(Guid partnerId, AffiliateTermsInput input, DateOnly effectiveFrom, DateTime now, Guid actor)
    {
        if (input.CommissionBps is not (>= 0 and <= 10000)) throw new AffiliateRefusal(400, "COMMISSION_BPS_INVALID");
        if (input.MonthsPerPeriod is not { } months || !AffiliateVocabulary.MonthsPerPeriodValues.Contains(months))
            throw new AffiliateRefusal(400, "MONTHS_PER_PERIOD_INVALID");
        if (input.AnchorDate is not { Day: >= 1 and <= 28 } anchor) throw new AffiliateRefusal(400, "ANCHOR_DATE_INVALID");
        if (input.PayoutDelayDays is not (>= 0 and <= 90)) throw new AffiliateRefusal(400, "PAYOUT_DELAY_INVALID");
        string mode = input.EarnMode?.Trim() ?? string.Empty;
        if (!AffiliateVocabulary.EarnModes.Contains(mode)) throw new AffiliateRefusal(400, "EARN_MODE_INVALID");
        if (mode == AffiliateVocabulary.EarnFirstPayment && input.RecurringMonths is not null)
            throw new AffiliateRefusal(400, "RECURRING_MONTHS_INVALID");
        if (mode == AffiliateVocabulary.EarnRecurring && input.RecurringMonths is not (null or (>= 1 and <= 120)))
            throw new AffiliateRefusal(400, "RECURRING_MONTHS_INVALID");
        if (input.AttributionWindowDays is not (>= 1 and <= 90)) throw new AffiliateRefusal(400, "ATTRIBUTION_WINDOW_INVALID");

        return new AffiliatePartnerTerms
        {
            Id = Guid.NewGuid(),
            PartnerId = partnerId,
            EffectiveFrom = effectiveFrom,
            CommissionBps = input.CommissionBps.Value,
            MonthsPerPeriod = months,
            AnchorDate = anchor,
            PayoutDelayDays = input.PayoutDelayDays.Value,
            EarnMode = mode,
            RecurringMonths = input.RecurringMonths,
            AttributionWindowDays = input.AttributionWindowDays.Value,
            CreatedAt = now,
            CreatedByUserId = actor,
        };
    }

    private static AffiliateTermsDto TermsView(AffiliatePartnerTerms t) => new(
        t.Id, t.EffectiveFrom, t.CommissionBps, t.MonthsPerPeriod, t.AnchorDate, t.PayoutDelayDays,
        t.EarnMode, t.RecurringMonths, t.AttributionWindowDays, t.CreatedAt);

    private async Task<AffiliatePartner> RequirePartnerAsync(Guid id, CancellationToken ct, bool track)
    {
        IQueryable<AffiliatePartner> query = track ? db.AffiliatePartners : db.AffiliatePartners.AsNoTracking();
        return await query.FirstOrDefaultAsync(p => p.Id == id, ct)
            ?? throw new AffiliateRefusal(404, "PARTNER_NOT_FOUND");
    }

    private async Task<AffiliatePartnerDto> ViewAsync(AffiliatePartner partner, CancellationToken ct)
    {
        List<AffiliatePartnerTerms> terms = await db.AffiliatePartnerTerms.AsNoTracking()
            .Where(t => t.PartnerId == partner.Id).ToListAsync(ct);
        DateOnly today = Today;
        AffiliatePartnerTerms? current = terms.Where(t => t.EffectiveFrom <= today).OrderByDescending(t => t.EffectiveFrom).FirstOrDefault()
            ?? terms.OrderBy(t => t.EffectiveFrom).FirstOrDefault();
        string? organizationName = await db.Organizations.AsNoTracking()
            .Where(o => o.Id == partner.OrganizationId).Select(o => o.Name).FirstOrDefaultAsync(ct);
        int linkCount = await db.MarketingLinks.AsNoTracking().CountAsync(l => l.AffiliatePartnerId == partner.Id, ct);
        int referrals = await db.AffiliateReferrals.AsNoTracking().CountAsync(r => r.PartnerId == partner.Id, ct);
        List<AffiliateMoneyDto> owed = [];
        if (terms.Count > 0)
        {
            PeriodBook book = await BuildBookAsync(partner.Id, ct);
            owed =
            [
                .. book.Periods
                    .Where(p => p.View.State != OpenState)
                    .SelectMany(p => p.View.Currencies)
                    .Where(c => c.Payout is null && c.PayableMinor > 0)
                    .GroupBy(c => c.CurrencyCode)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new AffiliateMoneyDto(g.Key, g.Sum(c => c.PayableMinor))),
            ];
        }

        return new AffiliatePartnerDto(
            partner.Id, partner.OrganizationId, organizationName, partner.Kind, partner.DisplayName,
            partner.ArchivedAt is null ? "active" : "archived", partner.CreatedAt, partner.ArchivedAt,
            current is null ? null : TermsView(current), linkCount, referrals, owed,
            await IsWorkspaceRemovedAsync(partner.OrganizationId, ct));
    }

    private async Task<IReadOnlyList<AffiliateLinkDto>> LinkViewsAsync(Guid partnerId, IReadOnlyList<MarketingLink> rows, CancellationToken ct)
    {
        HashSet<Guid> linkIds = rows.Select(l => l.Id).ToHashSet();
        Dictionary<Guid, long> clicks = await db.MarketingLinkDailyStats.AsNoTracking()
            .Where(s => linkIds.Contains(s.LinkId))
            .GroupBy(s => s.LinkId)
            .Select(g => new { LinkId = g.Key, Clicks = g.Sum(s => (long)s.Clicks) })
            .ToDictionaryAsync(x => x.LinkId, x => x.Clicks, ct);
        List<AffiliateReferral> referrals = await db.AffiliateReferrals.AsNoTracking()
            .Where(r => r.PartnerId == partnerId && linkIds.Contains(r.LinkId)).ToListAsync(ct);
        HashSet<Guid> paying = (await db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.PartnerId == partnerId && e.Kind == AffiliateVocabulary.EntryCommission && e.State == AffiliateVocabulary.StateCounted)
            .Select(e => e.ReferralId).Distinct().ToListAsync(ct)).ToHashSet();
        return
        [
            .. rows.Select(l => new AffiliateLinkDto(
                l.Id, l.Code, l.Placement, l.DestinationPath, l.Persona, l.CreatedAt, l.ArchivedAt,
                TrackedLinkRules.ShortPath(l.Code), TrackedLinkRules.LongPath(l),
                clicks.GetValueOrDefault(l.Id),
                referrals.Count(r => r.LinkId == l.Id),
                referrals.Count(r => r.LinkId == l.Id && paying.Contains(r.Id)))),
        ];
    }

    private static BookPeriod RequirePeriod(PeriodBook book, DateOnly start)
        => book.Periods.FirstOrDefault(p => p.Period.Start == start)
            ?? throw new AffiliateRefusal(404, "PERIOD_NOT_FOUND");

    private async Task<PeriodBook> BuildBookAsync(Guid partnerId, CancellationToken ct)
    {
        List<PayoutTerms> terms = (await db.AffiliatePartnerTerms.AsNoTracking()
                .Where(t => t.PartnerId == partnerId).ToListAsync(ct))
            .Select(t => new PayoutTerms(t.EffectiveFrom, t.MonthsPerPeriod, t.AnchorDate, t.PayoutDelayDays))
            .ToList();
        var entries = (await db.AffiliateCommissionEntries.AsNoTracking()
                .Where(e => e.PartnerId == partnerId && e.State == AffiliateVocabulary.StateCounted)
                .Select(e => new { e.Id, e.CurrencyCode, e.AmountMinor, e.CountedAt })
                .ToListAsync(ct))
            .Select(e => (e.Id, e.CurrencyCode, e.AmountMinor, Day: DateOnly.FromDateTime(e.CountedAt)))
            .ToList();
        List<AffiliatePayout> payouts = await db.AffiliatePayouts.AsNoTracking().Where(p => p.PartnerId == partnerId).ToListAsync(ct);

        DateOnly today = Today;
        DateOnly earliest = terms.Min(t => t.EffectiveFrom);
        if (entries.Count > 0 && entries.Min(e => e.Day) < earliest) earliest = entries.Min(e => e.Day);
        if (payouts.Count > 0 && payouts.Min(p => p.PeriodStart) < earliest) earliest = payouts.Min(p => p.PeriodStart);
        if (earliest > today) earliest = today;

        List<PayoutPeriod> periods = [];
        PayoutPeriod cursor = PayoutPeriodCalendar.PeriodContaining(terms, earliest);
        while (periods.Count < MaxPeriods)
        {
            periods.Add(cursor);
            if (cursor.Contains(today) || cursor.Start > today) break;
            cursor = PayoutPeriodCalendar.NextPeriod(terms, cursor);
        }

        List<string> currencies = entries.Select(e => e.CurrencyCode).Concat(payouts.Select(p => p.CurrencyCode))
            .Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();
        Dictionary<string, long> carry = currencies.ToDictionary(c => c, _ => 0L, StringComparer.Ordinal);
        List<BookPeriod> result = [];
        foreach (PayoutPeriod period in periods)
        {
            List<AffiliatePeriodCurrencyDto> lines = [];
            foreach (string currency in currencies)
            {
                var inPeriod = entries.Where(e => e.CurrencyCode == currency && period.Contains(e.Day)).ToList();
                long total = inPeriod.Sum(e => e.AmountMinor);
                long carryIn = carry[currency];
                PayoutSettlement settlement = PayoutPeriodCalendar.Settle(total, carryIn);
                carry[currency] = settlement.CarryOutMinor;
                AffiliatePayout? payout = payouts.FirstOrDefault(p => p.PartnerId == partnerId && p.CurrencyCode == currency && p.PeriodStart == period.Start);
                if (inPeriod.Count == 0 && carryIn == 0 && payout is null) continue;
                lines.Add(new AffiliatePeriodCurrencyDto(
                    currency, total, carryIn, settlement.PayableMinor, settlement.CarryOutMinor, inPeriod.Count,
                    TotalDigest(inPeriod.Select(e => e.Id), settlement.PayableMinor),
                    payout is null ? null : new AffiliatePayoutDto(currency, payout.AmountMinor, payout.Reference, payout.PaidAt, payout.CreatedAt)));
            }

            PayoutPeriodState state = PayoutPeriodCalendar.StateOf(
                period,
                today,
                [.. lines.Where(l => l.PayableMinor > 0).Select(l => l.CurrencyCode)],
                [.. lines.Where(l => l.Payout is not null).Select(l => l.CurrencyCode)]);
            result.Add(new BookPeriod(
                period,
                new AffiliatePeriodDto(period.Start, period.End, state.ToString().ToLowerInvariant(), PayoutPeriodCalendar.DueDate(terms, period), lines)));
        }

        return new PeriodBook(result);
    }

    private sealed record BookPeriod(PayoutPeriod Period, AffiliatePeriodDto View);

    private sealed record PeriodBook(IReadOnlyList<BookPeriod> Periods);
}
