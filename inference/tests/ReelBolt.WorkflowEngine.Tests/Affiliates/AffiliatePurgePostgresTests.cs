#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Amazon.S3;
using Amazon.S3.Model;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Account;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.VectorSearch;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Billing;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public sealed class AffiliatePurgePostgresTests
{
    private static readonly DateTime SignupAt = new(2026, 6, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime RequestedAt = new(2026, 9, 1, 9, 0, 0, DateTimeKind.Utc);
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

            string name = "reelbolt_affpurge_test_" + Guid.NewGuid().ToString("N")[..12];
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
            await using WorkflowEngineDbContext engine = new(
                new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseNpgsql(PostgresTestEnvironment.ForDatabase(baseConnection, name)).Options);
            await engine.GetService<IMigrator>().MigrateAsync();
            return world;
        }

        public InferenceApiDbContext NewDb() => new(_options);

        public async Task<Guid> AddUserAsync(bool deletionRequested)
        {
            await using InferenceApiDbContext db = NewDb();
            Guid id = Guid.NewGuid();
            db.ApplicationUsers.Add(new ApplicationUser
            {
                Id = id,
                Email = $"u-{id:N}@example.test",
                DisplayName = "u",
                CreatedAt = SignupAt,
                EmailVerifiedAt = SignupAt,
                DeletionRequestedAt = deletionRequested ? RequestedAt : null,
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task<Guid> AddOrganizationAsync(OrganizationKind kind, Guid? createdBy, Guid? member)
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

        public async Task<(Guid OrganizationId, Guid PartnerId, Guid LinkId)> AddPartnerAsync(Guid ownerUserId)
        {
            Guid organizationId = await AddOrganizationAsync(OrganizationKind.Team, ownerUserId, ownerUserId);
            await using InferenceApiDbContext db = NewDb();
            Guid partnerId = Guid.NewGuid();
            Guid linkId = Guid.NewGuid();
            db.AffiliatePartners.Add(new AffiliatePartner
            {
                Id = partnerId,
                OrganizationId = organizationId,
                DisplayName = "Partner",
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            });
            db.AffiliatePartnerTerms.Add(new AffiliatePartnerTerms
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                EffectiveFrom = new DateOnly(2026, 1, 1),
                CommissionBps = 1000,
                MonthsPerPeriod = 1,
                AnchorDate = new DateOnly(2026, 1, 1),
                PayoutDelayDays = 15,
                EarnMode = AffiliateVocabulary.EarnRecurring,
                AttributionWindowDays = 30,
            });
            await db.SaveChangesAsync();
            db.MarketingLinks.Add(new MarketingLink
            {
                Id = linkId,
                Code = "p" + partnerId.ToString("N")[..10],
                Channel = "reddit",
                Medium = "social",
                Campaign = "c",
                Placement = "p",
                AffiliatePartnerId = partnerId,
            });
            await db.SaveChangesAsync();
            return (organizationId, partnerId, linkId);
        }

        public async Task ReferUserAsync(Guid partnerId, Guid linkId, Guid userId)
        {
            await using InferenceApiDbContext db = NewDb();
            db.AffiliateReferrals.Add(new AffiliateReferral
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                LinkId = linkId,
                UserId = userId,
                Ordinal = 1,
                FirstTouchAt = SignupAt,
                SignedUpAt = SignupAt,
            });
            await db.SaveChangesAsync();
        }

        public async Task AddPaymentAsync(Guid organizationId)
        {
            await using InferenceApiDbContext db = NewDb();
            db.BillingPayments.Add(new BillingPayment
            {
                Id = Guid.NewGuid(),
                Provider = "paddle",
                ProviderTransactionId = "txn_" + Guid.NewGuid().ToString("N"),
                OrganizationId = organizationId,
                AmountMinor = 12345,
                TaxMinor = 0,
                CurrencyCode = "EUR",
                OccurredAt = new DateTime(2026, 7, 5, 8, 0, 0, DateTimeKind.Utc),
            });
            await db.SaveChangesAsync();
        }

        public async Task SweepLedgerAsync()
        {
            await using InferenceApiDbContext db = NewDb();
            var ledger = new AffiliateLedgerService(db, new Monitor(new AffiliatesOptions { Enabled = true }), new FixedClock(Now));
            await ledger.SweepOnceAsync(default);
        }

        public async Task<AccountPurgeUserResult> PurgeAsync(Guid userId)
        {
            var s3 = new Mock<IAmazonS3>();
            s3.Setup(s => s.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ListObjectsV2Response { S3Objects = [], IsTruncated = false });
            s3.Setup(s => s.DeleteObjectsAsync(It.IsAny<DeleteObjectsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeleteObjectsResponse());
            var vectors = new Mock<IVectorIndexService>();
            vectors.Setup(v => v.DeleteProjectCollectionsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(0);

            var services = new ServiceCollection();
            services.AddDbContext<InferenceApiDbContext>(o => o.UseNpgsql(ConnectionString()));
            services.AddSingleton(s3.Object);
            services.AddSingleton<ITenantContext>(new TenantContext(new HttpContextAccessor()));
            services.AddScoped<IAccountBillingCanceller, AccountBillingCanceller>();
            services.AddSingleton(vectors.Object);
            services.AddSingleton(Mock.Of<IInferenceProviderResolver>());
            services.AddSingleton(Mock.Of<ISpeechSynthesisClientFactory>());
            services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
            using ServiceProvider provider = services.BuildServiceProvider();

            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["MinIO:BucketName"] = "test-bucket", ["Tenancy:Mode"] = "Cloud" }).Build();
            var service = new AccountPurgeService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new AccountOptions { Purge = new AccountPurgeOptions { Enabled = true, GraceDays = 30, PurgeUnverified = true } }),
                configuration,
                NullLogger<AccountPurgeService>.Instance);
            return await service.PurgeUserAsync(userId, Now, CancellationToken.None);
        }

        private string ConnectionString() => PostgresTestEnvironment.ForDatabase(PostgresTestEnvironment.BaseConnectionString()!, _name);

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

    [PostgresFact]
    public async Task Purging_the_owner_of_an_active_partner_is_deferred_and_keeps_the_partner_workspace()
    {
        await using World? world = await World.CreateAsync();
        if (world is null)
        {
            return;
        }

        Guid owner = await world.AddUserAsync(true);
        Guid referred = await world.AddUserAsync(false);
        Guid referredOrg = await world.AddOrganizationAsync(OrganizationKind.Personal, referred, referred);
        var partner = await world.AddPartnerAsync(owner);
        await world.ReferUserAsync(partner.PartnerId, partner.LinkId, referred);
        await world.AddPaymentAsync(referredOrg);
        await world.SweepLedgerAsync();

        AccountPurgeUserResult result = await world.PurgeAsync(owner);

        result.Purged.Should().BeFalse();
        result.Failures.Should().Contain(AffiliatePartnerRetirement.ActivePartnershipCode);
        await using InferenceApiDbContext db = world.NewDb();
        (await db.ApplicationUsers.AnyAsync(u => u.Id == owner)).Should().BeTrue();
        (await db.Organizations.AnyAsync(o => o.Id == partner.OrganizationId)).Should().BeTrue();
        (await db.AffiliatePartners.AnyAsync(p => p.Id == partner.PartnerId)).Should().BeTrue();
    }

    [PostgresFact]
    public async Task Purging_the_owner_of_an_archived_partner_proceeds_and_nulls_the_organization_keeping_the_balance()
    {
        await using World? world = await World.CreateAsync();
        if (world is null)
        {
            return;
        }

        Guid owner = await world.AddUserAsync(true);
        Guid referred = await world.AddUserAsync(false);
        Guid referredOrg = await world.AddOrganizationAsync(OrganizationKind.Personal, referred, referred);
        var partner = await world.AddPartnerAsync(owner);
        await world.ReferUserAsync(partner.PartnerId, partner.LinkId, referred);
        await world.AddPaymentAsync(referredOrg);
        await world.SweepLedgerAsync();
        await using (InferenceApiDbContext archive = world.NewDb())
        {
            (await archive.AffiliatePartners.SingleAsync(p => p.Id == partner.PartnerId)).ArchivedAt = Now;
            await archive.SaveChangesAsync();
        }

        AccountPurgeUserResult result = await world.PurgeAsync(owner);

        result.Purged.Should().BeTrue();
        await using InferenceApiDbContext db = world.NewDb();
        AffiliatePartner kept = await db.AffiliatePartners.SingleAsync(p => p.Id == partner.PartnerId);
        kept.OrganizationId.Should().BeNull();
        kept.DisplayName.Should().Be("Partner");
        (await db.AffiliateCommissionEntries.CountAsync(e => e.PartnerId == partner.PartnerId)).Should().BeGreaterThan(0);
    }

    [PostgresFact]
    public async Task Purging_a_referred_user_nulls_the_referral_user_and_keeps_referral_and_ledger_rows()
    {
        await using World? world = await World.CreateAsync();
        if (world is null)
        {
            return;
        }

        Guid owner = await world.AddUserAsync(false);
        Guid referred = await world.AddUserAsync(true);
        Guid referredOrg = await world.AddOrganizationAsync(OrganizationKind.Personal, referred, referred);
        var partner = await world.AddPartnerAsync(owner);
        await world.ReferUserAsync(partner.PartnerId, partner.LinkId, referred);
        await world.AddPaymentAsync(referredOrg);
        await world.SweepLedgerAsync();
        await using (InferenceApiDbContext before = world.NewDb())
        {
            (await before.AffiliateCommissionEntries.CountAsync(e => e.PartnerId == partner.PartnerId)).Should().BeGreaterThan(0);
        }

        AccountPurgeUserResult result = await world.PurgeAsync(referred);

        result.Purged.Should().BeTrue();
        await using InferenceApiDbContext db = world.NewDb();
        (await db.ApplicationUsers.AnyAsync(u => u.Id == referred)).Should().BeFalse();
        List<AffiliateReferral> referrals = await db.AffiliateReferrals.Where(r => r.PartnerId == partner.PartnerId).ToListAsync();
        referrals.Should().ContainSingle().Which.UserId.Should().BeNull();
        (await db.AffiliateCommissionEntries.CountAsync(e => e.PartnerId == partner.PartnerId)).Should().BeGreaterThan(0);
    }
}
