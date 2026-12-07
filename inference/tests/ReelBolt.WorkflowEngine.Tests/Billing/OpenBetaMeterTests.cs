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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Tenancy;
using Xunit;
using BillingOptions = ReelBolt.Shared.Billing.BillingOptions;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

public sealed class OpenBetaEstimatedCostRecorderTests
{
    private const string KnownModel = "known-model";
    private const string UnknownModel = "mystery-model";

    private sealed class ListPrices : IModelPriceService
    {
        public ValueTask<PriceQuote> PriceAsync(PriceRequest request, CancellationToken ct = default)
        {
            if (request.BillingMode == UsageBillingMode.Platform && request.ModelCode == UnknownModel)
                throw new UnpricedUsageException(request.Unit, request.Kind, UnknownModel);

            bool platform = request.BillingMode == UsageBillingMode.Platform;
            return ValueTask.FromResult(new PriceQuote(platform ? 2_000 : 0, platform ? request.Quantity * 0.5m : 0m, null));
        }

        public ValueTask<PriceQuote> PriceQuotedUsdAsync(
            decimal costUsd, UsageKind unit, UsageBillingMode billingMode, DateTime? at = null, CancellationToken ct = default)
            => ValueTask.FromResult(new PriceQuote(0, billingMode == UsageBillingMode.Platform ? costUsd : 0m, null));

        public void Invalidate()
        {
        }
    }

    private sealed class Sink : IUsageEventSink
    {
        public List<UsageEvent> Events { get; } = [];

        public Task WriteAsync(IReadOnlyList<UsageEvent> events, CancellationToken ct)
        {
            Events.AddRange(events);
            return Task.CompletedTask;
        }
    }

    private static async Task<UsageEvent> RecordAsync(bool openBeta, UsageBillingMode mode, string model, decimal? quotedCostUsd = null)
    {
        Sink sink = new();
        UsageRecorder recorder = new(
            new ListPrices(), sink, NullLogger<UsageRecorder>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta }));
        using IDisposable scope = UsageScope.Begin(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow);
        await recorder.StartAsync(CancellationToken.None);
        await recorder.RecordAsync(new UsageRecordRequest(
            UsageKind.LlmInputTokens, 10m, Guid.NewGuid(), InferenceProviderKind.OpenAICompatible, model, mode)
        { QuotedCostUsd = quotedCostUsd });
        await recorder.StopAsync(CancellationToken.None);
        return sink.Events.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task A_byo_row_gets_the_list_price_estimate_while_its_cost_stays_zero()
    {
        UsageEvent row = await RecordAsync(openBeta: true, UsageBillingMode.Byo, KnownModel);

        row.CostUsd.Should().Be(0m);
        row.EstimatedCostUsd.Should().Be(5m);
    }

    [Fact]
    public async Task A_platform_row_estimate_equals_its_cost()
    {
        UsageEvent row = await RecordAsync(openBeta: true, UsageBillingMode.Platform, KnownModel);

        row.EstimatedCostUsd.Should().Be(row.CostUsd).And.Be(5m);
    }

    [Fact]
    public async Task A_platform_row_estimate_is_the_list_price_not_the_recorded_cost()
    {
        UsageEvent row = await RecordAsync(openBeta: true, UsageBillingMode.Platform, KnownModel, quotedCostUsd: 99m);

        row.CostUsd.Should().Be(99m);
        row.EstimatedCostUsd.Should().Be(5m);
    }

    [Theory]
    [InlineData(UsageBillingMode.Byo)]
    [InlineData(UsageBillingMode.Platform)]
    public async Task An_unknown_model_leaves_the_estimate_null(UsageBillingMode mode)
    {
        UsageEvent row = await RecordAsync(openBeta: true, mode, UnknownModel);

        row.EstimatedCostUsd.Should().BeNull();
    }

    [Fact]
    public async Task Off_writes_no_estimate()
    {
        UsageEvent row = await RecordAsync(openBeta: false, UsageBillingMode.Byo, KnownModel);

        row.EstimatedCostUsd.Should().BeNull();
        row.CostUsd.Should().Be(0m);
    }
}

public sealed class OpenBetaMeterEndpointTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Guid _org = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();

    public OpenBetaMeterEndpointTests()
    {
        _connection.Open();
        using InferenceApiDbContext db = NewDb();
        db.Database.EnsureCreated();
        db.Organizations.AddRange(
            new Organization { Id = _org, Name = "mine", Slug = "mine", Kind = OrganizationKind.Team },
            new Organization { Id = _other, Name = "theirs", Slug = "theirs", Kind = OrganizationKind.Team });
        DateTime at = DateTime.UtcNow.AddHours(-2);
        db.UsageEvents.AddRange(
            Event(_org, UsageSource.Workflow, UsageBillingMode.Platform, UsageKind.LlmInputTokens, InferenceProviderKind.OpenAICompatible, cost: 0.5m, estimated: 0.5m, at: at),
            Event(_org, UsageSource.Assistant, UsageBillingMode.Byo, UsageKind.LlmInputTokens, InferenceProviderKind.Anthropic, cost: 0m, estimated: 0.25m, at: at),
            Event(_org, UsageSource.Assistant, UsageBillingMode.Byo, UsageKind.LlmInputTokens, InferenceProviderKind.Anthropic, cost: 0m, estimated: null, at: at),
            Event(_org, UsageSource.Storage, UsageBillingMode.Platform, UsageKind.StorageGbDay, InferenceProviderKind.OpenAICompatible, cost: 0.02m, estimated: null, at: at, quantity: 3m),
            Event(_org, UsageSource.Moderation, UsageBillingMode.Platform, UsageKind.LlmInputTokens, InferenceProviderKind.OpenAICompatible, cost: 0.1m, estimated: 0.1m, at: at),
            Event(_org, UsageSource.Workflow, UsageBillingMode.Platform, UsageKind.AsrAudioSeconds, InferenceProviderKind.OpenAICompatible, cost: 0.3m, estimated: 0.3m, at: at, quantity: 60m),
            Event(_org, UsageSource.Workflow, UsageBillingMode.Platform, UsageKind.RenderOutputSeconds, InferenceProviderKind.OpenAICompatible, cost: 0.04m, estimated: 0.04m, at: at, quantity: 12m),
            Event(_other, UsageSource.Workflow, UsageBillingMode.Platform, UsageKind.LlmInputTokens, InferenceProviderKind.OpenAICompatible, cost: 9m, estimated: 9m, at: at));
        db.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private InferenceApiDbContext NewDb()
        => new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);

    private static UsageEvent Event(
        Guid org, UsageSource source, UsageBillingMode mode, UsageKind kind, InferenceProviderKind provider,
        decimal cost, decimal? estimated, DateTime at, decimal quantity = 100m)
        => new()
        {
            Id = Guid.NewGuid(),
            OrganizationId = org,
            Source = source,
            Kind = kind,
            BillingMode = mode,
            ProviderKind = provider,
            ModelName = "m",
            Quantity = quantity,
            CostUsd = cost,
            EstimatedCostUsd = estimated,
            CreditsMillis = 1_000,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            OccurredAt = at
        };

    private sealed class User(Guid? org, bool platformAdmin) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => org;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => platformAdmin;
    }

    private BillingController Billing(Guid org, bool openBeta)
    {
        InferenceApiDbContext db = NewDb();
        BillingController controller = new(
            db,
            new User(org, false),
            Options.Create(new BillingOptions { Enabled = false }),
            [new BillingControllerTests.FakeProvider()],
            new BillingEventProcessor(db, NullLogger<BillingEventProcessor>.Instance),
            new BillingControllerTests.FakeTenant(),
            Options.Create(new PaddleOptions()),
            NullLogger<BillingController>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta }));
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        return controller;
    }

    private UsageOverviewAdminController Admin(bool platformAdmin, bool openBeta = true)
        => new(NewDb(), new User(_org, platformAdmin), Options.Create(new OpenBetaOptions { Enabled = openBeta }))
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(result.Should().BeOfType<OkObjectResult>().Subject.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Usage_is_served_meter_only_with_estimate_groups_and_unpriced_counts()
    {
        JsonElement body = Json(await Billing(_org, openBeta: true).Usage(ct: default));

        body.GetProperty("mode").GetString().Should().Be("openBeta");
        body.GetProperty("charged").GetDouble().Should().Be(0);
        body.GetProperty("estimated").GetProperty("usd").GetDouble().Should().BeApproximately(1.19, 1e-9);
        body.GetProperty("estimated").GetProperty("credits").GetDouble().Should().BeGreaterThan(0);
        body.GetProperty("byProvider").EnumerateArray().Select(g => g.GetProperty("key").GetString())
            .Should().BeEquivalentTo(["OpenAICompatible", "Anthropic"]);
        body.GetProperty("byFeature").EnumerateArray().Select(g => g.GetProperty("key").GetString())
            .Should().Contain(["Workflow", "Assistant", "Moderation"]);
        body.GetProperty("byDay").GetArrayLength().Should().BeGreaterThan(0);
        body.GetProperty("unpriced").GetProperty("events").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Summary_carries_the_same_meter_block()
    {
        JsonElement body = Json(await Billing(_org, openBeta: true).Summary(default));

        body.GetProperty("mode").GetString().Should().Be("openBeta");
        body.GetProperty("charged").GetDouble().Should().Be(0);
        body.GetProperty("estimated").GetProperty("usd").GetDouble().Should().BeApproximately(1.19, 1e-9);
        body.GetProperty("unpriced").GetProperty("events").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Usage_never_includes_another_organizations_events()
    {
        JsonElement mine = Json(await Billing(_org, openBeta: true).Usage(ct: default));
        JsonElement theirs = Json(await Billing(_other, openBeta: true).Usage(ct: default));

        mine.GetProperty("estimated").GetProperty("usd").GetDouble().Should().BeLessThan(9);
        theirs.GetProperty("estimated").GetProperty("usd").GetDouble().Should().BeApproximately(9, 1e-9);
        theirs.GetProperty("totals").GetProperty("events").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Off_the_usage_body_has_none_of_the_meter_fields()
    {
        BillingController off = Billing(_org, openBeta: false);
        InferenceApiDbContext db = NewDb();
        BillingController billingOn = new(
            db,
            new User(_org, false),
            Options.Create(new BillingOptions { Enabled = true }),
            [new BillingControllerTests.FakeProvider()],
            new BillingEventProcessor(db, NullLogger<BillingEventProcessor>.Instance),
            new BillingControllerTests.FakeTenant(),
            Options.Create(new PaddleOptions()),
            NullLogger<BillingController>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = false }));
        billingOn.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };

        (await off.Usage(ct: default)).Should().BeOfType<NotFoundResult>();
        JsonElement body = Json(await billingOn.Usage(ct: default));
        foreach (string field in new[] { "mode", "charged", "estimated", "byProvider", "byFeature", "byDay", "unpriced" })
            body.TryGetProperty(field, out _).Should().BeFalse(field);
    }

    [Fact]
    public async Task Admin_overview_refuses_a_non_admin_with_403()
    {
        (await Admin(platformAdmin: false).Get(ct: default)).Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Admin_overview_is_a_bare_404_when_the_open_beta_is_off()
    {
        (await Admin(platformAdmin: true, openBeta: false).Get(ct: default)).Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Admin_overview_reports_platform_borne_cost_per_organization()
    {
        JsonElement body = Json(await Admin(platformAdmin: true).Get(ct: default));

        body.GetProperty("platformCostUsd").GetDouble().Should().BeApproximately(9.96, 1e-9);
        body.GetProperty("estimatedByoUsd").GetDouble().Should().BeApproximately(0.25, 1e-9);
        JsonElement mine = body.GetProperty("organizations").EnumerateArray()
            .Single(o => o.GetProperty("organizationId").GetGuid() == _org);
        mine.GetProperty("organizationName").GetString().Should().Be("mine");
        mine.GetProperty("platformCostUsd").GetDouble().Should().BeApproximately(0.96, 1e-9);
        mine.GetProperty("storageGbDays").GetDouble().Should().Be(3);
        mine.GetProperty("computeSeconds").GetDouble().Should().Be(12);
        mine.GetProperty("moderationCostUsd").GetDouble().Should().BeApproximately(0.1, 1e-9);
        mine.GetProperty("asrSeconds").GetDouble().Should().Be(60);
        mine.GetProperty("estimatedByoUsd").GetDouble().Should().BeApproximately(0.25, 1e-9);
    }
}
