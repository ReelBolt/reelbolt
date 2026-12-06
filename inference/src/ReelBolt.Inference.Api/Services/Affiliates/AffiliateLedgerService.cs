using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models.Affiliates;

namespace ReelBolt.Inference.Api.Services.Affiliates;

public enum AffiliateResolveOutcome
{
    Resolved,
    NotFound,
    NotHeld,
    InvalidNet,
}

/// <summary>The outcome of resolving a held entry; <see cref="Entry"/> is set only when it was <see cref="AffiliateResolveOutcome.Resolved"/>.</summary>
public sealed record AffiliateResolveResult(AffiliateResolveOutcome Outcome, AffiliateCommissionEntry? Entry = null);

/// <summary>What one ledger pass wrote.</summary>
public sealed record AffiliateLedgerPassResult(int Commissions, int Held, int Clawbacks)
{
    public int Total => Commissions + Held + Clawbacks;
}

/// <summary>
/// The ledger of docs/design/affiliate-partners.md section 4. A pass reads <c>billing_payments</c> and <c>billing_refunds</c>
/// (append-only) and writes the entries that are missing; the unique source key makes every pass idempotent and the billing hot
/// path is not touched. A payment without a tax figure becomes a held entry that an admin resolves with the net amount.
/// </summary>
public sealed class AffiliateLedgerService(InferenceApiDbContext db, IOptionsMonitor<AffiliatesOptions> options, TimeProvider clock)
{
    private const string LeaseKey = "affiliate-ledger-sweep";
    private const int PageSize = 500;

    /// <summary>One pass. Flag off, or another replica holding the lease: nothing is read or written.</summary>
    public async Task<AffiliateLedgerPassResult> SweepOnceAsync(CancellationToken ct)
    {
        AffiliateLedgerPassResult none = new(0, 0, 0);
        if (!options.CurrentValue.Enabled)
        {
            return none;
        }

        try
        {
            await using var transaction = await AffiliateSweepLease.TryAcquireAsync(db, LeaseKey, ct);
            DateTime now = clock.GetUtcNow().UtcDateTime;
            if (transaction is not null)
            {
                List<Guid> partnerIds = await db.AffiliatePartners.AsNoTracking().Select(p => p.Id).OrderBy(id => id).ToListAsync(ct);
                foreach (Guid partnerId in partnerIds)
                {
                    await AffiliatePartnerScope.LockAsync(db, partnerId, ct);
                }
            }

            Calendar calendar = await Calendar.LoadAsync(db, ct);
            (int commissions, int held) = await SweepPaymentsAsync(calendar, now, ct);
            int clawbacks = await SweepRefundsAsync(calendar, now, ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }

            return new AffiliateLedgerPassResult(commissions, held, clawbacks);
        }
        catch (AffiliateLeaseHeldException)
        {
            return none;
        }
    }

    /// <summary>
    /// Gives a held entry its net amount: the commission is the entry's snapshotted percentage of <paramref name="netMinor"/>,
    /// the entry becomes counted and joins the period of its payment (or the current one when that period was already paid).
    /// </summary>
    public async Task<AffiliateResolveResult> ResolveHeldAsync(Guid partnerId, Guid entryId, long netMinor, CancellationToken ct)
    {
        if (netMinor < 0)
        {
            return new AffiliateResolveResult(AffiliateResolveOutcome.InvalidNet);
        }

        await using AffiliatePartnerScope scope = await AffiliatePartnerScope.BeginAsync(db, partnerId, ct);
        AffiliateCommissionEntry? entry = await db.AffiliateCommissionEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == entryId && e.PartnerId == partnerId, ct);
        if (entry is null)
        {
            return new AffiliateResolveResult(AffiliateResolveOutcome.NotFound);
        }

        if (entry.State != AffiliateVocabulary.StateHeld)
        {
            return new AffiliateResolveResult(AffiliateResolveOutcome.NotHeld);
        }

        long? paymentAmount = await db.BillingPayments.AsNoTracking()
            .Where(p => p.Provider == entry.Provider && p.ProviderTransactionId == entry.SourceRef)
            .Select(p => (long?)p.AmountMinor)
            .FirstOrDefaultAsync(ct);
        if (paymentAmount.HasValue && netMinor > paymentAmount.Value)
        {
            return new AffiliateResolveResult(AffiliateResolveOutcome.InvalidNet);
        }

        long amount = AffiliateCommissionMath.Commission(netMinor, entry.CommissionBps);
        Calendar calendar = await Calendar.LoadAsync(db, ct);
        DateTime countedAt = calendar.CountedAt(entry.PartnerId, entry.CurrencyCode, entry.OccurredAt, clock.GetUtcNow().UtcDateTime);
        int updated = await db.AffiliateCommissionEntries
            .Where(e => e.Id == entryId && e.PartnerId == partnerId && e.State == AffiliateVocabulary.StateHeld)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.State, AffiliateVocabulary.StateCounted)
                .SetProperty(e => e.HoldReason, (string?)null)
                .SetProperty(e => e.BaseMinor, netMinor)
                .SetProperty(e => e.AmountMinor, amount)
                .SetProperty(e => e.CountedAt, countedAt), ct);
        if (updated == 0)
        {
            return new AffiliateResolveResult(AffiliateResolveOutcome.NotHeld);
        }

        AffiliateCommissionEntry resolved = await db.AffiliateCommissionEntries.AsNoTracking().SingleAsync(e => e.Id == entryId, ct);
        await scope.CommitAsync(ct);
        return new AffiliateResolveResult(AffiliateResolveOutcome.Resolved, resolved);
    }

    private async Task<(int Commissions, int Held)> SweepPaymentsAsync(Calendar calendar, DateTime now, CancellationToken ct)
    {
        int commissions = 0;
        int held = 0;
        DateTime lastAt = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        Guid lastId = Guid.Empty;
        while (true)
        {
            List<PaymentCandidate> page = await db.Database.SqlQuery<PaymentCandidate>($"""
                SELECT x.id AS "Id", x.provider AS "Provider", x.provider_transaction_id AS "TransactionId",
                       x.amount_minor AS "AmountMinor", x.tax_minor AS "TaxMinor", x.currency_code AS "CurrencyCode",
                       x.occurred_at AS "OccurredAt", x.referral_id AS "ReferralId", x.partner_id AS "PartnerId",
                       x.org_rank AS "OrganizationRank", x.first_at AS "ReferralFirstAt"
                FROM (
                    SELECT bp.id, bp.provider, bp.provider_transaction_id, bp.amount_minor, bp.tax_minor, bp.currency_code,
                           bp.occurred_at, r.id AS referral_id, r.partner_id,
                           ROW_NUMBER() OVER (PARTITION BY bp.organization_id ORDER BY bp.occurred_at, bp.id) AS org_rank,
                           MIN(bp.occurred_at) OVER (PARTITION BY r.id) AS first_at
                    FROM billing_payments bp
                    JOIN organizations o ON o.id = bp.organization_id
                    JOIN affiliate_referrals r ON r.user_id = o.created_by_user_id
                    WHERE bp.currency_code IS NOT NULL
                      AND bp.amount_minor > 0
                      AND (bp.tax_minor IS NULL OR bp.amount_minor - bp.tax_minor > 0)
                      AND NOT EXISTS (
                          SELECT 1
                          FROM organization_memberships pm
                          JOIN affiliate_partners pp ON pp.organization_id = pm.organization_id
                          WHERE pp.id = r.partner_id AND pm.user_id = r.user_id AND pm.created_at <= bp.occurred_at)
                ) x
                WHERE (x.occurred_at, x.id) > ({lastAt}, {lastId})
                  AND NOT EXISTS (
                      SELECT 1 FROM affiliate_commission_entries e
                      WHERE e.source_kind = 'payment' AND e.provider = x.provider AND e.source_ref = x.provider_transaction_id)
                ORDER BY x.occurred_at, x.id
                LIMIT {PageSize}
                """).ToListAsync(ct);
            if (page.Count == 0)
            {
                return (commissions, held);
            }

            foreach (PaymentCandidate payment in page)
            {
                switch (await WritePaymentEntryAsync(calendar, payment, now, ct))
                {
                    case AffiliateVocabulary.StateCounted:
                        commissions++;
                        break;
                    case AffiliateVocabulary.StateHeld:
                        held++;
                        break;
                }
            }

            PaymentCandidate last = page[^1];
            lastAt = DateTime.SpecifyKind(last.OccurredAt, DateTimeKind.Utc);
            lastId = last.Id;
        }
    }

    private async Task<string?> WritePaymentEntryAsync(Calendar calendar, PaymentCandidate payment, DateTime now, CancellationToken ct)
    {
        string currency = payment.CurrencyCode.Trim().ToUpperInvariant();
        DateTime occurredAt = DateTime.SpecifyKind(payment.OccurredAt, DateTimeKind.Utc);
        AffiliatePartnerTerms? terms = calendar.TermsAt(payment.PartnerId, occurredAt);
        if (currency.Length != 3 || terms is null || calendar.IsArchivedAt(payment.PartnerId, occurredAt) || terms.CommissionBps <= 0)
        {
            return null;
        }

        bool earns = terms.EarnMode == AffiliateVocabulary.EarnFirstPayment
            ? payment.OrganizationRank == 1
            : AffiliateCommissionMath.WithinRecurringWindow(
                DateTime.SpecifyKind(payment.ReferralFirstAt, DateTimeKind.Utc), occurredAt, terms.RecurringMonths);
        if (!earns)
        {
            return null;
        }

        bool isHeld = payment.TaxMinor is null;
        long net = isHeld ? 0 : AffiliateCommissionMath.NetMinor(payment.AmountMinor, payment.TaxMinor!.Value);
        long amount = isHeld ? 0 : AffiliateCommissionMath.Commission(net, terms.CommissionBps);
        string state = isHeld ? AffiliateVocabulary.StateHeld : AffiliateVocabulary.StateCounted;
        string? holdReason = isHeld ? AffiliateVocabulary.HoldTaxUnknown : null;
        DateTime countedAt = calendar.CountedAt(payment.PartnerId, currency, occurredAt, now);
        int inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO affiliate_commission_entries
                (id, partner_id, referral_id, kind, state, hold_reason, provider, source_kind, source_ref,
                 payment_provider_transaction_id, currency_code, base_minor, commission_bps, amount_minor,
                 occurred_at, counted_at, created_at)
            VALUES
                ({Guid.NewGuid()}, {payment.PartnerId}, {payment.ReferralId}, {AffiliateVocabulary.EntryCommission}, {state}, {holdReason},
                 {payment.Provider}, {AffiliateVocabulary.SourcePayment}, {payment.TransactionId},
                 {payment.TransactionId}, {currency}, {net}, {terms.CommissionBps}, {amount},
                 {occurredAt}, {countedAt}, {now})
            ON CONFLICT (source_kind, provider, source_ref) DO NOTHING
            """, ct);
        return inserted == 0 ? null : state;
    }

    private async Task<int> SweepRefundsAsync(Calendar calendar, DateTime now, CancellationToken ct)
    {
        int written = 0;
        DateTime lastAt = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        Guid lastId = Guid.Empty;
        while (true)
        {
            List<RefundCandidate> page = await db.Database.SqlQuery<RefundCandidate>($"""
                SELECT br.id AS "Id", br.provider AS "Provider", br.provider_adjustment_id AS "AdjustmentId",
                       br.provider_transaction_id AS "TransactionId", br.amount_minor AS "AmountMinor", br.tax_minor AS "TaxMinor",
                       br.occurred_at AS "OccurredAt", e.referral_id AS "ReferralId", e.partner_id AS "PartnerId",
                       e.commission_bps AS "CommissionBps", e.amount_minor AS "EntryAmountMinor", e.base_minor AS "EntryBaseMinor",
                       e.currency_code AS "CurrencyCode", bp.amount_minor AS "PaymentAmountMinor"
                FROM billing_refunds br
                JOIN affiliate_commission_entries e
                  ON e.source_kind = 'payment' AND e.kind = 'commission' AND e.state = 'counted'
                 AND e.provider = br.provider AND e.source_ref = br.provider_transaction_id
                LEFT JOIN billing_payments bp
                  ON bp.provider = br.provider AND bp.provider_transaction_id = br.provider_transaction_id
                WHERE (br.occurred_at, br.id) > ({lastAt}, {lastId})
                  AND NOT EXISTS (
                      SELECT 1 FROM affiliate_commission_entries c
                      WHERE c.source_kind = 'refund' AND c.provider = br.provider AND c.source_ref = br.provider_adjustment_id)
                ORDER BY br.occurred_at, br.id
                LIMIT {PageSize}
                """).ToListAsync(ct);
            if (page.Count == 0)
            {
                return written;
            }

            foreach (RefundCandidate refund in page)
            {
                written += await WriteClawbackAsync(calendar, refund, now, ct);
            }

            RefundCandidate last = page[^1];
            lastAt = DateTime.SpecifyKind(last.OccurredAt, DateTimeKind.Utc);
            lastId = last.Id;
        }
    }

    private async Task<int> WriteClawbackAsync(Calendar calendar, RefundCandidate refund, DateTime now, CancellationToken ct)
    {
        long refundNet = AffiliateCommissionMath.RefundNetMinor(
            refund.AmountMinor, refund.TaxMinor, refund.EntryBaseMinor, refund.PaymentAmountMinor ?? 0);
        long alreadyClawedBack = await db.AffiliateCommissionEntries.AsNoTracking()
            .Where(e => e.Kind == AffiliateVocabulary.EntryClawback
                && e.Provider == refund.Provider
                && e.PaymentProviderTransactionId == refund.TransactionId)
            .SumAsync(e => (long?)e.AmountMinor, ct) ?? 0;
        long amount = AffiliateCommissionMath.Clawback(refundNet, refund.CommissionBps, refund.EntryAmountMinor, alreadyClawedBack);
        if (amount == 0)
        {
            return 0;
        }

        DateTime occurredAt = DateTime.SpecifyKind(refund.OccurredAt, DateTimeKind.Utc);
        DateTime countedAt = calendar.CountedAt(refund.PartnerId, refund.CurrencyCode, occurredAt, now);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO affiliate_commission_entries
                (id, partner_id, referral_id, kind, state, hold_reason, provider, source_kind, source_ref,
                 payment_provider_transaction_id, currency_code, base_minor, commission_bps, amount_minor,
                 occurred_at, counted_at, created_at)
            VALUES
                ({Guid.NewGuid()}, {refund.PartnerId}, {refund.ReferralId}, {AffiliateVocabulary.EntryClawback}, {AffiliateVocabulary.StateCounted}, NULL,
                 {refund.Provider}, {AffiliateVocabulary.SourceRefund}, {refund.AdjustmentId},
                 {refund.TransactionId}, {refund.CurrencyCode}, {-refundNet}, {refund.CommissionBps}, {amount},
                 {occurredAt}, {countedAt}, {now})
            ON CONFLICT (source_kind, provider, source_ref) DO NOTHING
            """, ct);
    }

    internal sealed class PaymentCandidate
    {
        public Guid Id { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string TransactionId { get; set; } = string.Empty;
        public long AmountMinor { get; set; }
        public long? TaxMinor { get; set; }
        public string CurrencyCode { get; set; } = string.Empty;
        public DateTime OccurredAt { get; set; }
        public Guid ReferralId { get; set; }
        public Guid PartnerId { get; set; }
        public long OrganizationRank { get; set; }
        public DateTime ReferralFirstAt { get; set; }
    }

    internal sealed class RefundCandidate
    {
        public Guid Id { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string AdjustmentId { get; set; } = string.Empty;
        public string TransactionId { get; set; } = string.Empty;
        public long AmountMinor { get; set; }
        public long? TaxMinor { get; set; }
        public DateTime OccurredAt { get; set; }
        public Guid ReferralId { get; set; }
        public Guid PartnerId { get; set; }
        public int CommissionBps { get; set; }
        public long EntryAmountMinor { get; set; }
        public long EntryBaseMinor { get; set; }
        public string CurrencyCode { get; set; } = string.Empty;
        public long? PaymentAmountMinor { get; set; }
    }

    private sealed class Calendar
    {
        private readonly Dictionary<Guid, List<AffiliatePartnerTerms>> _terms;
        private readonly Dictionary<Guid, DateTime?> _archived;
        private readonly Dictionary<Guid, List<AffiliateArchivePeriod>> _archivePeriods;
        private readonly Dictionary<(Guid Partner, string Currency), HashSet<DateOnly>> _paid;

        private Calendar(
            Dictionary<Guid, List<AffiliatePartnerTerms>> terms,
            Dictionary<Guid, DateTime?> archived,
            Dictionary<Guid, List<AffiliateArchivePeriod>> archivePeriods,
            Dictionary<(Guid, string), HashSet<DateOnly>> paid)
        {
            _terms = terms;
            _archived = archived;
            _archivePeriods = archivePeriods;
            _paid = paid;
        }

        public static async Task<Calendar> LoadAsync(InferenceApiDbContext db, CancellationToken ct)
        {
            List<AffiliatePartnerTerms> terms = await db.AffiliatePartnerTerms.AsNoTracking().ToListAsync(ct);
            var archived = await db.AffiliatePartners.AsNoTracking()
                .Select(p => new { p.Id, p.ArchivedAt })
                .ToDictionaryAsync(p => p.Id, p => p.ArchivedAt, ct);
            List<AffiliateArchivePeriod> archivePeriods = await db.AffiliateArchivePeriods.AsNoTracking()
                .Where(a => a.LinkId == null).ToListAsync(ct);
            var payouts = await db.AffiliatePayouts.AsNoTracking()
                .Select(p => new { p.PartnerId, p.CurrencyCode, p.PeriodStart })
                .ToListAsync(ct);
            return new Calendar(
                terms.GroupBy(t => t.PartnerId).ToDictionary(g => g.Key, g => g.OrderBy(t => t.EffectiveFrom).ToList()),
                archived,
                archivePeriods.GroupBy(a => a.PartnerId).ToDictionary(g => g.Key, g => g.ToList()),
                payouts.GroupBy(p => (p.PartnerId, p.CurrencyCode.Trim().ToUpperInvariant()))
                    .ToDictionary(g => g.Key, g => g.Select(p => p.PeriodStart).ToHashSet()));
        }

        public AffiliatePartnerTerms? TermsAt(Guid partnerId, DateTime atUtc)
        {
            DateOnly date = DateOnly.FromDateTime(atUtc);
            return _terms.TryGetValue(partnerId, out var list) ? list.LastOrDefault(t => t.EffectiveFrom <= date) : null;
        }

        public bool IsArchivedAt(Guid partnerId, DateTime atUtc) =>
            (_archived.TryGetValue(partnerId, out DateTime? archivedAt) && archivedAt.HasValue && archivedAt.Value <= atUtc)
            || (_archivePeriods.TryGetValue(partnerId, out var periods) && periods.Any(p => p.Covers(atUtc)));

        public DateTime CountedAt(Guid partnerId, string currency, DateTime occurredAtUtc, DateTime nowUtc)
        {
            if (!_terms.TryGetValue(partnerId, out var list) || list.Count == 0)
            {
                return occurredAtUtc;
            }

            IReadOnlyList<PayoutTerms> payoutTerms = list
                .Select(t => new PayoutTerms(t.EffectiveFrom, t.MonthsPerPeriod, t.AnchorDate, t.PayoutDelayDays))
                .ToList();
            IReadOnlySet<DateOnly> paid = _paid.TryGetValue((partnerId, currency.Trim().ToUpperInvariant()), out var set)
                ? set
                : new HashSet<DateOnly>();
            return PayoutPeriodCalendar.CountedAt(payoutTerms, occurredAtUtc, nowUtc, paid);
        }
    }
}

/// <summary>Background worker of <see cref="AffiliateLedgerService"/>.</summary>
public sealed class AffiliateLedgerSweeper(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<AffiliatesOptions> options,
    ILogger<AffiliateLedgerSweeper> logger)
    : AffiliateSweeperBase<AffiliateLedgerService>(scopeFactory, options, logger)
{
    protected override async Task<int> RunAsync(AffiliateLedgerService service, CancellationToken ct) =>
        (await service.SweepOnceAsync(ct)).Total;
}
