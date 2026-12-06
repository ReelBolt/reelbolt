#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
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
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Billing;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Tests.Infrastructure;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

[Collection("Postgres")]
[Trait("Category", "Postgres")]
public sealed class AffiliateAccountExportPostgresTests
{
    private static readonly DateTime SignupAt = new(2026, 6, 10, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string ReferralFile = "partner-referral.json";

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

    private sealed class SilentMail : IAccountMailClient
    {
        public Task<bool> SendAsync(AccountMail mail, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _admin;
        private readonly string _name;
        private readonly DbContextOptions<InferenceApiDbContext> _options;
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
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

            string name = "reelbolt_affexport_test_" + Guid.NewGuid().ToString("N")[..12];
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

        public async Task<Guid> AddUserAsync()
        {
            await using InferenceApiDbContext db = NewDb();
            Guid id = Guid.NewGuid();
            db.ApplicationUsers.Add(new ApplicationUser
            {
                Id = id,
                Email = $"u{Interlocked.Increment(ref _sequence)}-{id:N}@example.test",
                DisplayName = "u",
                CreatedAt = SignupAt,
                EmailVerifiedAt = SignupAt,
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

        public async Task<(Guid PartnerId, Guid LinkId, string Code)> AddPartnerAsync(string displayName)
        {
            Guid organizationId = await AddOrganizationAsync(OrganizationKind.Team, null, null);
            await using InferenceApiDbContext db = NewDb();
            Guid partnerId = Guid.NewGuid();
            Guid linkId = Guid.NewGuid();
            string code = "p" + partnerId.ToString("N")[..10];
            db.AffiliatePartners.Add(new AffiliatePartner
            {
                Id = partnerId,
                OrganizationId = organizationId,
                DisplayName = displayName,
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
                Code = code,
                Channel = "reddit",
                Medium = "social",
                Campaign = "c",
                Placement = "p",
                AffiliatePartnerId = partnerId,
            });
            await db.SaveChangesAsync();
            return (partnerId, linkId, code);
        }

        public async Task ReferUserAsync(Guid partnerId, Guid linkId, Guid userId, int ordinal, DateTime signedUpAt)
        {
            await using InferenceApiDbContext db = NewDb();
            db.AffiliateReferrals.Add(new AffiliateReferral
            {
                Id = Guid.NewGuid(),
                PartnerId = partnerId,
                LinkId = linkId,
                UserId = userId,
                Ordinal = ordinal,
                FirstTouchAt = signedUpAt,
                SignedUpAt = signedUpAt,
            });
            await db.SaveChangesAsync();
        }

        public async Task AddPaymentAsync(Guid organizationId, string transactionId, long amount)
        {
            await using InferenceApiDbContext db = NewDb();
            db.BillingPayments.Add(new BillingPayment
            {
                Id = Guid.NewGuid(),
                Provider = "paddle",
                ProviderTransactionId = transactionId,
                OrganizationId = organizationId,
                AmountMinor = amount,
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

        public async Task<string?> ExportReferralJsonAsync(Guid userId)
        {
            _objects.Clear();
            var s3 = new Mock<IAmazonS3>();
            s3.Setup(s => s.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
                .Callback<PutObjectRequest, CancellationToken>((request, _) =>
                {
                    using var buffer = new MemoryStream();
                    request.InputStream.CopyTo(buffer);
                    _objects[request.Key] = buffer.ToArray();
                })
                .ReturnsAsync(new PutObjectResponse());
            var presign = new Mock<IAmazonS3>();
            presign.Setup(s => s.GetPreSignedURLAsync(It.IsAny<GetPreSignedUrlRequest>())).ReturnsAsync("https://store.test/export.zip");

            var services = new ServiceCollection();
            services.AddDbContext<InferenceApiDbContext>(o => o.UseNpgsql(ConnectionString()));
            services.AddSingleton(s3.Object);
            services.AddKeyedSingleton(S3ClientFactory.PresignServiceKey, presign.Object);
            services.AddSingleton<IAccountMailClient>(new SilentMail());
            services.AddSingleton<ITenantContext>(new TenantContext(new HttpContextAccessor()));
            services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
            using ServiceProvider provider = services.BuildServiceProvider();

            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["MinIO:BucketName"] = "test-bucket" }).Build();
            var service = new AccountExportService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new AccountOptions()),
                configuration,
                NullLogger<AccountExportService>.Instance);

            await service.BuildAsync(userId, "user@example.test", "User", default);

            byte[] zip = _objects.Single(o => o.Key.EndsWith(".zip", StringComparison.Ordinal)).Value;
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            ZipArchiveEntry? entry = archive.Entries.SingleOrDefault(e => e.FullName.EndsWith(ReferralFile, StringComparison.Ordinal));
            if (entry is null)
            {
                return null;
            }

            using var reader = new StreamReader(entry.Open());
            return await reader.ReadToEndAsync();
        }

        public async Task<string> AllExportTextAsync(Guid userId)
        {
            await ExportReferralJsonAsync(userId);
            byte[] zip = _objects.Single(o => o.Key.EndsWith(".zip", StringComparison.Ordinal)).Value;
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            var text = new System.Text.StringBuilder();
            foreach (ZipArchiveEntry entry in archive.Entries.Where(e => e.FullName.EndsWith(".json", StringComparison.Ordinal)))
            {
                using var reader = new StreamReader(entry.Open());
                text.AppendLine(await reader.ReadToEndAsync());
            }

            return text.ToString();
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

    private sealed record Scenario(World World, Guid User, Guid Org, Guid Other, Guid OtherOrg, string Code, string OtherCode);

    private static async Task<Scenario?> ArrangeAsync()
    {
        World? world = await World.CreateAsync();
        if (world is null)
        {
            return null;
        }

        Guid user = await world.AddUserAsync();
        Guid other = await world.AddUserAsync();
        Guid org = await world.AddOrganizationAsync(OrganizationKind.Personal, user, user);
        Guid otherOrg = await world.AddOrganizationAsync(OrganizationKind.Personal, other, other);
        var mine = await world.AddPartnerAsync("Mine Partner");
        var theirs = await world.AddPartnerAsync("Their Partner");
        await world.ReferUserAsync(mine.PartnerId, mine.LinkId, user, 1, SignupAt);
        await world.ReferUserAsync(theirs.PartnerId, theirs.LinkId, other, 1, SignupAt.AddDays(3));
        await world.AddPaymentAsync(org, "txn_mine_7771", 12345);
        await world.AddPaymentAsync(otherOrg, "txn_other_8882", 54321);
        await world.SweepLedgerAsync();
        return new Scenario(world, user, org, other, otherOrg, mine.Code, theirs.Code);
    }

    [PostgresFact]
    public async Task Export_contains_the_users_own_referral_with_partner_name_link_code_and_signup_date()
    {
        Scenario? s = await ArrangeAsync();
        if (s is null)
        {
            return;
        }

        await using World world = s.World;
        string? json = await world.ExportReferralJsonAsync(s.User);

        json.Should().NotBeNull();
        using JsonDocument document = JsonDocument.Parse(json!);
        JsonElement referral = document.RootElement.GetProperty("referral");
        referral.GetProperty("partnerDisplayName").GetString().Should().Be("Mine Partner");
        referral.GetProperty("linkCode").GetString().Should().Be(s.Code);
        referral.GetProperty("signedUpAt").GetDateTime().Should().Be(SignupAt);
    }

    [PostgresFact]
    public async Task Export_does_not_contain_another_users_referral()
    {
        Scenario? s = await ArrangeAsync();
        if (s is null)
        {
            return;
        }

        await using World world = s.World;
        string all = await world.AllExportTextAsync(s.User);

        all.Should().NotContain("Their Partner");
        all.Should().NotContain(s.OtherCode);
        all.Should().NotContain(s.Other.ToString());
    }

    [PostgresFact]
    public async Task Export_leaks_no_ledger_amounts_or_other_referrals()
    {
        Scenario? s = await ArrangeAsync();
        if (s is null)
        {
            return;
        }

        await using World world = s.World;
        string? json = await world.ExportReferralJsonAsync(s.User);

        using JsonDocument document = JsonDocument.Parse(json!);
        JsonElement referral = document.RootElement.GetProperty("referral");
        referral.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("partnerDisplayName", "linkCode", "signedUpAt");
        document.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("referral");
        json.Should().NotContain("amount").And.NotContain("commission").And.NotContain("Their Partner").And.NotContain("txn_");
        json.Should().NotContain("1234").And.NotContain("5432");
    }

    [PostgresFact]
    public async Task Account_erasure_nulls_user_id_while_referral_and_ledger_rows_remain()
    {
        Scenario? s = await ArrangeAsync();
        if (s is null)
        {
            return;
        }

        await using World world = s.World;
        await using (InferenceApiDbContext db = world.NewDb())
        {
            (await db.AffiliateCommissionEntries.CountAsync()).Should().BeGreaterThan(0);
        }

        int referralsBefore;
        int ledgerBefore;
        await using (InferenceApiDbContext db = world.NewDb())
        {
            referralsBefore = await db.AffiliateReferrals.CountAsync();
            ledgerBefore = await db.AffiliateCommissionEntries.CountAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE organizations SET created_by_user_id = NULL WHERE id = {s.Org}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM organization_memberships WHERE user_id = {s.User}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM application_users WHERE id = {s.User}");
        }

        await using (InferenceApiDbContext db = world.NewDb())
        {
            (await db.AffiliateReferrals.CountAsync()).Should().Be(referralsBefore);
            (await db.AffiliateCommissionEntries.CountAsync()).Should().Be(ledgerBefore);
            (await db.AffiliateReferrals.CountAsync(r => r.UserId == null)).Should().Be(1);
            (await db.AffiliateReferrals.CountAsync(r => r.UserId == s.User)).Should().Be(0);
            (await db.AffiliateReferrals.CountAsync(r => r.UserId == s.Other)).Should().Be(1);
        }
    }
}
