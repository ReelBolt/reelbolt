#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Inference.Api.Services.Telemetry;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Billing;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public sealed class AffiliateSweepersPostgresTests
{
    private static readonly DateTime SignupAt = new(2026, 6, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed class Monitor(AffiliatesOptions value) : IOptionsMonitor<AffiliatesOptions>
    {
        public AffiliatesOptions CurrentValue => value;

        public AffiliatesOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AffiliatesOptions, string?> listener) => null;
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;
        private readonly DbContextOptions<InferenceApiDbContext> _options;
        private int _sequence;

        private World(NpgsqlDataSource admin, string name, DbContextOptions<InferenceApiDbContext> options)
        {
            _admin = admin;
            _name = name;
            _options = options;
        }

        public static async Task<World?> CreateAsync()
        {
            string? baseConnection = PostgresTestEnvironment.BaseConnectionString();
            if (string.IsNullOrWhiteSpace(baseConnection))
            {
                return null;
            }

            string name = "reelbolt_affiliate_test_" + Guid.NewGuid().ToString("N")[..12];
            NpgsqlDataSource admin = PostgresTestEnvironment.CreateAdminDataSource(baseConnection);
            await using (NpgsqlCommand create = admin.CreateCommand($"CREATE DATABASE {name}"))
            {
                await create.ExecuteNonQueryAsync();
            }

            World world = new(
                admin,
                name,
                new DbContextOptionsBuilder<InferenceApiDbContext>()
                    .UseNpgsql(PostgresTestEnvironment.ForDatabase(baseConnection, name))
                    .Options);
            await using InferenceApiDbContext setup = world.NewDb();
            await setup.GetService<IMigrator>().MigrateAsync();
            return world;
        }

        public InferenceApiDbContext NewDb() => new(_options);

        public AffiliateReferralService Referrals(InferenceApiDbContext db, bool enabled = true) =>
            new(db, new Monitor(new AffiliatesOptions { Enabled = enabled }), new FixedClock(Now));

        public AffiliateLedgerService Ledger(InferenceApiDbContext db, bool enabled = true, DateTime? now = null) =>
            new(db, new Monitor(new AffiliatesOptions { Enabled = enabled }), new FixedClock(now ?? Now));

        public async Task<Guid> AddUserAsync(bool admin = false, bool serviceAccount = false, DateTime? createdAt = null)
        {
            await using InferenceApiDbContext db = NewDb();
            Guid id = Guid.NewGuid();
            db.ApplicationUsers.Add(new ApplicationUser
            {
                Id = id,
                Email = $"u{Interlocked.Increment(ref _sequence)}-{id:N}@example.test",
                DisplayName = "u",
                IsAdmin = admin,
                IsServiceAccount = serviceAccount,
                CreatedAt = createdAt ?? SignupAt,
                EmailVerifiedAt = SignupAt,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<Guid> AddOrganizationAsync(OrganizationKind kind, Guid? createdBy, Guid? member = null)
        {
            await using InferenceApiDbContext db = NewDb();
            Guid id = Guid.NewGuid();
            db.Organizations.Add(new Organization
            {
                Id = id,
                Name = "o",
                Slug = "o-" + id.ToString("N"),
                Kind = kind,
                CreatedByUserId = createdBy,
            });
            if (member.HasValue)
            {
                db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = id, UserId = member.Value, Role = OrganizationRole.Owner });
            }

            await db.SaveChangesAsync();
            return id;
        }

        public async Task<(Guid PartnerId, Guid LinkId, string Code, Guid OrganizationId)> AddPartnerAsync(
            string earnMode = AffiliateVocabulary.EarnRecurring,
            int? recurringMonths = null,
            int bps = 1000,
            DateTime? partnerArchivedAt = null,
            DateTime? linkArchivedAt = null,
            Guid? memberUser = null,
            DateTime? linkCreatedAt = null,
            DateTime? termsCreatedAt = null)
        {
            Guid organizationId = await AddOrganizationAsync(OrganizationKind.Team, null, memberUser);
            await using InferenceApiDbContext db = NewDb();
            Guid partnerId = Guid.NewGuid();
            Guid linkId = Guid.NewGuid();
            string code = "p" + partnerId.ToString("N")[..10];
            db.AffiliatePartners.Add(new AffiliatePartner
            {
                Id = partnerId,
                OrganizationId = organizationId,
                DisplayName = "Partner",
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ArchivedAt = partnerArchivedAt,
            });
            db.AffiliatePartnerTerms.Add(new AffiliatePartnerTerms
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                CommissionBps = bps,
                MonthsPerPeriod = 1,
                AnchorDate = new DateOnly(2026, 1, 1),
                PayoutDelayDays = 15,
                EarnMode = earnMode,
                RecurringMonths = earnMode == AffiliateVocabulary.EarnFirstPayment ? null : recurringMonths,
                AttributionWindowDays = 30,
                CreatedAt = termsCreatedAt ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
            db.MarketingLinks.Add(new MarketingLink
            {
                Id = linkId,
                Code = code,
                Channel = "reddit",
                Medium = "social",
                Campaign = "c",
                Placement = "p",
                ArchivedAt = linkArchivedAt,
                CreatedAt = linkCreatedAt ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                AffiliatePartnerId = partnerId,
            });
            await db.SaveChangesAsync();
            return (partnerId, linkId, code, organizationId);
        }

        public async Task AddAttributionAsync(Guid userId, string? code, DateTime? firstTouchAt, string capture = "cookie")
        {
            await using InferenceApiDbContext db = NewDb();
            db.UserAttributions.Add(new UserAttribution
            {
                UserId = userId,
                SourceLabel = "partner",
                UtmContent = code,
                FirstTouchAt = firstTouchAt.HasValue ? new DateTimeOffset(firstTouchAt.Value) : null,
                CreatedAt = new DateTimeOffset(SignupAt),
                Capture = capture,
            });
            await db.SaveChangesAsync();
        }

        public async Task<Guid> ReferUserAsync(Guid partnerId, Guid linkId, Guid userId, int ordinal = 1)
        {
            await using InferenceApiDbContext db = NewDb();
            Guid id = Guid.NewGuid();
            db.AffiliateReferrals.Add(new AffiliateReferral
            {
                Id = id,
                PartnerId = partnerId,
                LinkId = linkId,
                UserId = userId,
                Ordinal = ordinal,
                FirstTouchAt = SignupAt,
                SignedUpAt = SignupAt,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task AddPaymentAsync(Guid organizationId, string transactionId, long amount, long? tax, DateTime occurredAt, string currency = "EUR")
        {
            await using InferenceApiDbContext db = NewDb();
            db.BillingPayments.Add(new BillingPayment
            {
                Id = Guid.NewGuid(),
                Provider = "paddle",
                ProviderTransactionId = transactionId,
                OrganizationId = organizationId,
                AmountMinor = amount,
                TaxMinor = tax,
                CurrencyCode = currency,
                OccurredAt = occurredAt,
            });
            await db.SaveChangesAsync();
        }

        public async Task AddRefundAsync(string adjustmentId, string transactionId, long amount, long? tax, DateTime occurredAt)
        {
            await using InferenceApiDbContext db = NewDb();
            db.BillingRefunds.Add(new BillingRefund
            {
                Id = Guid.NewGuid(),
                Provider = "paddle",
                ProviderAdjustmentId = adjustmentId,
                ProviderTransactionId = transactionId,
                AmountMinor = amount,
                TaxMinor = tax,
                CurrencyCode = "EUR",
                OccurredAt = occurredAt,
            });
            await db.SaveChangesAsync();
        }

        public async Task<List<AffiliateCommissionEntry>> EntriesAsync()
        {
            await using InferenceApiDbContext db = NewDb();
            return await db.AffiliateCommissionEntries.AsNoTracking().OrderBy(e => e.OccurredAt).ThenBy(e => e.SourceRef).ToListAsync();
        }

        public async Task<List<AffiliateReferral>> ReferralsAsync()
        {
            await using InferenceApiDbContext db = NewDb();
            return await db.AffiliateReferrals.AsNoTracking().OrderBy(r => r.PartnerId).ThenBy(r => r.Ordinal).ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            NpgsqlConnection.ClearAllPools();
            await using (NpgsqlCommand drop = _admin.CreateCommand($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)"))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await _admin.DisposeAsync();
        }
    }

    private static async Task<int> SweepReferralsAsync(World w, bool enabled = true)
    {
        await using InferenceApiDbContext db = w.NewDb();
        return await w.Referrals(db, enabled).SweepOnceAsync(default);
    }

    private static async Task<AffiliateLedgerPassResult> SweepLedgerAsync(World w, bool enabled = true, DateTime? now = null)
    {
        await using InferenceApiDbContext db = w.NewDb();
        return await w.Ledger(db, enabled, now).SweepOnceAsync(default);
    }

    [PostgresFact]
    public async Task Referral_is_created_once_for_a_cookie_signup_inside_the_window()
    {
        await using World? w = await World.CreateAsync();
        Guid user = await w!.AddUserAsync();
        var partner = await w.AddPartnerAsync();
        await w.AddAttributionAsync(user, partner.Code, SignupAt.AddDays(-5));

        (await SweepReferralsAsync(w)).Should().Be(1);
        (await SweepReferralsAsync(w)).Should().Be(0, "a second pass is a no-op");

        AffiliateReferral referral = (await w.ReferralsAsync()).Single();
        referral.UserId.Should().Be(user);
        referral.PartnerId.Should().Be(partner.PartnerId);
        referral.LinkId.Should().Be(partner.LinkId);
        referral.Ordinal.Should().Be(1);
        referral.FirstTouchAt.Should().Be(SignupAt.AddDays(-5));
        referral.SignedUpAt.Should().Be(SignupAt);
    }

    [PostgresFact]
    public async Task Referral_ordinals_count_up_per_partner()
    {
        await using World? w = await World.CreateAsync();
        var partner = await w!.AddPartnerAsync();
        var other = await w.AddPartnerAsync();
        Guid a = await w.AddUserAsync(createdAt: SignupAt);
        Guid b = await w.AddUserAsync(createdAt: SignupAt.AddHours(1));
        Guid c = await w.AddUserAsync(createdAt: SignupAt.AddHours(2));
        await w.AddAttributionAsync(a, partner.Code, SignupAt.AddDays(-1));
        await w.AddAttributionAsync(b, partner.Code, SignupAt.AddDays(-1));
        await w.AddAttributionAsync(c, other.Code, SignupAt.AddDays(-1));

        (await SweepReferralsAsync(w)).Should().Be(3);

        List<AffiliateReferral> all = await w.ReferralsAsync();
        all.Where(r => r.PartnerId == partner.PartnerId).Select(r => (r.UserId, r.Ordinal)).Should().Equal((a, 1), (b, 2));
        all.Single(r => r.PartnerId == other.PartnerId).Ordinal.Should().Be(1);
    }

    [PostgresFact]
    public async Task Referral_uses_the_account_creation_as_touch_for_a_url_capture()
    {
        await using World? w = await World.CreateAsync();
        Guid user = await w!.AddUserAsync();
        var partner = await w.AddPartnerAsync();
        await w.AddAttributionAsync(user, partner.Code, null, capture: "url");

        (await SweepReferralsAsync(w)).Should().Be(1);
        (await w.ReferralsAsync()).Single().FirstTouchAt.Should().Be(SignupAt);
    }

    [PostgresFact]
    public async Task Referral_is_not_created_when_the_touch_is_older_than_the_window()
    {
        await using World? w = await World.CreateAsync();
        Guid user = await w!.AddUserAsync();
        var partner = await w.AddPartnerAsync();
        await w.AddAttributionAsync(user, partner.Code, SignupAt.AddDays(-31));

        (await SweepReferralsAsync(w)).Should().Be(0);
        (await w.ReferralsAsync()).Should().BeEmpty();
    }

    [PostgresFact]
    public async Task Referral_is_not_created_for_an_archived_link_or_an_archived_partner()
    {
        await using World? w = await World.CreateAsync();
        var archivedLink = await w!.AddPartnerAsync(linkArchivedAt: SignupAt.AddDays(-1));
        var archivedPartner = await w.AddPartnerAsync(partnerArchivedAt: SignupAt.AddDays(-1));
        Guid a = await w.AddUserAsync();
        Guid b = await w.AddUserAsync();
        await w.AddAttributionAsync(a, archivedLink.Code, SignupAt.AddDays(-2));
        await w.AddAttributionAsync(b, archivedPartner.Code, SignupAt.AddDays(-2));

        (await SweepReferralsAsync(w)).Should().Be(0);
    }

    [PostgresFact]
    public async Task Referral_is_kept_for_a_link_archived_after_the_signup()
    {
        await using World? w = await World.CreateAsync();
        var partner = await w!.AddPartnerAsync(linkArchivedAt: SignupAt.AddDays(1));
        Guid user = await w.AddUserAsync();
        await w.AddAttributionAsync(user, partner.Code, SignupAt.AddDays(-2));

        (await SweepReferralsAsync(w)).Should().Be(1);
    }

    [PostgresFact]
    public async Task Referral_excludes_platform_admins_service_accounts_and_members_of_the_partner_organization()
    {
        await using World? w = await World.CreateAsync();
        Guid member = await w!.AddUserAsync();
        var partner = await w.AddPartnerAsync(memberUser: member);
        Guid admin = await w.AddUserAsync(admin: true);
        Guid service = await w.AddUserAsync(serviceAccount: true);
        foreach (Guid user in new[] { member, admin, service })
        {
            await w.AddAttributionAsync(user, partner.Code, SignupAt.AddDays(-1));
        }

        (await SweepReferralsAsync(w)).Should().Be(0);
    }

    [PostgresFact]
    public async Task Referral_first_wins_and_a_later_pass_does_not_add_a_second_partner()
    {
        await using World? w = await World.CreateAsync();
        var first = await w!.AddPartnerAsync();
        var second = await w.AddPartnerAsync();
        Guid user = await w.AddUserAsync();
        await w.ReferUserAsync(first.PartnerId, first.LinkId, user);
        await w.AddAttributionAsync(user, second.Code, SignupAt.AddDays(-1));

        (await SweepReferralsAsync(w)).Should().Be(0);
        (await w.ReferralsAsync()).Single().PartnerId.Should().Be(first.PartnerId);
    }

    [PostgresFact]
    public async Task Referral_sweep_is_idle_when_the_flag_is_off()
    {
        await using World? w = await World.CreateAsync();
        Guid user = await w!.AddUserAsync();
        var partner = await w.AddPartnerAsync();
        await w.AddAttributionAsync(user, partner.Code, SignupAt.AddDays(-1));

        (await SweepReferralsAsync(w, enabled: false)).Should().Be(0);
        (await w.ReferralsAsync()).Should().BeEmpty();
    }

    private static async Task<(World World, Guid Partner, Guid Org, Guid User)> ReferredPersonalOrgAsync(
        string earnMode = AffiliateVocabulary.EarnRecurring, int? recurringMonths = null)
    {
        World w = (await World.CreateAsync())!;
        var partner = await w.AddPartnerAsync(earnMode, recurringMonths);
        Guid user = await w.AddUserAsync();
        await w.ReferUserAsync(partner.PartnerId, partner.LinkId, user);
        Guid org = await w.AddOrganizationAsync(OrganizationKind.Personal, user, user);
        return (w, partner.PartnerId, org, user);
    }

    [PostgresFact]
    public async Task Ledger_writes_the_commission_on_the_net_amount_once()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 1800, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Should().Be(new AffiliateLedgerPassResult(1, 0, 0));
        (await SweepLedgerAsync(world)).Total.Should().Be(0, "the unique source key makes a repeat pass a no-op");

        AffiliateCommissionEntry entry = (await world.EntriesAsync()).Single();
        entry.PartnerId.Should().Be(partner);
        entry.Kind.Should().Be(AffiliateVocabulary.EntryCommission);
        entry.State.Should().Be(AffiliateVocabulary.StateCounted);
        entry.BaseMinor.Should().Be(8200);
        entry.CommissionBps.Should().Be(1000);
        entry.AmountMinor.Should().Be(820);
        entry.CurrencyCode.Should().Be("EUR");
        entry.SourceRef.Should().Be("txn_1");
        entry.CountedAt.Should().Be(entry.OccurredAt);
    }

    [PostgresFact]
    public async Task Ledger_credits_a_team_organization_only_when_the_referred_user_created_it()
    {
        var (w, _, _, user) = await ReferredPersonalOrgAsync();
        await using World world = w;
        Guid stranger = await world.AddUserAsync();
        Guid createdByReferred = await world.AddOrganizationAsync(OrganizationKind.Team, user, user);
        Guid createdByOther = await world.AddOrganizationAsync(OrganizationKind.Team, stranger, user);
        await world.AddPaymentAsync(createdByReferred, "txn_mine", 5000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(createdByOther, "txn_other", 5000, 0, new DateTime(2026, 7, 6, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(1);
        (await world.EntriesAsync()).Single().SourceRef.Should().Be("txn_mine");
    }

    [PostgresFact]
    public async Task Ledger_writes_nothing_for_a_payment_without_net_or_for_an_unreferred_organization()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        Guid plain = await world.AddUserAsync();
        Guid plainOrg = await world.AddOrganizationAsync(OrganizationKind.Personal, plain, plain);
        await world.AddPaymentAsync(org, "txn_zero_net", 1000, 1000, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(plainOrg, "txn_plain", 1000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Total.Should().Be(0);
    }

    [PostgresFact]
    public async Task Ledger_first_payment_mode_earns_only_the_first_payment_of_the_organization()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync(AffiliateVocabulary.EarnFirstPayment);
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_a", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_b", 10000, 0, new DateTime(2026, 8, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(1);
        (await world.EntriesAsync()).Single().SourceRef.Should().Be("txn_a");
    }

    [PostgresFact]
    public async Task Ledger_recurring_mode_stops_after_the_recurring_months()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync(AffiliateVocabulary.EarnRecurring, recurringMonths: 2);
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_2", 10000, 0, new DateTime(2026, 8, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_3", 10000, 0, new DateTime(2026, 9, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(2);
        (await world.EntriesAsync()).Select(e => e.SourceRef).Should().Equal("txn_1", "txn_2");
    }

    [PostgresFact]
    public async Task Ledger_holds_a_payment_with_unknown_tax_and_resolves_it_with_the_net()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_held", 10000, null, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Should().Be(new AffiliateLedgerPassResult(0, 1, 0));
        AffiliateCommissionEntry held = (await world.EntriesAsync()).Single();
        held.State.Should().Be(AffiliateVocabulary.StateHeld);
        held.HoldReason.Should().Be(AffiliateVocabulary.HoldTaxUnknown);
        held.AmountMinor.Should().Be(0);

        await using InferenceApiDbContext db = world.NewDb();
        AffiliateLedgerService ledger = world.Ledger(db);
        (await ledger.ResolveHeldAsync(partner, held.Id, -1, default)).Outcome.Should().Be(AffiliateResolveOutcome.InvalidNet);
        (await ledger.ResolveHeldAsync(partner, held.Id, 10001, default)).Outcome.Should().Be(AffiliateResolveOutcome.InvalidNet);
        (await ledger.ResolveHeldAsync(partner, Guid.NewGuid(), 8200, default)).Outcome.Should().Be(AffiliateResolveOutcome.NotFound);
        (await ledger.ResolveHeldAsync(Guid.NewGuid(), held.Id, 8200, default)).Outcome.Should().Be(AffiliateResolveOutcome.NotFound);

        AffiliateResolveResult resolved = await ledger.ResolveHeldAsync(partner, held.Id, 8200, default);
        resolved.Outcome.Should().Be(AffiliateResolveOutcome.Resolved);
        resolved.Entry!.State.Should().Be(AffiliateVocabulary.StateCounted);
        resolved.Entry.HoldReason.Should().BeNull();
        resolved.Entry.BaseMinor.Should().Be(8200);
        resolved.Entry.AmountMinor.Should().Be(820);
        resolved.Entry.CountedAt.Should().Be(held.OccurredAt);

        (await ledger.ResolveHeldAsync(partner, held.Id, 8200, default)).Outcome.Should().Be(AffiliateResolveOutcome.NotHeld);
        (await SweepLedgerAsync(world)).Total.Should().Be(0, "a resolved entry is not written again");
    }

    [PostgresFact]
    public async Task Resolved_entry_of_a_paid_period_counts_in_the_current_period()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_held", 10000, null, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await SweepLedgerAsync(world);
        await using (InferenceApiDbContext db = world.NewDb())
        {
            db.AffiliatePayouts.Add(new AffiliatePayout
            {
                Id = Guid.NewGuid(),
                PartnerId = partner,
                PeriodStart = new DateOnly(2026, 7, 1),
                PeriodEnd = new DateOnly(2026, 8, 1),
                CurrencyCode = "EUR",
                AmountMinor = 0,
                Reference = "r",
                PaidAt = new DateOnly(2026, 8, 20),
            });
            await db.SaveChangesAsync();
        }

        AffiliateCommissionEntry held = (await world.EntriesAsync()).Single();
        await using InferenceApiDbContext ledgerDb = world.NewDb();
        AffiliateResolveResult resolved = await world.Ledger(ledgerDb).ResolveHeldAsync(partner, held.Id, 8200, default);

        resolved.Entry!.CountedAt.Should().Be(new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [PostgresFact]
    public async Task Ledger_late_entry_of_a_paid_period_joins_the_first_period_after_it()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await using (InferenceApiDbContext db = world.NewDb())
        {
            db.AffiliatePayouts.Add(new AffiliatePayout
            {
                Id = Guid.NewGuid(),
                PartnerId = partner,
                PeriodStart = new DateOnly(2026, 7, 1),
                PeriodEnd = new DateOnly(2026, 8, 1),
                CurrencyCode = "EUR",
                AmountMinor = 0,
                Reference = "r",
                PaidAt = new DateOnly(2026, 8, 20),
            });
            await db.SaveChangesAsync();
        }

        await world.AddPaymentAsync(org, "txn_late", 10000, 0, new DateTime(2026, 7, 28, 8, 0, 0, DateTimeKind.Utc));
        await SweepLedgerAsync(world);

        (await world.EntriesAsync()).Single().CountedAt.Should().Be(new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [PostgresFact]
    public async Task Ledger_clawback_follows_a_refund_with_the_original_percentage_and_never_exceeds_the_commission()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 1800, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddRefundAsync("adj_1", "txn_1", 5900, 900, new DateTime(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc));
        await world.AddRefundAsync("adj_2", "txn_1", 10000, 1800, new DateTime(2026, 7, 21, 8, 0, 0, DateTimeKind.Utc));
        await world.AddRefundAsync("adj_unknown", "txn_unknown", 500, 0, new DateTime(2026, 7, 22, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Should().Be(new AffiliateLedgerPassResult(1, 0, 2));
        (await SweepLedgerAsync(world)).Total.Should().Be(0);

        List<AffiliateCommissionEntry> clawbacks = (await world.EntriesAsync()).Where(e => e.Kind == AffiliateVocabulary.EntryClawback).ToList();
        clawbacks.Select(c => c.SourceRef).Should().Equal("adj_1", "adj_2");
        clawbacks[0].AmountMinor.Should().Be(-500);
        clawbacks[0].BaseMinor.Should().Be(-5000);
        clawbacks[0].PaymentProviderTransactionId.Should().Be("txn_1");
        clawbacks[0].CommissionBps.Should().Be(1000);
        clawbacks[1].AmountMinor.Should().Be(-320, "the total clawed back stays at the 820 earned");
        clawbacks.Sum(c => c.AmountMinor).Should().BeGreaterThanOrEqualTo(-820);
    }

    [PostgresFact]
    public async Task Ledger_prorates_the_refund_tax_when_the_refund_has_none()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 2000, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddRefundAsync("adj_1", "txn_1", 5000, null, new DateTime(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc));

        await SweepLedgerAsync(world);

        AffiliateCommissionEntry clawback = (await world.EntriesAsync()).Single(e => e.Kind == AffiliateVocabulary.EntryClawback);
        clawback.BaseMinor.Should().Be(-4000);
        clawback.AmountMinor.Should().Be(-400);
    }

    [PostgresFact]
    public async Task Ledger_waits_for_a_held_entry_to_be_resolved_before_clawing_back()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_held", 10000, null, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddRefundAsync("adj_1", "txn_held", 10000, 0, new DateTime(2026, 7, 20, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Should().Be(new AffiliateLedgerPassResult(0, 1, 0));

        AffiliateCommissionEntry held = (await world.EntriesAsync()).Single();
        await using (InferenceApiDbContext db = world.NewDb())
        {
            await world.Ledger(db).ResolveHeldAsync(partner, held.Id, 8200, default);
        }

        (await SweepLedgerAsync(world)).Clawbacks.Should().Be(1);
    }

    [PostgresFact]
    public async Task Ledger_ignores_a_partner_archived_before_the_payment()
    {
        World w = (await World.CreateAsync())!;
        await using World world = w;
        var partner = await world.AddPartnerAsync(partnerArchivedAt: new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc));
        Guid user = await world.AddUserAsync();
        await world.ReferUserAsync(partner.PartnerId, partner.LinkId, user);
        Guid org = await world.AddOrganizationAsync(OrganizationKind.Personal, user, user);
        await world.AddPaymentAsync(org, "txn_1", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_0", 10000, 0, new DateTime(2026, 6, 20, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(1);
        (await world.EntriesAsync()).Single().SourceRef.Should().Be("txn_0");
    }

    [PostgresFact]
    public async Task Referral_is_not_created_when_the_link_or_the_terms_did_not_exist_at_the_signup()
    {
        await using World? w = await World.CreateAsync();
        var lateLink = await w!.AddPartnerAsync(linkCreatedAt: SignupAt.AddDays(1));
        var lateTerms = await w.AddPartnerAsync(termsCreatedAt: SignupAt.AddDays(1));
        var fine = await w.AddPartnerAsync(linkCreatedAt: SignupAt.AddDays(-1), termsCreatedAt: SignupAt.AddDays(-1));
        Guid a = await w.AddUserAsync();
        Guid b = await w.AddUserAsync();
        Guid c = await w.AddUserAsync();
        await w.AddAttributionAsync(a, lateLink.Code, SignupAt.AddDays(-2));
        await w.AddAttributionAsync(b, lateTerms.Code, SignupAt.AddDays(-2));
        await w.AddAttributionAsync(c, fine.Code, SignupAt.AddDays(-2));

        (await SweepReferralsAsync(w)).Should().Be(1);

        (await w.ReferralsAsync()).Single().UserId.Should().Be(c);
    }

    [PostgresFact]
    public async Task Referral_is_not_credited_for_a_signup_inside_an_archived_interval_after_the_restore()
    {
        await using World? w = await World.CreateAsync();
        var partner = await w!.AddPartnerAsync();
        var linkPartner = await w.AddPartnerAsync();
        await using (InferenceApiDbContext db = w.NewDb())
        {
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod
            {
                Id = Guid.NewGuid(),
                PartnerId = partner.PartnerId,
                StartedAt = SignupAt.AddDays(-2),
                EndedAt = SignupAt.AddDays(3),
            });
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod
            {
                Id = Guid.NewGuid(),
                PartnerId = linkPartner.PartnerId,
                LinkId = linkPartner.LinkId,
                StartedAt = SignupAt.AddDays(-2),
                EndedAt = SignupAt.AddDays(3),
            });
            await db.SaveChangesAsync();
        }

        Guid inside = await w.AddUserAsync(createdAt: SignupAt);
        Guid insideLink = await w.AddUserAsync(createdAt: SignupAt);
        Guid after = await w.AddUserAsync(createdAt: SignupAt.AddDays(5));
        await w.AddAttributionAsync(inside, partner.Code, SignupAt.AddDays(-1));
        await w.AddAttributionAsync(insideLink, linkPartner.Code, SignupAt.AddDays(-1));
        await w.AddAttributionAsync(after, partner.Code, SignupAt.AddDays(1));

        (await SweepReferralsAsync(w)).Should().Be(1);

        (await w.ReferralsAsync()).Single().UserId.Should().Be(after);
    }

    [PostgresFact]
    public async Task Ledger_does_not_credit_a_payment_made_inside_an_archived_interval_after_the_restore()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await using (InferenceApiDbContext db = world.NewDb())
        {
            db.AffiliateArchivePeriods.Add(new AffiliateArchivePeriod
            {
                Id = Guid.NewGuid(),
                PartnerId = partner,
                StartedAt = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
                EndedAt = new DateTime(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
        }

        await world.AddPaymentAsync(org, "txn_inside", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_after", 10000, 0, new DateTime(2026, 7, 25, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(1);
        (await world.EntriesAsync()).Single().SourceRef.Should().Be("txn_after");
    }

    [PostgresFact]
    public async Task Ledger_stops_commission_once_the_referred_user_is_a_member_of_the_partner_organization()
    {
        World w = (await World.CreateAsync())!;
        await using World world = w;
        var partner = await world.AddPartnerAsync();
        Guid user = await world.AddUserAsync();
        await world.ReferUserAsync(partner.PartnerId, partner.LinkId, user);
        Guid org = await world.AddOrganizationAsync(OrganizationKind.Personal, user, user);
        await using (InferenceApiDbContext db = world.NewDb())
        {
            db.OrganizationMemberships.Add(new OrganizationMembership
            {
                OrganizationId = partner.OrganizationId,
                UserId = user,
                Role = OrganizationRole.Member,
                CreatedAt = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
        }

        await world.AddPaymentAsync(org, "txn_before", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await world.AddPaymentAsync(org, "txn_after", 10000, 0, new DateTime(2026, 9, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world)).Commissions.Should().Be(1);
        (await world.EntriesAsync()).Single().SourceRef.Should().Be("txn_before");
    }

    [PostgresFact]
    public async Task Ledger_sweep_waits_for_a_payout_that_holds_the_partner_lock()
    {
        World w = (await World.CreateAsync())!;
        await using World world = w;
        var partner = await world.AddPartnerAsync();
        await using InferenceApiDbContext holder = world.NewDb();
        await using AffiliatePartnerScope scope = await AffiliatePartnerScope.BeginAsync(holder, partner.PartnerId, default);

        Task<AffiliateLedgerPassResult> sweep = SweepLedgerAsync(world);
        await Task.Delay(1500);
        sweep.IsCompleted.Should().BeFalse("the sweep must not read state while a payout on the partner is uncommitted");

        await scope.CommitAsync(default);
        (await sweep.WaitAsync(TimeSpan.FromSeconds(30))).Total.Should().Be(0);
    }

    [PostgresFact]
    public async Task Resolving_a_held_entry_waits_for_the_partner_lock()
    {
        var (w, partner, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_held", 10000, null, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await SweepLedgerAsync(world);
        AffiliateCommissionEntry held = (await world.EntriesAsync()).Single();
        await using InferenceApiDbContext holder = world.NewDb();
        await using AffiliatePartnerScope scope = await AffiliatePartnerScope.BeginAsync(holder, partner, default);

        await using InferenceApiDbContext resolverDb = world.NewDb();
        Task<AffiliateResolveResult> resolve = world.Ledger(resolverDb).ResolveHeldAsync(partner, held.Id, 8200, default);
        await Task.Delay(1500);
        resolve.IsCompleted.Should().BeFalse();

        await scope.CommitAsync(default);
        (await resolve.WaitAsync(TimeSpan.FromSeconds(30))).Outcome.Should().Be(AffiliateResolveOutcome.Resolved);
    }

    [PostgresFact]
    public async Task Ledger_sweep_is_idle_when_the_flag_is_off()
    {
        var (w, _, org, _) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));

        (await SweepLedgerAsync(world, enabled: false)).Total.Should().Be(0);
        (await world.EntriesAsync()).Should().BeEmpty();
    }

    [PostgresFact]
    public async Task Account_erasure_keeps_the_referral_and_ledger_and_clears_the_user_link()
    {
        var (w, _, org, user) = await ReferredPersonalOrgAsync();
        await using World world = w;
        await world.AddPaymentAsync(org, "txn_1", 10000, 0, new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc));
        await SweepLedgerAsync(world);

        await using (InferenceApiDbContext db = world.NewDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE organizations SET created_by_user_id = NULL WHERE id = {org}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM organization_memberships WHERE user_id = {user}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM application_users WHERE id = {user}");
        }

        AffiliateReferral referral = (await world.ReferralsAsync()).Single();
        referral.UserId.Should().BeNull();
        (await world.EntriesAsync()).Should().HaveCount(1);
    }
}
