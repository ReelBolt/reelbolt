using ReelBolt.Inference.Api.Data;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>A refusal with a stable code and the HTTP status the admin API answers with.</summary>
public sealed class AffiliateRefusal(int status, string code, string? message = null) : Exception(message ?? code)
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}

/// <summary>Who acted and from where, written to the platform admin audit trail.</summary>
public sealed record AffiliateAuditContext(Guid ActorUserId, string? ClientIp, string? UserAgent);

public sealed record AffiliateTermsInput(
    DateOnly? EffectiveFrom,
    int? CommissionBps,
    int? MonthsPerPeriod,
    DateOnly? AnchorDate,
    int? PayoutDelayDays,
    string? EarnMode,
    int? RecurringMonths,
    int? AttributionWindowDays);

public sealed record AffiliatePartnerCreateInput(Guid? OrganizationId, string? Kind, string? DisplayName, AffiliateTermsInput? Terms);

public sealed record AffiliatePartnerPatchInput(string? DisplayName, string? Kind, bool? Archived);

public sealed record AffiliateLinkCreateInput(string? Code, string? Placement, string? DestinationPath, string? Persona);

public sealed record AffiliatePayoutInput(string? CurrencyCode, long? AmountMinor, string? Reference, DateOnly? PaidAt, string? TotalDigest);

public sealed record AffiliateTermsDto(
    Guid Id,
    DateOnly EffectiveFrom,
    int CommissionBps,
    int MonthsPerPeriod,
    DateOnly AnchorDate,
    int PayoutDelayDays,
    string EarnMode,
    int? RecurringMonths,
    int AttributionWindowDays,
    DateTime CreatedAt);

public sealed record AffiliateMoneyDto(string CurrencyCode, long AmountMinor);

public sealed record AffiliatePartnerDto(
    Guid Id,
    Guid? OrganizationId,
    string? OrganizationName,
    string Kind,
    string DisplayName,
    string Status,
    DateTime CreatedAt,
    DateTime? ArchivedAt,
    AffiliateTermsDto? CurrentTerms,
    int LinkCount,
    int ReferredCustomerCount,
    IReadOnlyList<AffiliateMoneyDto> OwedNow,
    bool WorkspaceRemoved);

public sealed record AffiliateOrganizationDto(Guid Id, string Name, string Slug, bool IsPartner);

public sealed record AffiliateLinkDto(
    Guid Id,
    string Code,
    string Placement,
    string DestinationPath,
    string? Persona,
    DateTime CreatedAt,
    DateTime? ArchivedAt,
    string ShortPath,
    string LongPath,
    long Clicks,
    int Signups,
    int PayingCustomers);

public sealed record AffiliatePayoutDto(string CurrencyCode, long AmountMinor, string Reference, DateOnly PaidAt, DateTime CreatedAt);

public sealed record AffiliatePeriodCurrencyDto(
    string CurrencyCode,
    long TotalMinor,
    long CarryInMinor,
    long PayableMinor,
    long CarryOutMinor,
    int EntryCount,
    string TotalDigest,
    AffiliatePayoutDto? Payout);

public sealed record AffiliatePeriodDto(
    DateOnly Start,
    DateOnly End,
    string State,
    DateOnly DueDate,
    IReadOnlyList<AffiliatePeriodCurrencyDto> Currencies);

public sealed record AffiliateEntryDto(
    Guid Id,
    string CustomerLabel,
    string Kind,
    string State,
    string? HoldReason,
    string Provider,
    string SourceKind,
    string CurrencyCode,
    long BaseMinor,
    int CommissionBps,
    long AmountMinor,
    DateTime OccurredAt,
    DateTime CountedAt);

public sealed record AffiliateEntryPage(IReadOnlyList<AffiliateEntryDto> Items, string? NextCursor);

internal static class AffiliateAudit
{
    public static AdminAuditEvent Event(AffiliateAuditContext context, string action, object fields, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ActorUserId = context.ActorUserId,
        Action = action,
        ChangedFields = System.Text.Json.JsonSerializer.Serialize(fields),
        ClientIp = context.ClientIp,
        UserAgent = context.UserAgent is { Length: > 512 } ua ? ua[..512] : context.UserAgent,
        CreatedAt = now,
    };
}
