using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Shared.Billing;

/// <summary>The per-organization daily allowances of the free open beta and how they are measured.</summary>
public static class OpenBetaQuota
{
    /// <summary>Code: the organization used its compute allowance for the UTC day (HTTP 429).</summary>
    public const string ComputeCode = "COMPUTE_QUOTA_EXCEEDED";

    public const string ComputeUnavailableCode = "COMPUTE_QUOTA_UNAVAILABLE";

    /// <summary>Code: the organization added its daily upload allowance to the workspace (HTTP 413).</summary>
    public const string UploadCode = "UPLOAD_DAILY_LIMIT_EXCEEDED";

    /// <summary>Code: the account or its organization is suspended by a platform admin (HTTP 403).</summary>
    public const string SuspendedCode = "ACCOUNT_SUSPENDED";

    /// <summary>The metered compute kinds that count against the compute allowance (already recorded as compute usage).</summary>
    public static readonly UsageKind[] ComputeKinds =
        [UsageKind.RenderOutputSeconds, UsageKind.EncodeOutputSeconds, UsageKind.AnalyzeMediaSeconds];

    /// <summary>
    /// The compute allowance the host runs with, set once at startup while the open beta is on and 0 (no limit) otherwise.
    /// Static work that has no options of its own (editor media analysis queueing) reads it.
    /// </summary>
    public static int ConfiguredComputeSecondsPerDay { get; set; }

    /// <summary>Midnight UTC of the day containing <paramref name="now"/>.</summary>
    public static DateTime DayStart(DateTime now) => DateTime.SpecifyKind(now.ToUniversalTime().Date, DateTimeKind.Utc);

    /// <summary>Compute seconds the organization has used since UTC midnight, platform-borne and runner-borne alike.</summary>
    public static async Task<double> ComputeSecondsTodayAsync(IQueryable<UsageEvent> usage, Guid organizationId, DateTime now, CancellationToken ct)
    {
        DateTime start = DayStart(now);
        UsageKind[] kinds = ComputeKinds;
        decimal seconds = await usage
            .Where(e => e.OrganizationId == organizationId && e.OccurredAt >= start && kinds.Contains(e.Kind))
            .SumAsync(e => (decimal?)e.Quantity, ct) ?? 0m;
        return (double)seconds;
    }

    /// <summary>The refusal for an organization at or over its compute allowance; null while it has room or the limit is off.</summary>
    public static PlanGateViolation? CheckCompute(double usedSeconds, int limitSeconds)
        => limitSeconds > 0 && usedSeconds >= limitSeconds
            ? new PlanGateViolation(ComputeCode, "compute",
                $"This workspace has used its {limitSeconds / 60} minutes of render and processing time for today. It resets at midnight UTC.",
                429, limitSeconds, (long)Math.Ceiling(usedSeconds))
            : null;

    /// <summary>The refusal for an upload that would take the workspace past its daily upload allowance; null while it fits or the limit is off.</summary>
    public static PlanGateViolation? CheckUpload(long addedTodayBytes, long incomingBytes, long limitBytes)
        => limitBytes > 0 && addedTodayBytes + incomingBytes > limitBytes
            ? new PlanGateViolation(UploadCode, "upload",
                "This workspace reached its daily upload limit. It resets at midnight UTC.",
                413, limitBytes, addedTodayBytes, incomingBytes)
            : null;
}
