namespace ReelBolt.Shared.Data.Models.Affiliates;

/// <summary>
/// A workspace that is a partner (table <c>affiliate_partners</c>, docs/design/affiliate-partners.md section 2).
/// One row per partner organization; the kind is a label, the commission maths is identical.
/// </summary>
public class AffiliatePartner
{
    public Guid Id { get; set; }

    /// <summary>The partner workspace, a Team organization. Unique. Null once the workspace is deleted after the partnership ended.</summary>
    public Guid? OrganizationId { get; set; }

    /// <summary>One of <see cref="AffiliateVocabulary.PartnerKinds"/>.</summary>
    public string Kind { get; set; } = AffiliateVocabulary.KindAffiliate;

    /// <summary>The label the platform admin uses, 1..80 characters.</summary>
    public string DisplayName { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Guid? CreatedByUserId { get; set; }

    public DateTime? ArchivedAt { get; set; }
}

/// <summary>
/// One row of a partner's contract terms history (table <c>affiliate_partner_terms</c>). Append-only:
/// a row is never updated or deleted.
/// </summary>
public class AffiliatePartnerTerms
{
    public Guid Id { get; set; }

    public Guid PartnerId { get; set; }

    /// <summary>The UTC date these terms take effect.</summary>
    public DateOnly EffectiveFrom { get; set; }

    /// <summary>The commission percentage in hundredths of a percent, 0..10000.</summary>
    public int CommissionBps { get; set; }

    /// <summary>The payout period length in months: 1, 3, 6 or 12.</summary>
    public int MonthsPerPeriod { get; set; }

    /// <summary>The date the period calendar is anchored on; its day is 1..28.</summary>
    public DateOnly AnchorDate { get; set; }

    /// <summary>Days after a period ends before it is due, 0..90.</summary>
    public int PayoutDelayDays { get; set; }

    /// <summary>One of <see cref="AffiliateVocabulary.EarnModes"/>.</summary>
    public string EarnMode { get; set; } = AffiliateVocabulary.EarnRecurring;

    /// <summary>For recurring: months after the first commissionable payment, 1..120; null is for life. Null for first payment.</summary>
    public int? RecurringMonths { get; set; }

    /// <summary>Days after the first touch within which a signup is attributed, 1..90.</summary>
    public int AttributionWindowDays { get; set; } = 30;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Guid? CreatedByUserId { get; set; }
}

/// <summary>
/// A referred customer (table <c>affiliate_referrals</c>). The row and its ledger outlive the account:
/// <see cref="UserId"/> is null after erasure.
/// </summary>
public class AffiliateReferral
{
    public Guid Id { get; set; }

    public Guid PartnerId { get; set; }

    public Guid LinkId { get; set; }

    /// <summary>The referred user; unique; null once the account is erased.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Per partner, 1, 2, 3 in order of creation; the pseudonym is <c>Customer {Ordinal}</c>.</summary>
    public int Ordinal { get; set; }

    public DateTime FirstTouchAt { get; set; }

    public DateTime SignedUpAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// One ledger entry (table <c>affiliate_commission_entries</c>). Append-only; money is ISO 4217 minor units,
/// signed (negative for a clawback).
/// </summary>
public class AffiliateCommissionEntry
{
    public Guid Id { get; set; }

    public Guid PartnerId { get; set; }

    public Guid ReferralId { get; set; }

    /// <summary>One of <see cref="AffiliateVocabulary.EntryKinds"/>.</summary>
    public string Kind { get; set; } = AffiliateVocabulary.EntryCommission;

    /// <summary>One of <see cref="AffiliateVocabulary.EntryStates"/>.</summary>
    public string State { get; set; } = AffiliateVocabulary.StateCounted;

    /// <summary><see cref="AffiliateVocabulary.HoldTaxUnknown"/> while held, otherwise null.</summary>
    public string? HoldReason { get; set; }

    public string Provider { get; set; } = string.Empty;

    /// <summary>One of <see cref="AffiliateVocabulary.SourceKinds"/>.</summary>
    public string SourceKind { get; set; } = AffiliateVocabulary.SourcePayment;

    /// <summary>The provider transaction id for a payment, the provider adjustment id for a refund.</summary>
    public string SourceRef { get; set; } = string.Empty;

    /// <summary>The original payment's provider transaction id.</summary>
    public string PaymentProviderTransactionId { get; set; } = string.Empty;

    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>The net amount the percentage was applied to, signed.</summary>
    public long BaseMinor { get; set; }

    /// <summary>The percentage applied, snapshotted.</summary>
    public int CommissionBps { get; set; }

    public long AmountMinor { get; set; }

    public DateTime OccurredAt { get; set; }

    /// <summary>What assigns the payout period.</summary>
    public DateTime CountedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// A payment recorded as made outside the product (table <c>affiliate_payouts</c>). Never updated.
/// </summary>
public class AffiliatePayout
{
    public Guid Id { get; set; }

    public Guid PartnerId { get; set; }

    public DateOnly PeriodStart { get; set; }

    /// <summary>Exclusive.</summary>
    public DateOnly PeriodEnd { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;

    public long AmountMinor { get; set; }

    /// <summary>The bank or invoice reference the admin typed, 1..200 characters.</summary>
    public string Reference { get; set; } = string.Empty;

    public DateOnly PaidAt { get; set; }

    public Guid? RecordedByUserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>The closed sets of the affiliate tables.</summary>
public static class AffiliateVocabulary
{
    public const string KindAffiliate = "affiliate";
    public const string KindReseller = "reseller";
    public static readonly IReadOnlyList<string> PartnerKinds = new[] { KindAffiliate, KindReseller };

    public const string EarnFirstPayment = "first_payment";
    public const string EarnRecurring = "recurring";
    public static readonly IReadOnlyList<string> EarnModes = new[] { EarnFirstPayment, EarnRecurring };

    public const string EntryCommission = "commission";
    public const string EntryClawback = "clawback";
    public static readonly IReadOnlyList<string> EntryKinds = new[] { EntryCommission, EntryClawback };

    public const string StateCounted = "counted";
    public const string StateHeld = "held";
    public static readonly IReadOnlyList<string> EntryStates = new[] { StateCounted, StateHeld };

    public const string HoldTaxUnknown = "TAX_UNKNOWN";

    public const string SourcePayment = "payment";
    public const string SourceRefund = "refund";
    public static readonly IReadOnlyList<string> SourceKinds = new[] { SourcePayment, SourceRefund };

    public static readonly IReadOnlyList<int> MonthsPerPeriodValues = new[] { 1, 3, 6, 12 };

    public static string SqlInList(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

/// <summary>
/// One interval during which a partner (or one of its links, when <see cref="LinkId"/> is set) was archived (table
/// <c>affiliate_partner_archive_periods</c>). Restoring closes the interval and never removes it, so activity inside it
/// stays uncommissionable for ever.
/// </summary>
public class AffiliateArchivePeriod
{
    public Guid Id { get; set; }

    public Guid PartnerId { get; set; }

    /// <summary>Null for a partner interval; the link for a link interval.</summary>
    public Guid? LinkId { get; set; }

    public DateTime StartedAt { get; set; }

    /// <summary>Null while the partner or link is still archived.</summary>
    public DateTime? EndedAt { get; set; }

    public bool Covers(DateTime atUtc) => StartedAt <= atUtc && (EndedAt is null || EndedAt > atUtc);
}
