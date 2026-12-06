using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Affiliates;
using ReelBolt.Inference.Api.Services.Marketing.Links;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Affiliates;
using ReelBolt.Shared.Data.Models.Marketing;
using ReelBolt.Shared.Tenancy;
using Microsoft.Data.Sqlite;
using ReelBolt.WorkflowEngine.Tests.Marketing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Affiliates;

public sealed class AffiliateAdminControllerTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly AffiliateHarness _h = new();
    private readonly Guid _admin;
    private bool _enabled = true;
    private bool _isAdmin = true;

    public AffiliateAdminControllerTests()
    {
        _admin = _h.AddUser("admin@example.test", _h.Now);
    }

    public void Dispose() => _h.Dispose();

    private sealed class FakeUser(Guid id, bool admin) : ICurrentUser
    {
        public Guid UserId => id;
        public string Email => "admin@example.test";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => null;
        public OrganizationRole? OrgRole => null;
        public bool IsPlatformAdmin => admin;
    }

    private sealed class LedgerOptions(AffiliatesOptions value) : IOptionsMonitor<AffiliatesOptions>
    {
        public AffiliatesOptions CurrentValue => value;

        public AffiliatesOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AffiliatesOptions, string?> listener) => null;
    }

    private AffiliateAdminController Controller()
    {
        InferenceApiDbContext db = _h.NewDb();
        AffiliateAdminService service = new(db, new TrackedLinkService(db, _h.Clock), new AffiliateLedgerService(db, new LedgerOptions(new AffiliatesOptions { Enabled = true }), _h.Clock), _h.Clock);
        return new AffiliateAdminController(
            service,
            Options.Create(new AffiliatesOptions { Enabled = _enabled }),
            new FakeUser(_admin, _isAdmin));
    }

    private static AffiliateTermsInput Terms(
        DateOnly? effectiveFrom = null,
        int? bps = 2000,
        int? months = 1,
        DateOnly? anchor = null,
        int? delay = 15,
        string? mode = "recurring",
        int? recurring = 12,
        int? window = 30)
        => new(effectiveFrom, bps, months, anchor ?? new DateOnly(2026, 1, 1), delay, mode, recurring, window);

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Subject.Value, Web);

    private static void ShouldRefuse(IActionResult result, int status, string code)
    {
        ObjectResult refusal = result.Should().BeOfType<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(status);
        JsonSerializer.SerializeToElement(refusal.Value, Web).GetProperty("code").GetString().Should().Be(code);
    }

    private Guid AddOrganization(OrganizationKind kind, string name, DateTime? deletedAt = null)
    {
        using InferenceApiDbContext db = _h.NewDb();
        Guid id = Guid.NewGuid();
        db.Organizations.Add(new Organization { Id = id, Name = name, Slug = name.ToLowerInvariant().Replace(' ', '-') + "-" + id.ToString("N")[..6], Kind = kind, DeletedAt = deletedAt });
        db.SaveChanges();
        return id;
    }

    private async Task<Guid> CreatePartnerAsync(string name = "Acme Media", AffiliateTermsInput? terms = null, string kind = "affiliate")
    {
        Guid org = AddOrganization(OrganizationKind.Team, name);
        IActionResult result = await Controller().CreatePartner(new AffiliatePartnerCreateInput(org, kind, name, terms ?? Terms(new DateOnly(2026, 1, 1))), CancellationToken.None);
        return Json(result).GetProperty("id").GetGuid();
    }

    private List<T> Rows<T>(Func<InferenceApiDbContext, IQueryable<T>> query)
        where T : class
    {
        using InferenceApiDbContext db = _h.NewDb();
        return query(db).AsNoTracking().ToList();
    }

    private (Guid LinkId, Guid ReferralId) AddReferral(Guid partnerId, int ordinal = 1)
    {
        using InferenceApiDbContext db = _h.NewDb();
        MarketingLink link = new() { Id = Guid.NewGuid(), Code = "seed-" + Guid.NewGuid().ToString("N")[..8], Channel = "partner", Medium = "referral", Campaign = "c", Placement = "p", AffiliatePartnerId = partnerId };
        AffiliateReferral referral = new() { Id = Guid.NewGuid(), PartnerId = partnerId, LinkId = link.Id, Ordinal = ordinal, FirstTouchAt = _h.Now, SignedUpAt = _h.Now };
        db.MarketingLinks.Add(link);
        db.AffiliateReferrals.Add(referral);
        db.SaveChanges();
        return (link.Id, referral.Id);
    }

    private Guid AddEntry(Guid partnerId, Guid referralId, long amount, DateTime countedAt, string state = "counted", string currency = "EUR", string kind = "commission", int bps = 2000)
    {
        using InferenceApiDbContext db = _h.NewDb();
        Guid id = Guid.NewGuid();
        db.AffiliateCommissionEntries.Add(new AffiliateCommissionEntry
        {
            Id = id,
            PartnerId = partnerId,
            ReferralId = referralId,
            Kind = kind,
            State = state,
            HoldReason = state == "held" ? "TAX_UNKNOWN" : null,
            Provider = "paddle",
            SourceKind = "payment",
            SourceRef = "txn-" + id.ToString("N"),
            PaymentProviderTransactionId = "txn-" + id.ToString("N"),
            CurrencyCode = currency,
            BaseMinor = amount * 5,
            CommissionBps = bps,
            AmountMinor = amount,
            OccurredAt = countedAt,
            CountedAt = countedAt,
        });
        db.SaveChanges();
        return id;
    }

    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 10, 0, 0, DateTimeKind.Utc);

    private IReadOnlyList<Func<AffiliateAdminController, Task<IActionResult>>> EveryAction()
    {
        Guid id = Guid.NewGuid();
        CancellationToken ct = CancellationToken.None;
        return
        [
            c => c.ListPartners(ct),
            c => c.CreatePartner(new AffiliatePartnerCreateInput(id, "affiliate", "X", Terms()), ct),
            c => c.GetPartner(id, ct),
            c => c.PatchPartner(id, new AffiliatePartnerPatchInput("Y", null, null), ct),
            c => c.SearchOrganizations("a", ct),
            c => c.ListTerms(id, ct),
            c => c.AppendTerms(id, Terms(new DateOnly(2027, 1, 1)), ct),
            c => c.ListLinks(id, ct),
            c => c.CreateLink(id, new AffiliateLinkCreateInput(null, null, null, null), ct),
            c => c.PatchLink(id, id, JsonDocument.Parse("{\"archived\":true}").RootElement.Clone(), ct),
            c => c.ListPeriods(id, ct),
            c => c.ListEntries(id, "2026-09-01", null, ct),
            c => c.RecordPayout(id, "2026-09-01", new AffiliatePayoutInput("EUR", 1, "r", new DateOnly(2026, 10, 1), "d"), ct),
            c => c.ResolveEntry(id, id, new AffiliateResolveRequest(100), ct),
        ];
    }

    [Fact]
    public async Task Flag_off_answers_a_bare_404_to_every_action_even_for_a_non_admin()
    {
        _enabled = false;
        foreach (bool admin in new[] { true, false })
        {
            _isAdmin = admin;
            foreach (Func<AffiliateAdminController, Task<IActionResult>> action in EveryAction())
            {
                IActionResult result = await action(Controller());
                result.Should().BeOfType<NotFoundResult>();
            }
        }

        Rows(d => d.AffiliatePartners).Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_admin_is_forbidden_on_every_action_and_nothing_is_written()
    {
        _isAdmin = false;
        foreach (Func<AffiliateAdminController, Task<IActionResult>> action in EveryAction())
        {
            IActionResult result = await action(Controller());
            result.Should().BeOfType<ForbidResult>();
        }

        Rows(d => d.AffiliatePartners).Should().BeEmpty();
        Rows(d => d.AdminAuditEvents).Should().BeEmpty();
    }

    [Fact]
    public async Task Create_partner_writes_the_partner_its_first_terms_and_an_audit_row()
    {
        Guid org = AddOrganization(OrganizationKind.Team, "Acme Media");

        JsonElement body = Json(await Controller().CreatePartner(
            new AffiliatePartnerCreateInput(org, "reseller", " Acme Media ", Terms(new DateOnly(2026, 1, 1), bps: 1500)), CancellationToken.None));

        body.GetProperty("displayName").GetString().Should().Be("Acme Media");
        body.GetProperty("kind").GetString().Should().Be("reseller");
        body.GetProperty("status").GetString().Should().Be("active");
        body.GetProperty("currentTerms").GetProperty("commissionBps").GetInt32().Should().Be(1500);
        Rows(d => d.AffiliatePartnerTerms).Should().ContainSingle().Which.EffectiveFrom.Should().Be(new DateOnly(2026, 1, 1));
        Rows(d => d.AdminAuditEvents).Should().ContainSingle().Which.Action.Should().Be("affiliate.partner.create");
    }

    [Fact]
    public async Task Create_partner_refuses_unknown_deleted_personal_and_platform_organizations_and_duplicates()
    {
        ShouldRefuse(await Controller().CreatePartner(new AffiliatePartnerCreateInput(Guid.NewGuid(), "affiliate", "X", Terms()), CancellationToken.None), 404, "ORGANIZATION_NOT_FOUND");
        Guid deleted = AddOrganization(OrganizationKind.Team, "Gone", _h.Now);
        ShouldRefuse(await Controller().CreatePartner(new AffiliatePartnerCreateInput(deleted, "affiliate", "X", Terms()), CancellationToken.None), 404, "ORGANIZATION_NOT_FOUND");
        foreach (OrganizationKind kind in new[] { OrganizationKind.Personal, OrganizationKind.Platform })
        {
            Guid org = AddOrganization(kind, "Not team " + kind);
            ShouldRefuse(await Controller().CreatePartner(new AffiliatePartnerCreateInput(org, "affiliate", "X", Terms()), CancellationToken.None), 400, "PARTNER_ORG_KIND");
        }

        Guid team = AddOrganization(OrganizationKind.Team, "Twice");
        Json(await Controller().CreatePartner(new AffiliatePartnerCreateInput(team, "affiliate", "Twice", Terms()), CancellationToken.None));
        ShouldRefuse(await Controller().CreatePartner(new AffiliatePartnerCreateInput(team, "affiliate", "Twice", Terms()), CancellationToken.None), 409, "ALREADY_PARTNER");
        Rows(d => d.AffiliatePartners).Should().ContainSingle();
    }

    [Theory]
    [InlineData("organization", "ORGANIZATION_REQUIRED")]
    [InlineData("kind", "KIND_INVALID")]
    [InlineData("name-empty", "DISPLAY_NAME_INVALID")]
    [InlineData("name-long", "DISPLAY_NAME_INVALID")]
    [InlineData("no-terms", "TERMS_REQUIRED")]
    public async Task Create_partner_validates_its_own_fields(string which, string code)
    {
        Guid org = AddOrganization(OrganizationKind.Team, "V");
        AffiliatePartnerCreateInput input = which switch
        {
            "organization" => new(null, "affiliate", "V", Terms()),
            "kind" => new(org, "agent", "V", Terms()),
            "name-empty" => new(org, "affiliate", "  ", Terms()),
            "name-long" => new(org, "affiliate", new string('a', 81), Terms()),
            _ => new(org, "affiliate", "V", null),
        };

        ShouldRefuse(await Controller().CreatePartner(input, CancellationToken.None), 400, code);
        Rows(d => d.AffiliatePartners).Should().BeEmpty();
    }

    public static IEnumerable<object[]> BadTerms()
    {
        yield return ["COMMISSION_BPS_INVALID", Terms(bps: 10001)];
        yield return ["COMMISSION_BPS_INVALID", Terms(bps: -1)];
        yield return ["COMMISSION_BPS_INVALID", Terms(bps: null)];
        yield return ["MONTHS_PER_PERIOD_INVALID", Terms(months: 2)];
        yield return ["ANCHOR_DATE_INVALID", Terms(anchor: new DateOnly(2026, 1, 29))];
        yield return ["PAYOUT_DELAY_INVALID", Terms(delay: 91)];
        yield return ["PAYOUT_DELAY_INVALID", Terms(delay: -1)];
        yield return ["EARN_MODE_INVALID", Terms(mode: "lifetime")];
        yield return ["RECURRING_MONTHS_INVALID", Terms(mode: "first_payment", recurring: 3)];
        yield return ["RECURRING_MONTHS_INVALID", Terms(mode: "recurring", recurring: 0)];
        yield return ["RECURRING_MONTHS_INVALID", Terms(mode: "recurring", recurring: 121)];
        yield return ["ATTRIBUTION_WINDOW_INVALID", Terms(window: 0)];
        yield return ["ATTRIBUTION_WINDOW_INVALID", Terms(window: 91)];
    }

    [Theory]
    [MemberData(nameof(BadTerms))]
    public async Task Terms_are_validated_on_create_and_on_append(string code, AffiliateTermsInput terms)
    {
        Guid org = AddOrganization(OrganizationKind.Team, "T");
        ShouldRefuse(await Controller().CreatePartner(new AffiliatePartnerCreateInput(org, "affiliate", "T", terms), CancellationToken.None), 400, code);

        Guid partner = await CreatePartnerAsync("Valid");
        ShouldRefuse(await Controller().AppendTerms(partner, terms with { EffectiveFrom = new DateOnly(2027, 1, 1) }, CancellationToken.None), 400, code);
        Rows(d => d.AffiliatePartnerTerms).Should().ContainSingle();
    }

    [Theory]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(31)]
    public async Task Anchor_days_after_the_twenty_eighth_are_refused_on_create_and_on_append(int day)
    {
        DateOnly anchor = new(2026, 1, day);
        Guid org = AddOrganization(OrganizationKind.Team, "Anchor");
        ShouldRefuse(
            await Controller().CreatePartner(new AffiliatePartnerCreateInput(org, "affiliate", "Anchor", Terms(anchor: anchor)), CancellationToken.None),
            400,
            "ANCHOR_DATE_INVALID");

        Guid partner = await CreatePartnerAsync("Valid");
        ShouldRefuse(
            await Controller().AppendTerms(partner, Terms(new DateOnly(2027, 1, 1), anchor: anchor), CancellationToken.None),
            400,
            "ANCHOR_DATE_INVALID");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(28)]
    public async Task Anchor_days_one_and_twenty_eight_are_accepted(int day)
    {
        Guid partner = await CreatePartnerAsync("Edge");
        Json(await Controller().AppendTerms(partner, Terms(new DateOnly(2027, 1, 1), anchor: new DateOnly(2026, 1, day)), CancellationToken.None));
    }

    [Fact]
    public async Task Lifetime_recurring_and_first_payment_terms_are_accepted()
    {
        Guid partner = await CreatePartnerAsync();
        Json(await Controller().AppendTerms(partner, Terms(new DateOnly(2027, 1, 1), mode: "recurring", recurring: null), CancellationToken.None));
        Json(await Controller().AppendTerms(partner, Terms(new DateOnly(2027, 2, 1), mode: "first_payment", recurring: null), CancellationToken.None));
        Rows(d => d.AffiliatePartnerTerms).Should().HaveCount(3);
    }

    [Fact]
    public async Task Appending_terms_refuses_the_past_a_missing_date_and_a_taken_date()
    {
        Guid partner = await CreatePartnerAsync();
        ShouldRefuse(await Controller().AppendTerms(partner, Terms(new DateOnly(2026, 10, 11)), CancellationToken.None), 400, "EFFECTIVE_FROM_PAST");
        ShouldRefuse(await Controller().AppendTerms(partner, Terms(null), CancellationToken.None), 400, "EFFECTIVE_FROM_INVALID");
        Json(await Controller().AppendTerms(partner, Terms(new DateOnly(2026, 10, 12), bps: 3000), CancellationToken.None));
        ShouldRefuse(await Controller().AppendTerms(partner, Terms(new DateOnly(2026, 10, 12), bps: 100), CancellationToken.None), 409, "TERMS_DATE_TAKEN");
        ShouldRefuse(await Controller().AppendTerms(Guid.NewGuid(), Terms(new DateOnly(2027, 1, 1)), CancellationToken.None), 404, "PARTNER_NOT_FOUND");

        JsonElement history = Json(await Controller().ListTerms(partner, CancellationToken.None)).GetProperty("items");
        history.GetArrayLength().Should().Be(2);
        history[0].GetProperty("commissionBps").GetInt32().Should().Be(3000);
        Json(await Controller().GetPartner(partner, CancellationToken.None)).GetProperty("currentTerms").GetProperty("commissionBps").GetInt32().Should().Be(3000);
    }

    [Fact]
    public async Task Patch_partner_renames_archives_and_unarchives_and_refuses_bad_values()
    {
        Guid partner = await CreatePartnerAsync();

        JsonElement archived = Json(await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput("New Name", "reseller", true), CancellationToken.None));
        archived.GetProperty("status").GetString().Should().Be("archived");
        archived.GetProperty("displayName").GetString().Should().Be("New Name");
        archived.GetProperty("kind").GetString().Should().Be("reseller");
        Json(await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, false), CancellationToken.None))
            .GetProperty("status").GetString().Should().Be("active");

        ShouldRefuse(await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, "x", null), CancellationToken.None), 400, "KIND_INVALID");
        ShouldRefuse(await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput("", null, null), CancellationToken.None), 400, "DISPLAY_NAME_INVALID");
        ShouldRefuse(await Controller().PatchPartner(Guid.NewGuid(), new AffiliatePartnerPatchInput("A", null, null), CancellationToken.None), 404, "PARTNER_NOT_FOUND");
        Rows(d => d.AffiliatePartners).Single().DisplayName.Should().Be("New Name");
    }

    [Fact]
    public async Task Organization_search_lists_only_live_team_organizations_and_marks_partners()
    {
        AddOrganization(OrganizationKind.Team, "Zed Studio");
        AddOrganization(OrganizationKind.Personal, "Zed Personal");
        AddOrganization(OrganizationKind.Team, "Zed Gone", _h.Now);
        await CreatePartnerAsync("Zed Partner");

        JsonElement items = Json(await Controller().SearchOrganizations("ZED", CancellationToken.None)).GetProperty("items");

        items.EnumerateArray().Select(i => i.GetProperty("name").GetString()).Should().Equal("Zed Partner", "Zed Studio");
        items.EnumerateArray().Single(i => i.GetProperty("name").GetString() == "Zed Partner").GetProperty("isPartner").GetBoolean().Should().BeTrue();
        items[0].TryGetProperty("members", out _).Should().BeFalse();
        ShouldRefuse(await Controller().SearchOrganizations("  ", CancellationToken.None), 400, "QUERY_REQUIRED");
    }

    [Fact]
    public async Task Creating_a_link_makes_a_partner_referral_link_with_a_generated_or_given_code()
    {
        Guid partner = await CreatePartnerAsync("Acme Media & Co!");

        JsonElement generated = Json(await Controller().CreateLink(partner, new AffiliateLinkCreateInput(null, null, null, null), CancellationToken.None));
        JsonElement given = Json(await Controller().CreateLink(partner, new AffiliateLinkCreateInput("acme-launch", "Newsletter", "/for/creators", "creator"), CancellationToken.None));

        generated.GetProperty("code").GetString().Should().MatchRegex("^[a-z0-9]{8}$");
        given.GetProperty("code").GetString().Should().Be("acme-launch");
        given.GetProperty("shortPath").GetString().Should().Be("/l/acme-launch");
        List<MarketingLink> rows = Rows(d => d.MarketingLinks);
        rows.Should().HaveCount(2).And.OnlyContain(l => l.AffiliatePartnerId == partner && l.Channel == "partner" && l.Medium == "referral" && l.Campaign == "acme-media-co");
        rows.Single(l => l.Code == "acme-launch").Persona.Should().Be("creator");
        rows.Single(l => l.Code != "acme-launch").Persona.Should().Be("other");
        Json(await Controller().ListLinks(partner, CancellationToken.None)).GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Creating_a_link_refuses_a_taken_code_a_bad_field_an_archived_partner_and_an_unknown_partner()
    {
        Guid partner = await CreatePartnerAsync();
        Json(await Controller().CreateLink(partner, new AffiliateLinkCreateInput("taken-1", null, null, null), CancellationToken.None));

        ShouldRefuse(await Controller().CreateLink(partner, new AffiliateLinkCreateInput("taken-1", null, null, null), CancellationToken.None), 409, "link_code_taken");
        ShouldRefuse(await Controller().CreateLink(partner, new AffiliateLinkCreateInput("Bad Code!", null, null, null), CancellationToken.None), 400, "code_invalid");
        ShouldRefuse(await Controller().CreateLink(partner, new AffiliateLinkCreateInput(null, null, "https://evil.test", null), CancellationToken.None), 400, "destination_path_invalid");
        ShouldRefuse(await Controller().CreateLink(partner, new AffiliateLinkCreateInput(null, null, null, "wizard"), CancellationToken.None), 400, "persona_invalid");
        ShouldRefuse(await Controller().CreateLink(Guid.NewGuid(), new AffiliateLinkCreateInput(null, null, null, null), CancellationToken.None), 404, "PARTNER_NOT_FOUND");
        Json(await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None));
        ShouldRefuse(await Controller().CreateLink(partner, new AffiliateLinkCreateInput(null, null, null, null), CancellationToken.None), 409, "PARTNER_ARCHIVED");
        Rows(d => d.MarketingLinks).Should().ContainSingle();
    }

    [Fact]
    public async Task Patching_a_link_edits_only_archived_placement_and_destination_and_only_for_the_partners_own_links()
    {
        Guid partner = await CreatePartnerAsync();
        Guid other = await CreatePartnerAsync("Other Partner");
        Guid linkId = Json(await Controller().CreateLink(partner, new AffiliateLinkCreateInput("own-link", null, null, null), CancellationToken.None)).GetProperty("id").GetGuid();
        Guid foreignId = Json(await Controller().CreateLink(other, new AffiliateLinkCreateInput("their-link", null, null, null), CancellationToken.None)).GetProperty("id").GetGuid();
        Guid plainId = Guid.NewGuid();
        using (InferenceApiDbContext db = _h.NewDb())
        {
            db.MarketingLinks.Add(new MarketingLink { Id = plainId, Code = "plain-link", Channel = "hackernews", Medium = "community", Campaign = "c", Placement = "p" });
            db.SaveChanges();
        }

        JsonElement ok = Json(await Controller().PatchLink(partner, linkId, Parse("{\"archived\":true,\"placement\":\"Footer\",\"destinationPath\":\"/pricing\"}"), CancellationToken.None));

        ok.GetProperty("placement").GetString().Should().Be("Footer");
        ok.GetProperty("destinationPath").GetString().Should().Be("/pricing");
        ok.GetProperty("archivedAt").ValueKind.Should().Be(JsonValueKind.String);
        foreach (string field in new[] { "code", "channel", "medium", "campaign", "persona", "costMinor", "affiliatePartnerId" })
            ShouldRefuse(await Controller().PatchLink(partner, linkId, Parse("{\"" + field + "\":\"x\"}"), CancellationToken.None), 400, "field_not_editable");
        ShouldRefuse(await Controller().PatchLink(partner, linkId, Parse("{\"placement\":\"\"}"), CancellationToken.None), 400, "placement_invalid");
        ShouldRefuse(await Controller().PatchLink(partner, linkId, Parse("[]"), CancellationToken.None), 400, "invalid_body");
        ShouldRefuse(await Controller().PatchLink(partner, foreignId, Parse("{\"archived\":true}"), CancellationToken.None), 404, "LINK_NOT_FOUND");
        ShouldRefuse(await Controller().PatchLink(partner, plainId, Parse("{\"archived\":true}"), CancellationToken.None), 404, "LINK_NOT_FOUND");
        Rows(d => d.MarketingLinks).Single(l => l.Id == foreignId).ArchivedAt.Should().BeNull();
        Rows(d => d.MarketingLinks).Single(l => l.Id == plainId).ArchivedAt.Should().BeNull();
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task Link_listing_counts_clicks_signups_and_paying_customers()
    {
        Guid partner = await CreatePartnerAsync();
        (Guid linkId, Guid referral) = AddReferral(partner, 1);
        AddReferral(partner, 2);
        using (InferenceApiDbContext db = _h.NewDb())
        {
            db.MarketingLinkDailyStats.Add(new MarketingLinkDailyStat { LinkId = linkId, Day = new DateOnly(2026, 10, 1), Clicks = 7 });
            db.SaveChanges();
        }

        AddEntry(partner, referral, 100, Utc(2026, 9, 5));
        AddEntry(partner, referral, 50, Utc(2026, 9, 6));

        JsonElement link = Json(await Controller().ListLinks(partner, CancellationToken.None)).GetProperty("items").EnumerateArray().Single(l => l.GetProperty("id").GetGuid() == linkId);

        link.GetProperty("clicks").GetInt64().Should().Be(7);
        link.GetProperty("signups").GetInt32().Should().Be(1);
        link.GetProperty("payingCustomers").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Periods_are_computed_with_totals_per_currency_state_due_date_and_carry()
    {
        Guid partner = await CreatePartnerAsync();
        (_, Guid referral) = AddReferral(partner);
        AddEntry(partner, referral, -500, Utc(2026, 8, 10));
        AddEntry(partner, referral, 1000, Utc(2026, 9, 10));
        AddEntry(partner, referral, 300, Utc(2026, 9, 11), currency: "USD");
        AddEntry(partner, referral, 999, Utc(2026, 9, 12), state: "held");
        AddEntry(partner, referral, 70, Utc(2026, 10, 3));

        JsonElement periods = Json(await Controller().ListPeriods(partner, CancellationToken.None)).GetProperty("items");

        JsonElement september = periods.EnumerateArray().Single(p => p.GetProperty("start").GetString() == "2026-09-01");
        september.GetProperty("state").GetString().Should().Be("closed");
        september.GetProperty("dueDate").GetString().Should().Be("2026-10-16");
        JsonElement eur = september.GetProperty("currencies").EnumerateArray().Single(c => c.GetProperty("currencyCode").GetString() == "EUR");
        eur.GetProperty("totalMinor").GetInt64().Should().Be(1000);
        eur.GetProperty("carryInMinor").GetInt64().Should().Be(-500);
        eur.GetProperty("payableMinor").GetInt64().Should().Be(500);
        eur.GetProperty("entryCount").GetInt32().Should().Be(1);
        september.GetProperty("currencies").EnumerateArray().Single(c => c.GetProperty("currencyCode").GetString() == "USD").GetProperty("payableMinor").GetInt64().Should().Be(300);
        JsonElement august = periods.EnumerateArray().Single(p => p.GetProperty("start").GetString() == "2026-08-01");
        august.GetProperty("currencies")[0].GetProperty("payableMinor").GetInt64().Should().Be(0);
        periods[0].GetProperty("start").GetString().Should().Be("2026-10-01");
        periods[0].GetProperty("state").GetString().Should().Be("open");
        periods[0].GetProperty("currencies").EnumerateArray().Single(c => c.GetProperty("currencyCode").GetString() == "EUR").GetProperty("carryInMinor").GetInt64().Should().Be(0);

        Json(await Controller().GetPartner(partner, CancellationToken.None)).GetProperty("owedNow").EnumerateArray()
            .Select(m => (m.GetProperty("currencyCode").GetString(), m.GetProperty("amountMinor").GetInt64()))
            .Should().Equal(("EUR", 500L), ("USD", 300L));
    }

    [Fact]
    public async Task Entries_of_a_period_are_pseudonymous_paged_and_include_held_rows()
    {
        Guid partner = await CreatePartnerAsync();
        (_, Guid referral) = AddReferral(partner, 7);
        for (int i = 0; i < 51; i++) AddEntry(partner, referral, 10 + i, Utc(2026, 9, 2).AddMinutes(i));
        Guid held = AddEntry(partner, referral, 0, Utc(2026, 9, 30), state: "held");
        AddEntry(partner, referral, 5, Utc(2026, 10, 2));

        JsonElement first = Json(await Controller().ListEntries(partner, "2026-09-01", null, CancellationToken.None));
        string cursor = first.GetProperty("nextCursor").GetString()!;
        JsonElement second = Json(await Controller().ListEntries(partner, "2026-09-01", cursor, CancellationToken.None));

        first.GetProperty("items").GetArrayLength().Should().Be(50);
        second.GetProperty("items").GetArrayLength().Should().Be(2);
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        first.GetProperty("items")[0].GetProperty("customerLabel").GetString().Should().Be("Customer 7");
        second.GetProperty("items").EnumerateArray().Should().Contain(e => e.GetProperty("id").GetGuid() == held && e.GetProperty("state").GetString() == "held");
        first.GetRawText().Should().NotContain("userId").And.NotContain("email");
        ShouldRefuse(await Controller().ListEntries(partner, "2026-09-01", "abc", CancellationToken.None), 400, "CURSOR_INVALID");
        ShouldRefuse(await Controller().ListEntries(partner, "09/01/2026", null, CancellationToken.None), 400, "PERIOD_START_INVALID");
        ShouldRefuse(await Controller().ListEntries(partner, "2026-09-02", null, CancellationToken.None), 404, "PERIOD_NOT_FOUND");
    }

    private async Task<(Guid Partner, string Digest)> ClosedPeriodAsync()
    {
        Guid partner = await CreatePartnerAsync();
        (_, Guid referral) = AddReferral(partner);
        AddEntry(partner, referral, 1000, Utc(2026, 9, 10));
        JsonElement september = Json(await Controller().ListPeriods(partner, CancellationToken.None)).GetProperty("items").EnumerateArray().Single(p => p.GetProperty("start").GetString() == "2026-09-01");
        return (partner, september.GetProperty("currencies")[0].GetProperty("totalDigest").GetString()!);
    }

    private static AffiliatePayoutInput Payout(long amount, string digest, string currency = "EUR", string reference = "wire-1")
        => new(currency, amount, reference, new DateOnly(2026, 10, 12), digest);

    [Fact]
    public async Task Recording_a_payout_stores_it_marks_the_period_paid_and_refuses_a_second_record()
    {
        (Guid partner, string digest) = await ClosedPeriodAsync();

        JsonElement recorded = Json(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest), CancellationToken.None));

        recorded.GetProperty("amountMinor").GetInt64().Should().Be(1000);
        AffiliatePayout row = Rows(d => d.AffiliatePayouts).Should().ContainSingle().Subject;
        row.PeriodStart.Should().Be(new DateOnly(2026, 9, 1));
        row.PeriodEnd.Should().Be(new DateOnly(2026, 10, 1));
        row.RecordedByUserId.Should().Be(_admin);
        Json(await Controller().ListPeriods(partner, CancellationToken.None)).GetProperty("items").EnumerateArray()
            .Single(p => p.GetProperty("start").GetString() == "2026-09-01").GetProperty("state").GetString().Should().Be("paid");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest), CancellationToken.None), 409, "ALREADY_PAID");
        Rows(d => d.AffiliatePayouts).Should().ContainSingle();
        Rows(d => d.AdminAuditEvents).Should().Contain(e => e.Action == "affiliate.payout.record");
    }

    [Fact]
    public async Task A_payout_with_a_wrong_amount_or_a_digest_that_no_longer_matches_is_a_stale_total()
    {
        (Guid partner, string digest) = await ClosedPeriodAsync();

        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(999, digest), CancellationToken.None), 409, "STALE_TOTAL");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, "deadbeef"), CancellationToken.None), 409, "STALE_TOTAL");
        (_, Guid referral) = (0, Rows(d => d.AffiliateReferrals).Single().Id);
        AddEntry(partner, referral, 0, Utc(2026, 9, 20));
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest), CancellationToken.None), 409, "STALE_TOTAL");
        Rows(d => d.AffiliatePayouts).Should().BeEmpty();
    }

    [Fact]
    public async Task A_payout_is_validated_and_needs_an_ended_period_with_something_to_pay()
    {
        (Guid partner, string digest) = await ClosedPeriodAsync();
        CancellationToken ct = CancellationToken.None;

        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest, currency: "eur"), ct), 400, "CURRENCY_INVALID");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(-1, digest), ct), 400, "AMOUNT_INVALID");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest, reference: " "), ct), 400, "REFERENCE_INVALID");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest, reference: new string('r', 201)), ct), 400, "REFERENCE_INVALID");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest) with { PaidAt = null }, ct), 400, "PAID_AT_INVALID");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, " "), ct), 400, "TOTAL_DIGEST_REQUIRED");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-10-01", Payout(0, digest), ct), 400, "PERIOD_NOT_ENDED");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest, currency: "USD"), ct), 400, "NOTHING_TO_PAY");
        ShouldRefuse(await Controller().RecordPayout(partner, "2026-09-05", Payout(1000, digest), ct), 404, "PERIOD_NOT_FOUND");
        ShouldRefuse(await Controller().RecordPayout(partner, "nope", Payout(1000, digest), ct), 400, "PERIOD_START_INVALID");
        ShouldRefuse(await Controller().RecordPayout(Guid.NewGuid(), "2026-09-01", Payout(1000, digest), ct), 404, "PARTNER_NOT_FOUND");
        Rows(d => d.AffiliatePayouts).Should().BeEmpty();
    }

    [Fact]
    public async Task A_negative_period_is_recorded_as_a_zero_payout()
    {
        Guid partner = await CreatePartnerAsync();
        (_, Guid referral) = AddReferral(partner);
        AddEntry(partner, referral, -400, Utc(2026, 9, 10), kind: "clawback");
        string digest = Json(await Controller().ListPeriods(partner, CancellationToken.None)).GetProperty("items").EnumerateArray()
            .Single(p => p.GetProperty("start").GetString() == "2026-09-01").GetProperty("currencies")[0].GetProperty("totalDigest").GetString()!;

        Json(await Controller().RecordPayout(partner, "2026-09-01", Payout(0, digest), CancellationToken.None));

        Rows(d => d.AffiliatePayouts).Single().AmountMinor.Should().Be(0);
    }

    [Fact]
    public async Task Create_partner_refuses_a_first_effective_from_in_the_future()
    {
        Guid org = AddOrganization(OrganizationKind.Team, "Acme Media");

        ShouldRefuse(
            await Controller().CreatePartner(new AffiliatePartnerCreateInput(org, "affiliate", "Acme", Terms(new DateOnly(2026, 10, 13))), CancellationToken.None),
            400,
            "EFFECTIVE_FROM_FUTURE");
        Rows(d => d.AffiliatePartners).Should().BeEmpty();
        Rows(d => d.AffiliatePartnerTerms).Should().BeEmpty();
    }

    [Fact]
    public async Task Archiving_and_restoring_a_partner_keeps_the_archived_interval()
    {
        Guid partner = await CreatePartnerAsync();
        DateTime archivedAt = _h.Now;
        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None);
        _h.Clock.Advance(TimeSpan.FromDays(3));
        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, false), CancellationToken.None);

        AffiliateArchivePeriod interval = Rows(d => d.AffiliateArchivePeriods).Should().ContainSingle().Subject;
        interval.PartnerId.Should().Be(partner);
        interval.LinkId.Should().BeNull();
        interval.StartedAt.Should().Be(archivedAt);
        interval.EndedAt.Should().Be(archivedAt.AddDays(3));
        Rows(d => d.AffiliatePartners).Single().ArchivedAt.Should().BeNull();
        interval.Covers(archivedAt.AddDays(1)).Should().BeTrue();
        interval.Covers(archivedAt.AddDays(4)).Should().BeFalse();
    }

    [Fact]
    public async Task Archiving_and_restoring_a_link_keeps_the_archived_interval()
    {
        Guid partner = await CreatePartnerAsync();
        (Guid link, _) = AddReferral(partner);
        await Controller().PatchLink(partner, link, JsonDocument.Parse("{\"archived\":true}").RootElement.Clone(), CancellationToken.None);
        _h.Clock.Advance(TimeSpan.FromDays(2));
        await Controller().PatchLink(partner, link, JsonDocument.Parse("{\"archived\":false}").RootElement.Clone(), CancellationToken.None);

        AffiliateArchivePeriod interval = Rows(d => d.AffiliateArchivePeriods).Should().ContainSingle().Subject;
        interval.LinkId.Should().Be(link);
        interval.EndedAt.Should().NotBeNull();
        Rows(d => d.MarketingLinks).Single(l => l.Id == link).ArchivedAt.Should().BeNull();
        Rows(d => d.AdminAuditEvents).Count(e => e.Action == "affiliate.link.update").Should().Be(2);
    }

    [Fact]
    public async Task An_active_partner_blocks_the_purge_of_its_workspace_and_an_archived_one_does_not()
    {
        Guid partner = await CreatePartnerAsync();
        Guid organization = Rows(d => d.AffiliatePartners).Single().OrganizationId!.Value;
        await using InferenceApiDbContext db = _h.NewDb();

        (await AffiliatePartnerRetirement.HasActivePartnershipAsync(db, organization, CancellationToken.None)).Should().BeTrue();
        (await AffiliatePartnerRetirement.HasActivePartnershipAsync(db, Guid.NewGuid(), CancellationToken.None)).Should().BeFalse();

        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None);
        await using InferenceApiDbContext after = _h.NewDb();
        (await AffiliatePartnerRetirement.HasActivePartnershipAsync(after, organization, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task Detaching_an_archived_partner_workspace_nulls_the_organization_and_keeps_balance_payouts_and_resolution()
    {
        (Guid partner, string digest) = await ClosedPeriodAsync();
        Guid heldReferral = AddReferral(partner, 2).ReferralId;
        Guid held = AddEntry(partner, heldReferral, 0, Utc(2026, 9, 10), state: "held");
        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None);
        Guid organization = Rows(d => d.AffiliatePartners).Single().OrganizationId!.Value;
        await using (InferenceApiDbContext db = _h.NewDb())
        {
            await AffiliatePartnerRetirement.DetachOrganizationsAsync(db, [organization], CancellationToken.None);
            await db.SaveChangesAsync();
        }

        Rows(d => d.AffiliatePartners).Single().OrganizationId.Should().BeNull();
        JsonElement dto = Json(await Controller().GetPartner(partner, CancellationToken.None));
        dto.GetProperty("organizationId").ValueKind.Should().Be(JsonValueKind.Null);
        dto.GetProperty("organizationName").ValueKind.Should().Be(JsonValueKind.Null);
        dto.GetProperty("displayName").GetString().Should().NotBeEmpty();
        dto.GetProperty("owedNow").GetArrayLength().Should().BeGreaterThan(0);
        await Controller().RecordPayout(partner, "2026-09-01", Payout(1000, digest), CancellationToken.None);
        Rows(d => d.AffiliatePayouts).Should().ContainSingle();
    }

    [Fact]
    public async Task An_archived_partner_without_a_workspace_cannot_be_unarchived()
    {
        Guid partner = await CreatePartnerAsync();
        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None);
        await using (InferenceApiDbContext db = _h.NewDb())
        {
            db.AffiliatePartners.Single().OrganizationId = null;
            await db.SaveChangesAsync();
        }

        IActionResult result = await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, false), CancellationToken.None);

        ShouldRefuse(result, 409, "PARTNER_WORKSPACE_REMOVED");
        Rows(d => d.AffiliatePartners).Single().ArchivedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task An_archived_partner_whose_workspace_was_soft_deleted_cannot_be_unarchived()
    {
        Guid partner = await CreatePartnerAsync();
        await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, true), CancellationToken.None);
        await using (InferenceApiDbContext db = _h.NewDb())
        {
            db.Organizations.Single(o => o.Id == db.AffiliatePartners.Single().OrganizationId).DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        IActionResult result = await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput(null, null, false), CancellationToken.None);

        ShouldRefuse(result, 409, "PARTNER_WORKSPACE_REMOVED");
        Rows(d => d.AffiliatePartners).Single().ArchivedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task The_partner_view_flags_a_soft_deleted_workspace_as_removed()
    {
        Guid partner = await CreatePartnerAsync();
        await using (InferenceApiDbContext db = _h.NewDb())
        {
            db.Organizations.Single(o => o.Id == db.AffiliatePartners.Single().OrganizationId).DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        IActionResult result = await Controller().PatchPartner(partner, new AffiliatePartnerPatchInput("Renamed", null, null), CancellationToken.None);

        Json(result).GetProperty("workspaceRemoved").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Resolving_a_held_entry_writes_the_audit_row_with_the_change()
    {
        Guid partner = await CreatePartnerAsync();
        (_, Guid referral) = AddReferral(partner);
        Guid held = AddEntry(partner, referral, 0, Utc(2026, 9, 10), state: "held");

        await Controller().ResolveEntry(partner, held, new AffiliateResolveRequest(5000), CancellationToken.None);

        Rows(d => d.AffiliateCommissionEntries).Single(e => e.Id == held).State.Should().Be("counted");
        Rows(d => d.AdminAuditEvents).Should().ContainSingle(e => e.Action == "affiliate.entry.resolve");
    }

    [Fact]
    public async Task Resolving_a_held_entry_counts_it_with_the_percentage_in_effect_and_refuses_everything_else()
    {
        Guid partner = await CreatePartnerAsync(terms: Terms(new DateOnly(2026, 1, 1), bps: 1250));
        (_, Guid referral) = AddReferral(partner);
        Guid held = AddEntry(partner, referral, 0, Utc(2026, 9, 10), state: "held", bps: 1250);
        Guid counted = AddEntry(partner, referral, 10, Utc(2026, 9, 11));
        CancellationToken ct = CancellationToken.None;

        ShouldRefuse(await Controller().ResolveEntry(partner, held, new AffiliateResolveRequest(0), ct), 400, "NET_INVALID");
        ShouldRefuse(await Controller().ResolveEntry(partner, held, new AffiliateResolveRequest(null), ct), 400, "NET_INVALID");
        ShouldRefuse(await Controller().ResolveEntry(partner, counted, new AffiliateResolveRequest(1000), ct), 409, "ENTRY_NOT_HELD");
        ShouldRefuse(await Controller().ResolveEntry(partner, Guid.NewGuid(), new AffiliateResolveRequest(1000), ct), 404, "ENTRY_NOT_FOUND");
        ShouldRefuse(await Controller().ResolveEntry(Guid.NewGuid(), held, new AffiliateResolveRequest(1000), ct), 404, "PARTNER_NOT_FOUND");
        Rows(d => d.AffiliateCommissionEntries).Single(e => e.Id == held).State.Should().Be("held");

        JsonElement resolved = Json(await Controller().ResolveEntry(partner, held, new AffiliateResolveRequest(10000), ct));

        resolved.GetProperty("state").GetString().Should().Be("counted");
        resolved.GetProperty("amountMinor").GetInt64().Should().Be(1250);
        AffiliateCommissionEntry row = Rows(d => d.AffiliateCommissionEntries).Single(e => e.Id == held);
        row.HoldReason.Should().BeNull();
        row.BaseMinor.Should().Be(10000);
        row.CommissionBps.Should().Be(1250);
        Rows(d => d.AdminAuditEvents).Should().Contain(e => e.Action == "affiliate.entry.resolve");
    }

    [Fact]
    public async Task Resolving_an_entry_of_another_partner_is_not_found()
    {
        Guid partner = await CreatePartnerAsync();
        Guid other = await CreatePartnerAsync("Other");
        (_, Guid referral) = AddReferral(other);
        Guid held = AddEntry(other, referral, 0, Utc(2026, 9, 10), state: "held", bps: 1250);

        ShouldRefuse(await Controller().ResolveEntry(partner, held, new AffiliateResolveRequest(1000), CancellationToken.None), 404, "ENTRY_NOT_FOUND");
    }
}

internal sealed class AffiliateHarness : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public AffiliateHarness()
    {
        _connection.Open();
        using InferenceApiDbContext db = NewDb();
        db.Database.EnsureCreated();
    }

    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 10, 12, 9, 0, 0, TimeSpan.Zero));

    public DateTime Now => Clock.GetUtcNow().UtcDateTime;

    public InferenceApiDbContext NewDb()
        => new InferenceApiDbContext(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);

    public Guid AddUser(string email, DateTime? verifiedAt)
    {
        using InferenceApiDbContext db = NewDb();
        Guid id = Guid.NewGuid();
        db.ApplicationUsers.Add(new ApplicationUser { Id = id, Email = email, DisplayName = "U", EmailVerifiedAt = verifiedAt });
        db.SaveChanges();
        return id;
    }

    public void Dispose() => _connection.Dispose();
}
