using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Data;

namespace ReelBolt.Inference.Api.Services.Affiliates;

/// <summary>
/// Turns first-touch attribution rows that carry a partner link's code into referrals (docs/design/affiliate-partners.md section 3).
/// One set-based, idempotent statement: an account is referred at most once, by the first partner that matches, and never when
/// it is a platform admin, a service account or a member of the partner's own organization.
/// </summary>
public sealed class AffiliateReferralService(InferenceApiDbContext db, IOptionsMonitor<AffiliatesOptions> options, TimeProvider clock)
{
    private const string LeaseKey = "affiliate-referral-sweep";

    /// <summary>One pass. Returns the referrals created, or 0 when the flag is off or another replica holds the lease.</summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled)
        {
            return 0;
        }

        try
        {
            await using var transaction = await AffiliateSweepLease.TryAcquireAsync(db, LeaseKey, ct);
            int created = await InsertReferralsAsync(clock.GetUtcNow().UtcDateTime, ct);
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }

            return created;
        }
        catch (AffiliateLeaseHeldException)
        {
            return 0;
        }
    }

    private Task<int> InsertReferralsAsync(DateTime nowUtc, CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO affiliate_referrals (id, partner_id, link_id, user_id, ordinal, first_touch_at, signed_up_at, created_at)
        SELECT gen_random_uuid(), c.partner_id, c.link_id, c.user_id,
               COALESCE((SELECT MAX(r.ordinal) FROM affiliate_referrals r WHERE r.partner_id = c.partner_id), 0)
                 + ROW_NUMBER() OVER (PARTITION BY c.partner_id ORDER BY c.signed_up_at, c.user_id),
               c.touch_at, c.signed_up_at, {nowUtc}
        FROM (
            SELECT DISTINCT ON (u.id)
                   p.id AS partner_id, ml.id AS link_id, u.id AS user_id,
                   u.created_at AS signed_up_at,
                   COALESCE(ua.first_touch_at, u.created_at) AS touch_at
            FROM user_attribution ua
            JOIN application_users u ON u.id = ua.user_id
            JOIN marketing_links ml ON ml.code = ua.utm_content AND ml.affiliate_partner_id IS NOT NULL
            JOIN affiliate_partners p ON p.id = ml.affiliate_partner_id
            JOIN LATERAL (
                SELECT t.attribution_window_days
                FROM affiliate_partner_terms t
                WHERE t.partner_id = p.id AND t.effective_from <= (u.created_at AT TIME ZONE 'UTC')::date AND t.created_at <= u.created_at
                ORDER BY t.effective_from DESC
                LIMIT 1
            ) terms ON TRUE
            WHERE (p.archived_at IS NULL OR p.archived_at > u.created_at)
              AND (ml.archived_at IS NULL OR ml.archived_at > u.created_at)
              AND ml.created_at <= u.created_at
              AND p.created_at <= u.created_at
              AND NOT EXISTS (
                  SELECT 1 FROM affiliate_partner_archive_periods ap
                  WHERE ap.partner_id = p.id AND (ap.link_id IS NULL OR ap.link_id = ml.id)
                    AND ap.started_at <= u.created_at AND (ap.ended_at IS NULL OR ap.ended_at > u.created_at))
              AND u.created_at <= COALESCE(ua.first_touch_at, u.created_at) + make_interval(days => terms.attribution_window_days)
              AND NOT u.is_admin
              AND NOT u.is_service_account
              AND NOT EXISTS (SELECT 1 FROM organization_memberships m WHERE m.organization_id = p.organization_id AND m.user_id = u.id)
              AND NOT EXISTS (SELECT 1 FROM affiliate_referrals r WHERE r.user_id = u.id)
            ORDER BY u.id, ua.first_touch_at NULLS LAST, ml.id
        ) c
        ON CONFLICT DO NOTHING
        """, ct);
}

/// <summary>Background worker of <see cref="AffiliateReferralService"/>.</summary>
public sealed class AffiliateReferralSweeper(
    IServiceScopeFactory scopeFactory,
    IOptionsMonitor<AffiliatesOptions> options,
    ILogger<AffiliateReferralSweeper> logger)
    : AffiliateSweeperBase<AffiliateReferralService>(scopeFactory, options, logger)
{
    protected override Task<int> RunAsync(AffiliateReferralService service, CancellationToken ct) => service.SweepOnceAsync(ct);
}
