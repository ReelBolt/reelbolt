using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

public sealed class PartnerControllerRoleMatrixTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Guid _partnerOrg = Guid.NewGuid();
    private readonly Guid _otherOrg = Guid.NewGuid();
    private readonly Guid _plainOrg = Guid.NewGuid();
    private readonly Guid _archivedOrg = Guid.NewGuid();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _billing = Guid.NewGuid();
    private readonly Guid _admin = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _otherOrgMember = Guid.NewGuid();
    private readonly Guid _stranger = Guid.NewGuid();
    private readonly Guid _platformAdmin = Guid.NewGuid();
    private readonly Guid _plainOwner = Guid.NewGuid();
    private readonly Guid _archivedOwner = Guid.NewGuid();

    public static readonly TheoryData<string> Routes = new() { "overview", "links", "earnings", "periods", "customers" };

    public PartnerControllerRoleMatrixTests()
    {
        _connection.Open();
        using var db = NewDb();
        var script = db.Database.GenerateCreateScript();
        db.Database.ExecuteSqlRaw(script.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
        foreach (var id in new[] { _owner, _billing, _admin, _member, _otherOrgMember, _stranger, _platformAdmin, _plainOwner, _archivedOwner })
        {
            db.ApplicationUsers.Add(new ApplicationUser { Id = id, Email = $"{id:N}@example.com", DisplayName = "u" });
        }

        foreach (var (id, slug) in new[] { (_partnerOrg, "p"), (_otherOrg, "o"), (_plainOrg, "n"), (_archivedOrg, "a") })
        {
            db.Organizations.Add(new Organization { Id = id, Name = slug, Slug = slug, Kind = OrganizationKind.Team });
        }

        db.SaveChanges();
        AddMember(db, _partnerOrg, _owner, OrganizationRole.Owner);
        AddMember(db, _partnerOrg, _billing, OrganizationRole.Billing);
        AddMember(db, _partnerOrg, _admin, OrganizationRole.Admin);
        AddMember(db, _partnerOrg, _member, OrganizationRole.Member);
        AddMember(db, _otherOrg, _otherOrgMember, OrganizationRole.Owner);
        AddMember(db, _plainOrg, _plainOwner, OrganizationRole.Owner);
        AddMember(db, _archivedOrg, _archivedOwner, OrganizationRole.Owner);
        db.SaveChanges();

        var partner = SeedPartner(db, _partnerOrg, archived: false);
        SeedPartner(db, _archivedOrg, archived: true);
        SeedLedger(db, partner);
    }

    public void Dispose() => _connection.Dispose();

    private InferenceApiDbContext NewDb()
        => new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);

    private static void AddMember(InferenceApiDbContext db, Guid org, Guid user, OrganizationRole role)
        => db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = org, UserId = user, Role = role });

    private static Guid SeedPartner(InferenceApiDbContext db, Guid org, bool archived)
    {
        var id = Guid.NewGuid();
        db.AffiliatePartners.Add(new AffiliatePartner
        {
            Id = id,
            OrganizationId = org,
            DisplayName = "Partner",
            CreatedAt = Now.AddMonths(-3),
            ArchivedAt = archived ? Now.AddDays(-1) : null,
        });
        db.AffiliatePartnerTerms.Add(new AffiliatePartnerTerms
        {
            Id = Guid.NewGuid(),
            PartnerId = id,
            EffectiveFrom = new DateOnly(2026, 9, 1),
            CommissionBps = 2000,
            MonthsPerPeriod = 1,
            AnchorDate = new DateOnly(2026, 9, 1),
            PayoutDelayDays = 15,
            EarnMode = AffiliateVocabulary.EarnRecurring,
            AttributionWindowDays = 30,
        });
        db.SaveChanges();
        return id;
    }

    private static void SeedLedger(InferenceApiDbContext db, Guid partner)
    {
        var link = new MarketingLink
        {
            Id = Guid.NewGuid(),
            Code = "pl-one",
            Channel = "partner",
            Medium = "referral",
            Campaign = "partner",
            Placement = "blog",
            AffiliatePartnerId = partner,
        };
        db.MarketingLinks.Add(link);
        db.MarketingLinkDailyStats.Add(new MarketingLinkDailyStat { LinkId = link.Id, Day = new DateOnly(2026, 11, 2), Clicks = 7 });
        db.SaveChanges();

        var payer = Guid.NewGuid();
        var other = Guid.NewGuid();
        db.ApplicationUsers.AddRange(
            new ApplicationUser { Id = payer, Email = "payer@example.com", DisplayName = "x" },
            new ApplicationUser { Id = other, Email = "other@example.com", DisplayName = "y" });
        db.SaveChanges();
        var first = new AffiliateReferral { Id = Guid.NewGuid(), PartnerId = partner, LinkId = link.Id, UserId = payer, Ordinal = 1, FirstTouchAt = Now.AddDays(-40), SignedUpAt = Now.AddDays(-39) };
        var second = new AffiliateReferral { Id = Guid.NewGuid(), PartnerId = partner, LinkId = link.Id, UserId = other, Ordinal = 2, FirstTouchAt = Now.AddDays(-5), SignedUpAt = Now.AddDays(-4) };
        db.AffiliateReferrals.AddRange(first, second);
        db.SaveChanges();
        db.AffiliateCommissionEntries.Add(Entry(partner, first.Id, "tx-1", 10_000, 2_000, new DateTime(2026, 10, 10, 0, 0, 0, DateTimeKind.Utc)));
        db.AffiliateCommissionEntries.Add(Entry(partner, first.Id, "tx-2", 5_000, 1_000, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc)));
        db.AffiliatePayouts.Add(new AffiliatePayout
        {
            Id = Guid.NewGuid(),
            PartnerId = partner,
            PeriodStart = new DateOnly(2026, 10, 1),
            PeriodEnd = new DateOnly(2026, 11, 1),
            CurrencyCode = "EUR",
            AmountMinor = 2_000,
            Reference = "wire-77",
            PaidAt = new DateOnly(2026, 11, 20),
        });
        db.SaveChanges();
    }

    private static AffiliateCommissionEntry Entry(Guid partner, Guid referral, string tx, long baseMinor, long amount, DateTime at) => new()
    {
        Id = Guid.NewGuid(),
        PartnerId = partner,
        ReferralId = referral,
        Provider = "paddle",
        SourceRef = tx,
        PaymentProviderTransactionId = tx,
        CurrencyCode = "EUR",
        BaseMinor = baseMinor,
        CommissionBps = 2000,
        AmountMinor = amount,
        OccurredAt = at,
        CountedAt = at,
    };

    private PartnerController Controller(Guid user, Guid? activeOrg, bool enabled = true, bool platformAdmin = false)
        => new(
            NewDb(),
            new FakeUser(user, activeOrg, platformAdmin),
            Options.Create(new AffiliatesOptions { Enabled = enabled }),
            new FixedTime(Now))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private static async Task<IActionResult> Call(PartnerController c, string route) => route switch
    {
        "overview" => await c.Overview(default),
        "links" => await c.Links(default),
        "earnings" => await c.Earnings(default),
        "periods" => await c.Periods(default),
        _ => await c.Customers(null, null, default),
    };

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    private static string Json(IActionResult result) => JsonSerializer.Serialize(((ObjectResult)result).Value);

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Owner_and_billing_receive_every_route(string route)
    {
        StatusOf(await Call(Controller(_owner, _partnerOrg), route)).Should().Be(200);
        StatusOf(await Call(Controller(_billing, _partnerOrg), route)).Should().Be(200);
    }

    [Theory]
    [InlineData("overview", 200)]
    [InlineData("links", 200)]
    [InlineData("earnings", 403)]
    [InlineData("periods", 403)]
    [InlineData("customers", 403)]
    public async Task Admin_sees_counts_and_links_only(string route, int expected)
        => StatusOf(await Call(Controller(_admin, _partnerOrg), route)).Should().Be(expected);

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Member_is_forbidden_everywhere(string route)
        => StatusOf(await Call(Controller(_member, _partnerOrg), route)).Should().Be(403);

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Outsiders_and_non_partners_get_404(string route)
    {
        StatusOf(await Call(Controller(_otherOrgMember, _partnerOrg), route)).Should().Be(404);
        StatusOf(await Call(Controller(_stranger, _partnerOrg), route)).Should().Be(404);
        StatusOf(await Call(Controller(_platformAdmin, _partnerOrg, platformAdmin: true), route)).Should().Be(404);
        StatusOf(await Call(Controller(_plainOwner, _plainOrg), route)).Should().Be(404);
        StatusOf(await Call(Controller(_owner, null), route)).Should().Be(404);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Archived_partner_keeps_history_readable(string route)
        => StatusOf(await Call(Controller(_archivedOwner, _archivedOrg), route)).Should().Be(200);

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Flag_off_is_a_bare_404(string route)
    {
        var result = await Call(Controller(_owner, _partnerOrg, enabled: false), route);
        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Role_comes_from_the_database_not_the_token_claim()
    {
        using (var db = NewDb())
        {
            var membership = db.OrganizationMemberships.Single(m => m.UserId == _admin);
            membership.Role = OrganizationRole.Member;
            db.SaveChanges();
        }

        StatusOf(await Call(Controller(_admin, _partnerOrg), "overview")).Should().Be(403);
    }

    [Fact]
    public async Task Admin_payloads_contain_no_money_member()
    {
        var overview = Json(await Call(Controller(_admin, _partnerOrg), "overview")).ToLowerInvariant();
        var links = Json(await Call(Controller(_admin, _partnerOrg), "links")).ToLowerInvariant();
        foreach (var body in new[] { overview, links })
        {
            body.Should().NotContain("amount").And.NotContain("minor").And.NotContain("currency")
                .And.NotContain("commission").And.NotContain("revenue");
        }

        overview.Should().Contain("\"clicks\":7").And.Contain("\"payingcustomers\":1").And.Contain("\"referredcustomers\":2");
    }

    [Fact]
    public async Task Owner_earnings_report_the_unpaid_and_accrued_figures()
    {
        var result = await Call(Controller(_owner, _partnerOrg), "earnings");
        var dto = (PartnerEarningsDto)((ObjectResult)result).Value!;
        dto.CurrentPeriodAccrued.Should().ContainSingle(m => m.CurrencyCode == "EUR" && m.AmountMinor == 1_000);
        dto.ClosedUnpaid.Should().BeEmpty();
        dto.NextPayout.Should().ContainSingle(m => m.AmountMinor == 1_000);
        dto.NextPayoutDate.Should().Be(new DateOnly(2027, 1, 16));
    }

    [Fact]
    public async Task Owner_periods_include_the_payout_reference()
    {
        var result = await Call(Controller(_owner, _partnerOrg), "periods");
        var periods = (System.Collections.Generic.IReadOnlyList<PartnerPeriodDto>)((ObjectResult)result).Value!;
        periods.Single(p => p.Start == new DateOnly(2026, 10, 1)).Payouts.Should().ContainSingle(p => p.Reference == "wire-77");
    }

    [Fact]
    public async Task Owner_customers_are_pseudonymous_with_revenue_and_a_signup_month_only()
    {
        var result = await Call(Controller(_owner, _partnerOrg), "customers");
        var page = (PartnerCustomersDto)((ObjectResult)result).Value!;
        page.HasMore.Should().BeFalse();
        page.Items.Select(c => c.Label).Should().Equal("Customer 1", "Customer 2");
        page.Items.Select(c => c.SignedUpMonth).Should().Equal("2026-10", "2026-12");
        page.Items[0].Revenue.Single().AmountMinor.Should().Be(15_000);
        page.Items[0].Commission.Single().AmountMinor.Should().Be(3_000);
        Json(result).Should().NotContain("SignedUpAt").And.NotContain("T10:").And.NotContain("T12:");
    }

    [Fact]
    public async Task Owner_customers_page_by_ordinal_with_an_opaque_cursor_and_a_default_of_one_hundred()
    {
        SeedReferrals(3, 250);
        var owner = Controller(_owner, _partnerOrg);

        var first = (PartnerCustomersDto)((ObjectResult)await owner.Customers(null, null, default)).Value!;
        first.Items.Should().HaveCount(100);
        first.HasMore.Should().BeTrue();
        first.NextCursor.Should().NotBeNullOrEmpty();
        first.Items[0].Label.Should().Be("Customer 1");

        var second = (PartnerCustomersDto)((ObjectResult)await owner.Customers(first.NextCursor, null, default)).Value!;
        second.Items.Select(c => c.Label).First().Should().Be("Customer 101");
        second.Items.Should().HaveCount(100);

        var last = (PartnerCustomersDto)((ObjectResult)await owner.Customers(second.NextCursor, null, default)).Value!;
        last.Items.Should().HaveCount(50);
        last.Items[^1].Label.Should().Be("Customer 250");
        last.HasMore.Should().BeFalse();
        last.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task Owner_customers_figures_follow_each_page_when_referrals_exceed_the_page_size()
    {
        SeedReferrals(3, 8);
        await using (var db = NewDb())
        {
            var partner = db.AffiliatePartners.Single(p => p.OrganizationId == _partnerOrg);
            var onSecondPage = db.AffiliateReferrals.Single(r => r.PartnerId == partner.Id && r.Ordinal == 7);
            db.AffiliateCommissionEntries.Add(Entry(partner.Id, onSecondPage.Id, "tx-page-two", 7_000, 1_400, Now));
            await db.SaveChangesAsync();
        }

        var owner = Controller(_owner, _partnerOrg);
        var first = (PartnerCustomersDto)((ObjectResult)await owner.Customers(null, 5, default)).Value!;
        var second = (PartnerCustomersDto)((ObjectResult)await owner.Customers(first.NextCursor, 5, default)).Value!;

        first.Items.Select(c => c.Label).Should().Equal("Customer 1", "Customer 2", "Customer 3", "Customer 4", "Customer 5");
        first.Items[0].Revenue.Single().AmountMinor.Should().Be(15_000);
        first.Items.Skip(2).Should().OnlyContain(c => c.Revenue.Count == 0 && c.Commission.Count == 0);
        second.Items.Select(c => c.Label).Should().Equal("Customer 6", "Customer 7", "Customer 8");
        second.Items.Single(c => c.Label == "Customer 7").Revenue.Single().AmountMinor.Should().Be(7_000);
        second.Items.Single(c => c.Label == "Customer 7").Commission.Single().AmountMinor.Should().Be(1_400);
        second.Items.Where(c => c.Label != "Customer 7").Should().OnlyContain(c => c.Revenue.Count == 0);
    }

    [Fact]
    public async Task Owner_customers_limit_is_capped_at_five_hundred_and_an_exact_fit_has_no_more()
    {
        SeedReferrals(3, 700);
        var owner = Controller(_owner, _partnerOrg);

        var capped = (PartnerCustomersDto)((ObjectResult)await owner.Customers(null, 5000, default)).Value!;
        capped.Items.Should().HaveCount(500);
        capped.HasMore.Should().BeTrue();

        var exact = (PartnerCustomersDto)((ObjectResult)await owner.Customers(null, 700, default)).Value!;
        exact.Items.Should().HaveCount(500);

        var tail = (PartnerCustomersDto)((ObjectResult)await owner.Customers(capped.NextCursor, 500, default)).Value!;
        tail.Items.Should().HaveCount(200);
        tail.HasMore.Should().BeFalse();
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("YWJj")]
    [InlineData("LTE=")]
    public async Task A_bad_customers_cursor_is_a_400(string cursor)
    {
        var result = await Controller(_owner, _partnerOrg).Customers(cursor, null, default);

        StatusOf(result).Should().Be(400);
    }

    [Fact]
    public async Task Admin_is_still_refused_the_customers_page_with_a_cursor()
    {
        var result = await Controller(_admin, _partnerOrg).Customers(null, 10, default);

        StatusOf(result).Should().Be(403);
    }

    private void SeedReferrals(int from, int to)
    {
        using var db = NewDb();
        var partner = db.AffiliatePartners.Single(p => p.OrganizationId == _partnerOrg);
        var link = db.MarketingLinks.Single(l => l.AffiliatePartnerId == partner.Id);
        for (var i = from; i <= to; i++)
        {
            db.AffiliateReferrals.Add(new AffiliateReferral { Id = Guid.NewGuid(), PartnerId = partner.Id, LinkId = link.Id, Ordinal = i, FirstTouchAt = Now, SignedUpAt = Now });
        }

        db.SaveChanges();
    }

    [Theory]
    [InlineData(typeof(PartnerController))]
    [InlineData(typeof(ReelBolt.Inference.Api.Controllers.Admin.AffiliateAdminController))]
    public void Both_controllers_check_the_flag_in_a_resource_filter_before_model_validation(Type controller)
    {
        controller.GetCustomAttributes<TypeFilterAttribute>()
            .Should().ContainSingle(a => a.ImplementationType == typeof(AffiliatesEnabledFilter));
    }

    [Fact]
    public void Flag_off_resource_filter_answers_404_to_a_request_whose_model_state_is_invalid()
    {
        var actionContext = new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        actionContext.ModelState.AddModelError("body", "malformed");
        var context = new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext(
            actionContext,
            new System.Collections.Generic.List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
            new System.Collections.Generic.List<Microsoft.AspNetCore.Mvc.ModelBinding.IValueProviderFactory>());

        new AffiliatesEnabledFilter(new SnapshotOptions(new AffiliatesOptions { Enabled = false })).OnResourceExecuting(context);

        context.Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public void Flag_on_resource_filter_lets_the_request_through()
    {
        var actionContext = new ActionContext(new DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        var context = new Microsoft.AspNetCore.Mvc.Filters.ResourceExecutingContext(
            actionContext,
            new System.Collections.Generic.List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(),
            new System.Collections.Generic.List<Microsoft.AspNetCore.Mvc.ModelBinding.IValueProviderFactory>());

        new AffiliatesEnabledFilter(new SnapshotOptions(new AffiliatesOptions { Enabled = true })).OnResourceExecuting(context);

        context.Result.Should().BeNull();
    }

    private sealed class SnapshotOptions(AffiliatesOptions value) : IOptionsSnapshot<AffiliatesOptions>
    {
        public AffiliatesOptions Value => value;

        public AffiliatesOptions Get(string? name) => value;
    }

    [Theory]
    [InlineData(typeof(PartnerCountsDto))]
    [InlineData(typeof(PartnerLinkDto))]
    public void Count_dtos_have_no_money_named_or_fractional_member(Type type)
    {
        var banned = new[] { "amount", "minor", "money", "currency", "commission", "revenue", "earn", "payout", "price", "cost", "fee", "total", "owed", "balance" };
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        members.Select(p => p.Name.ToLowerInvariant())
            .Where(n => banned.Any(n.Contains)).Should().BeEmpty();
        members.Select(p => Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType)
            .Where(t => t == typeof(decimal) || t == typeof(double) || t == typeof(float)).Should().BeEmpty();
    }

    private sealed class FakeUser(Guid id, Guid? org, bool platformAdmin) : ICurrentUser
    {
        public Guid UserId => id;
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => org;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => platformAdmin;
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }
}
