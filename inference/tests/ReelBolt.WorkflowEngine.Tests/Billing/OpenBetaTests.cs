using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Billing.Promotions;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.Models.Billing;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Billing;
using Xunit;
using BillingOptions = ReelBolt.Shared.Billing.BillingOptions;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

public sealed class OpenBetaEntitlementTests
{
    private sealed class KeyedPlans : IPlanSource
    {
        public Plan? Subscribed { get; set; }
        public Dictionary<string, Plan> ByKey { get; } = new();
        public List<string> SubscribedReads { get; } = [];

        public Task<Plan?> GetSubscribedPlanAsync(Guid organizationId, CancellationToken cancellationToken)
        {
            SubscribedReads.Add(organizationId.ToString());
            return Task.FromResult(Subscribed);
        }

        public Task<Plan?> GetPlanByKeyAsync(string key, CancellationToken cancellationToken)
            => Task.FromResult(ByKey.GetValueOrDefault(key));
    }

    private static Plan Row(string key, string json) => new() { Id = Guid.NewGuid(), Key = key, EntitlementsJson = json };

    private static KeyedPlans Plans()
    {
        KeyedPlans plans = new() { Subscribed = Row("pro", """{"maxOutputHeight":2160,"storageGb":50}""") };
        plans.ByKey["trial"] = Row("trial", """{"maxOutputHeight":720,"byoAllowed":false}""");
        plans.ByKey[OpenBetaOptions.PlanKey] = Row(OpenBetaOptions.PlanKey, """{"maxOutputHeight":1080,"storageGb":10,"maxConcurrentExecutions":2,"watermark":false}""");
        return plans;
    }

    private static PlanBackedOrganizationEntitlements Build(KeyedPlans plans, bool billing, bool openBeta) =>
        new(plans, Options.Create(new BillingOptions { Enabled = billing, EntitlementCacheSeconds = 0 }), new TenancyOptions(), null,
            Options.Create(new OpenBetaOptions { Enabled = openBeta }));

    [Fact]
    public async Task Open_beta_gives_every_org_the_free_plan_set_and_ignores_subscriptions()
    {
        KeyedPlans plans = Plans();

        OrganizationEntitlementSet set = await Build(plans, billing: false, openBeta: true).GetAsync(Guid.NewGuid());

        set.Tier.Should().Be("open-beta");
        (set.MaxOutputHeight, set.StorageGb, set.MaxConcurrentExecutions, set.Watermark).Should().Be((1080, 10, 2, false));
        plans.SubscribedReads.Should().BeEmpty("a subscription, grant or trial never changes the open-beta set");
    }

    [Fact]
    public async Task Open_beta_without_a_seeded_plan_row_refuses_instead_of_falling_back_to_unlimited()
    {
        KeyedPlans plans = new();

        Func<Task> resolve = async () => await Build(plans, billing: false, openBeta: true).GetAsync(Guid.NewGuid());

        (await resolve.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(OpenBetaOptions.MissingPlanMessage);
    }

    [Fact]
    public async Task Off_is_unchanged_billing_off_is_all_allowed_and_billing_on_reads_the_subscription()
    {
        KeyedPlans plans = Plans();

        (await Build(plans, billing: false, openBeta: false).GetAsync(Guid.NewGuid())).Should().BeSameAs(OrganizationEntitlementSet.Unlimited);
        (await Build(plans, billing: true, openBeta: false).GetAsync(Guid.NewGuid())).Tier.Should().Be("pro");

        plans.Subscribed = null;
        (await Build(plans, billing: true, openBeta: false).GetAsync(Guid.NewGuid())).Tier.Should().Be("trial");
    }

    [Fact]
    public async Task A_host_without_the_open_beta_options_behaves_as_before()
    {
        PlanBackedOrganizationEntitlements sut = new(
            Plans(), Options.Create(new BillingOptions { Enabled = false }), new TenancyOptions());

        (await sut.GetAsync(Guid.NewGuid())).Should().BeSameAs(OrganizationEntitlementSet.Unlimited);
    }
}

public sealed class OpenBetaStartupTests
{
    private static ValidateOptionsResult Validate(bool openBeta, bool billing) =>
        new OpenBetaOptionsValidator(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Enabled"] = billing ? "true" : "false" }).Build())
            .Validate(null, new OpenBetaOptions { Enabled = openBeta });

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Only_open_beta_together_with_billing_is_refused(bool openBeta, bool billing, bool accepted)
    {
        ValidateOptionsResult result = Validate(openBeta, billing);

        result.Succeeded.Should().Be(accepted);
        if (!accepted) result.FailureMessage.Should().Be(OpenBetaOptionsValidator.ConflictMessage).And.Contain("OPEN_BETA_ENABLED");
    }

    private static Action Boot(bool openBeta, bool billing)
    {
        CompositionRootHarness root = CompositionRootHarness.Build(
            $"open-beta-{openBeta}-{billing}",
            (services, configuration) => services.AddInferenceApiServices(configuration),
            new Dictionary<string, string?> { ["OpenBeta:Enabled"] = openBeta ? "true" : "false", ["Billing:Enabled"] = billing ? "true" : "false" });
        return () =>
        {
            using (root) root.Services.GetRequiredService<IStartupValidator>().Validate();
        };
    }

    [Fact]
    public void The_api_refuses_to_start_with_open_beta_and_billing_both_on_and_names_the_fix()
    {
        Boot(openBeta: true, billing: true).Should().Throw<OptionsValidationException>()
            .Which.Message.Should().Contain("OpenBeta:Enabled").And.Contain("Billing:Enabled");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void The_api_starts_for_every_other_combination_including_open_beta_with_billing_off(bool openBeta, bool billing)
    {
        Boot(openBeta, billing).Should().NotThrow();
    }

    private static IReadOnlyList<Type> HostedTypes(bool openBeta)
    {
        IServiceCollection? captured = null;
        using CompositionRootHarness root = CompositionRootHarness.Build(
            $"open-beta-hosted-{openBeta}",
            (services, configuration) =>
            {
                services.AddInferenceApiServices(configuration);
                captured = services;
            },
            new Dictionary<string, string?> { ["OpenBeta:Enabled"] = openBeta ? "true" : "false" });
        return captured!
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType ?? d.ImplementationFactory!.GetType().GenericTypeArguments[1])
            .ToList();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_engine_binds_the_open_beta_options_into_the_credit_gate_and_skips_the_hold_sweeper_only_when_on(bool openBeta)
    {
        IServiceCollection? captured = null;
        using CompositionRootHarness root = CompositionRootHarness.Build(
            $"open-beta-engine-{openBeta}",
            (services, configuration) =>
            {
                services.AddWorkflowEngineServices(configuration);
                captured = services;
            },
            new Dictionary<string, string?> { ["OpenBeta:Enabled"] = openBeta ? "true" : "false", ["OpenBeta:ComputeSecondsPerDay"] = "0" });

        root.Services.GetRequiredService<IOptions<OpenBetaOptions>>().Value.Enabled.Should().Be(openBeta);
        IEnumerable<Type> hosted = captured!
            .Where(d => d.ServiceType == typeof(IHostedService))
            .Select(d => d.ImplementationType ?? d.ImplementationFactory!.GetType().GenericTypeArguments[1]);
        if (openBeta)
        {
            hosted.Should().NotContain(typeof(UnsettledHoldSweeper));
            CreditReservation r = await root.Services.GetRequiredService<ICreditGate>().ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5_000);
            (r.Outcome, r.Reason).Should().Be((CreditReserveOutcome.Allowed, "OPEN_BETA"));
        }
        else
        {
            hosted.Should().Contain(typeof(UnsettledHoldSweeper));
        }
    }

    [Fact]
    public void Payment_sweepers_are_registered_off_and_absent_on()
    {
        Type[] sweepers =
        [
            typeof(ReelBolt.Inference.Api.Services.Billing.Reconcile.BillingReconcileSweeper),
            typeof(AnnualCreditGrantSweeper),
            typeof(PromotionCheckoutSweeper)
        ];

        HostedTypes(openBeta: false).Should().Contain(sweepers);
        HostedTypes(openBeta: true).Should().NotContain(sweepers);
    }
}

public sealed class OpenBetaCreditGateTests
{
    private static CreditGate Gate(bool billing, bool openBeta)
        => new(new Mock<IDbContextFactory<WorkflowEngineDbContext>>(MockBehavior.Strict).Object,
            Options.Create(new CreditGateOptions { Enabled = billing }),
            NullLogger<CreditGate>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta, ComputeSecondsPerDay = 0 }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_beta_passes_through_with_its_own_reason_and_never_touches_the_ledger(bool billing)
    {
        CreditReservation r = await Gate(billing, openBeta: true).ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5_000);

        (r.Outcome, r.ReservationId, r.Reason).Should().Be((CreditReserveOutcome.Allowed, (Guid?)null, "OPEN_BETA"));
    }

    [Fact]
    public async Task Off_is_unchanged_billing_off_still_reports_billing_disabled()
    {
        CreditReservation r = await Gate(billing: false, openBeta: false).ReserveAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 5_000);

        (r.Outcome, r.Reason).Should().Be((CreditReserveOutcome.Allowed, "BILLING_DISABLED"));
    }

    [Fact]
    public async Task Open_beta_settle_and_release_are_no_ops()
    {
        CreditGate gate = Gate(billing: false, openBeta: true);

        (await gate.SettleAsync(Guid.NewGuid(), 1_000)).Ok.Should().BeTrue();
        (await gate.ReleaseAsync(Guid.NewGuid(), FailureClass.PlatformProviderError)).Ok.Should().BeTrue();
    }
}

public sealed class OpenBetaUsageRecordingTests
{
    [Fact]
    public async Task Usage_events_are_still_written_while_open_beta_passes_the_gate_through()
    {
        CapturingSink sink = new();
        UsageRecorder recorder = new(new NonChatPriceService(), sink, NullLogger<UsageRecorder>.Instance);
        CreditGate gate = new(new Mock<IDbContextFactory<WorkflowEngineDbContext>>(MockBehavior.Strict).Object,
            Options.Create(new CreditGateOptions { Enabled = false }), NullLogger<CreditGate>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 0 }));
        Guid org = Guid.NewGuid();

        CreditReservation reservation = await gate.ReserveAsync(org, Guid.NewGuid(), Guid.NewGuid(), 5_000);
        using (UsageScope.Begin(org, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow))
        {
            await ComputeMetering.RecordSecondsAsync(recorder, UsageKind.RenderOutputSeconds, 10, 1280, 720, null);
        }
        await recorder.StartAsync(CancellationToken.None);
        await recorder.StopAsync(CancellationToken.None);

        reservation.Reason.Should().Be("OPEN_BETA");
        sink.Events.Should().ContainSingle().Which.OrganizationId.Should().Be(org);
    }
}

public sealed class OpenBetaSettlementTests
{
    private static ChargeHold Hold(Guid? reservationId, string? code) => new(true, reservationId, 0, 0, code);

    [Fact]
    public void An_open_beta_or_billing_off_pass_through_hold_leaves_nothing_to_charge_after_the_fact()
    {
        NonWorkflowChargeResults.ReservedNothing(Hold(null, NonWorkflowChargeCodes.OpenBeta)).Should().BeFalse();
        NonWorkflowChargeResults.ReservedNothing(Hold(null, NonWorkflowChargeCodes.BillingDisabled)).Should().BeFalse();
    }

    [Fact]
    public void No_hold_or_a_hold_that_reserved_nothing_for_another_reason_is_still_charged_after_the_fact()
    {
        NonWorkflowChargeResults.ReservedNothing(null).Should().BeTrue();
        NonWorkflowChargeResults.ReservedNothing(Hold(null, NonWorkflowChargeCodes.NoPlatformCost)).Should().BeTrue();
        NonWorkflowChargeResults.ReservedNothing(Hold(Guid.NewGuid(), null)).Should().BeFalse();
    }
}

public sealed class OpenBetaChargeServiceTests
{
    private static NonWorkflowChargeService Service(bool billing, bool openBeta)
        => new(
            new Mock<IServiceScopeFactory>(MockBehavior.Strict).Object,
            new Mock<IAssistantAllowanceService>(MockBehavior.Strict).Object,
            Options.Create(new NonWorkflowChargeOptions { Enabled = billing }),
            NullLogger<NonWorkflowChargeService>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta }));

    [Fact]
    public async Task Open_beta_holds_pass_through_with_the_open_beta_code()
    {
        NonWorkflowChargeService service = Service(billing: false, openBeta: true);

        ChargeHold hold = await service.BeginHoldAsync(Guid.NewGuid(), UsageSource.Assistant, 9_000, Guid.NewGuid(), new CreditLedgerContext());
        TurnHold turn = await service.BeginTurnAsync(Guid.NewGuid(), UsageSource.Assistant, Guid.NewGuid());

        (hold.Allowed, hold.ReservationId, hold.Code).Should().Be((true, (Guid?)null, NonWorkflowChargeCodes.OpenBeta));
        (turn.Allowed, turn.HoldId, turn.Code).Should().Be((true, (Guid?)null, NonWorkflowChargeCodes.OpenBeta));
        NonWorkflowChargeCodes.OpenBeta.Should().Be("OPEN_BETA");
    }

    [Fact]
    public async Task Off_is_unchanged_billing_off_keeps_the_billing_disabled_code()
    {
        NonWorkflowChargeService service = Service(billing: false, openBeta: false);

        ChargeHold hold = await service.BeginHoldAsync(Guid.NewGuid(), UsageSource.Assistant, 9_000, Guid.NewGuid(), new CreditLedgerContext());

        hold.Code.Should().Be(NonWorkflowChargeCodes.BillingDisabled);
    }
}

public sealed class OpenBetaProvisioningTests
{
    private static CreditAccountProvisioner Provisioner(bool openBeta)
        => new(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Billing:Enabled"] = "true",
                ["OpenBeta:Enabled"] = openBeta ? "true" : "false"
            }).Build(),
            NullLogger<CreditAccountProvisioner>.Instance);

    [Fact]
    public async Task Open_beta_grants_no_trial_or_first_video_credits()
    {
        (await Provisioner(openBeta: true).EnsureTrialGrantAsync(Guid.NewGuid(), Guid.NewGuid())).Should().Be(TrialProvisioningOutcome.Disabled);
    }

    [Fact]
    public async Task Off_is_unchanged_billing_on_proceeds_past_the_disabled_check()
    {
        (await Provisioner(openBeta: false).EnsureTrialGrantAsync(Guid.NewGuid(), Guid.NewGuid())).Should().Be(TrialProvisioningOutcome.Failed);
    }

    [Fact]
    public async Task Open_beta_returns_disabled_before_any_eligibility_check_while_off_reaches_it()
    {
        (await Provisioner(openBeta: true).EnsureTrialGrantAsync(Guid.NewGuid(), null)).Should().Be(TrialProvisioningOutcome.Disabled);
        (await Provisioner(openBeta: false).EnsureTrialGrantAsync(Guid.NewGuid(), null)).Should().Be(TrialProvisioningOutcome.NotEligible);
    }
}

public sealed class OpenBetaControllerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Guid _org = Guid.NewGuid();

    public OpenBetaControllerTests()
    {
        _connection.Open();
        using InferenceApiDbContext db = NewDb();
        db.Database.EnsureCreated();
        db.Organizations.Add(new Organization { Id = _org, Name = "o", Slug = "o", Kind = OrganizationKind.Team });
        db.Plans.AddRange(
            new Plan { Id = Guid.NewGuid(), Key = "trial", Name = "Trial", Kind = PlanKind.Trial, SortOrder = 0 },
            new Plan { Id = Guid.NewGuid(), Key = "creator", Name = "Creator", Kind = PlanKind.Subscription, PriceMonthlyUsd = 29, MonthlyCreditsMillis = 1_000_000, SortOrder = 1, ProviderPriceIdsJson = """{"fake":{"monthly":"pri_creator"}}""" },
            new Plan { Id = Guid.NewGuid(), Key = OpenBetaOptions.PlanKey, Name = "Free open beta", Kind = PlanKind.Free, PriceMonthlyUsd = 0, SortOrder = 2, EntitlementsJson = """{"maxOutputHeight":1080}""" });
        db.UsageEvents.Add(new UsageEvent
        {
            Id = Guid.NewGuid(),
            OrganizationId = _org,
            Source = UsageSource.Workflow,
            Kind = UsageKind.LlmInputTokens,
            BillingMode = UsageBillingMode.Platform,
            CreditsMillis = 5_000,
            CostUsd = 0.5m,
            Quantity = 100,
            ProviderKind = InferenceProviderKind.OpenAICompatible,
            ModelName = "m",
            IdempotencyKey = "k1",
            OccurredAt = DateTime.UtcNow.AddHours(-1)
        });
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private InferenceApiDbContext NewDb()
        => new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);

    private sealed class User(Guid? org, bool platformAdmin = false) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => org;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => platformAdmin;
    }

    private BillingController Billing(bool billing, bool openBeta)
    {
        InferenceApiDbContext db = NewDb();
        BillingController controller = new(
            db,
            new User(_org),
            Options.Create(new BillingOptions { Enabled = billing }),
            [new BillingControllerTests.FakeProvider()],
            new BillingEventProcessor(db, NullLogger<BillingEventProcessor>.Instance),
            new BillingControllerTests.FakeTenant(),
            Options.Create(new PaddleOptions()),
            NullLogger<BillingController>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta }));
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        return controller;
    }

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Subject.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_beta_answers_every_payment_route_with_a_bare_404(bool billing)
    {
        BillingController c = Billing(billing, openBeta: true);

        (await c.Checkout(new CheckoutRequestDto("creator", null, null), default)).Should().BeOfType<NotFoundResult>();
        (await c.Preview(new CheckoutPreviewRequestDto("creator", null, null, null), default)).Should().BeOfType<NotFoundResult>();
        (await c.ConfirmCheckout(new ConfirmCheckoutDto("s"), default)).Should().BeOfType<NotFoundResult>();
        (await c.Portal(default)).Should().BeOfType<NotFoundResult>();
        (await c.ChangeSeats(new ChangeSeatsRequestDto(5), default)).Should().BeOfType<NotFoundResult>();
        (await c.CancelSubscription(default)).Should().BeOfType<NotFoundResult>();
        (await c.ResumeSubscription(default)).Should().BeOfType<NotFoundResult>();
        (await c.ChangePlan(new ChangePlanRequestDto("creator", null), default)).Should().BeOfType<NotFoundResult>();
        (await c.Webhook("fake", default)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Off_is_unchanged_billing_off_keeps_summary_and_usage_unserved()
    {
        BillingController c = Billing(billing: false, openBeta: false);

        (await c.Summary(default)).Should().BeOfType<NotFoundResult>();
        (await c.Usage(ct: default)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Off_is_unchanged_billing_on_summary_carries_no_mode_field()
    {
        JsonElement body = Json(await Billing(billing: true, openBeta: false).Summary(default));

        body.TryGetProperty("mode", out _).Should().BeFalse();
        body.TryGetProperty("charged", out _).Should().BeFalse();
        body.GetProperty("subscription").GetProperty("planKey").GetString().Should().Be("trial");
    }

    [Fact]
    public async Task Open_beta_summary_is_served_in_open_beta_mode_with_nothing_for_sale()
    {
        JsonElement body = Json(await Billing(billing: false, openBeta: true).Summary(default));

        body.GetProperty("mode").GetString().Should().Be("openBeta");
        body.GetProperty("charged").GetDouble().Should().Be(0);
        body.GetProperty("subscription").GetProperty("planKey").GetString().Should().Be(OpenBetaOptions.PlanKey);
        body.GetProperty("canManageBilling").GetBoolean().Should().BeFalse();
        body.GetProperty("billingProvider").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("plans").GetArrayLength().Should().Be(0);
        body.GetProperty("topUp").GetProperty("available").GetBoolean().Should().BeFalse();
        body.GetProperty("credits").GetProperty("grants").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Open_beta_usage_is_served_with_the_events_recorded_and_zero_charged()
    {
        JsonElement body = Json(await Billing(billing: false, openBeta: true).Usage(ct: default));

        body.GetProperty("mode").GetString().Should().Be("openBeta");
        body.GetProperty("totals").GetProperty("events").GetInt32().Should().Be(1);
        body.GetProperty("totals").GetProperty("credits").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task Off_is_unchanged_billing_on_usage_reports_the_recorded_credits_and_no_mode()
    {
        JsonElement body = Json(await Billing(billing: true, openBeta: false).Usage(ct: default));

        body.TryGetProperty("mode", out _).Should().BeFalse();
        body.GetProperty("totals").GetProperty("credits").GetDouble().Should().Be(5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_beta_answers_promotions_and_admin_credit_routes_with_a_bare_404(bool billing)
    {
        IOptions<BillingOptions> billingOptions = Options.Create(new BillingOptions { Enabled = billing });
        IOptions<OpenBetaOptions> openBeta = Options.Create(new OpenBetaOptions { Enabled = true });
        User admin = new(_org, platformAdmin: true);
        Mock<IPromotionService> promotions = new(MockBehavior.Strict);
        InferenceApiDbContext db = NewDb();

        PromotionsController promo = new(admin, billingOptions, promotions.Object, new Mock<IPromotionPlanPriceService>(MockBehavior.Strict).Object, openBeta);
        (await promo.Redeem(new RedeemPromotionDto("CODE"), default)).Should().BeOfType<NotFoundResult>();
        (await promo.Active(default)).Should().BeOfType<NotFoundResult>();
        (await promo.PlanPrices(default)).Should().BeOfType<NotFoundResult>();
        promo.FirstVideo(new ConfigurationBuilder().Build()).Should().BeOfType<NotFoundResult>();

        PromotionsAdminController adminPromo = new(db, admin, billingOptions, promotions.Object, openBeta);
        (await adminPromo.List(default)).Should().BeOfType<NotFoundResult>();
        adminPromo.Presets().Should().BeOfType<NotFoundResult>();

        OrgCreditsAdminController credits = new(db, admin, billingOptions, promotions.Object, openBeta);
        (await credits.SearchOrgs("x", default)).Should().BeOfType<NotFoundResult>();
        (await credits.ListGrants(_org, default)).Should().BeOfType<NotFoundResult>();

        PlanGrantsAdminController grants = new(db, admin, billingOptions, new Mock<IPlanGrantService>(MockBehavior.Strict).Object, openBeta: openBeta);
        (await grants.Plans(default)).Should().BeOfType<NotFoundResult>();
        (await grants.List(_org, default)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task The_free_plan_is_never_offered_to_an_admin_as_a_grantable_plan()
    {
        await using InferenceApiDbContext db = NewDb();
        PlanGrantService service = new(db, new Mock<IEntitlementCache>().Object);

        IReadOnlyList<Plan> grantable = await service.ListGrantablePlansAsync(default);

        grantable.Select(p => p.Key).Should().Contain("creator").And.NotContain(["trial", OpenBetaOptions.PlanKey]);
    }
}
