using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers.Admin;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Services.Billing;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Billing;

public sealed class OpenBetaQuotaRuleTests
{
    [Theory]
    [InlineData(0, 7200, false)]
    [InlineData(7199.9, 7200, false)]
    [InlineData(7200, 7200, true)]
    [InlineData(9000, 7200, true)]
    [InlineData(9000, 0, false)]
    public void Compute_is_refused_at_the_daily_limit_and_off_at_zero(double used, int limit, bool refused)
    {
        PlanGateViolation? violation = OpenBetaQuota.CheckCompute(used, limit);

        (violation is not null).Should().Be(refused);
        if (refused) (violation!.Code, violation.StatusCode).Should().Be(("COMPUTE_QUOTA_EXCEEDED", 429));
    }

    [Theory]
    [InlineData(0, 100, 1000, false)]
    [InlineData(900, 100, 1000, false)]
    [InlineData(901, 100, 1000, true)]
    [InlineData(900, 100, 0, false)]
    public void Upload_is_refused_when_it_would_pass_the_daily_limit(long added, long incoming, long limit, bool refused)
    {
        PlanGateViolation? violation = OpenBetaQuota.CheckUpload(added, incoming, limit);

        (violation is not null).Should().Be(refused);
        if (refused) (violation!.Code, violation.StatusCode).Should().Be(("UPLOAD_DAILY_LIMIT_EXCEEDED", 413));
    }

    [Fact]
    public void The_defaults_are_two_hours_of_compute_and_five_gigabytes_of_uploads_a_day()
    {
        OpenBetaOptions options = new();

        (options.ComputeSecondsPerDay, options.UploadBytesPerDay).Should().Be((7200, 5L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void The_compute_refusal_code_has_a_failure_class()
    {
        FailureClassifier.TryGetCode(OpenBetaQuota.ComputeCode, out FailureClass failureClass).Should().BeTrue();
        failureClass.Should().Be(FailureClass.EntitlementDenied);
    }
}

public sealed class OpenBetaAdmissionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _org = Guid.NewGuid();
    private readonly DateTime _now = new(2026, 12, 7, 15, 0, 0, DateTimeKind.Utc);

    private sealed class Factory(DbContextOptions<WorkflowEngineDbContext> options) : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() => new(options);
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    public OpenBetaAdmissionTests()
    {
        _connection.Open();
        using InferenceApiDbContext db = NewDb();
        db.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private InferenceApiDbContext NewDb() => new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);

    private void Meter(UsageKind kind, decimal seconds, DateTime at, Guid? org = null)
    {
        using InferenceApiDbContext db = NewDb();
        db.UsageEvents.Add(new UsageEvent
        {
            Id = Guid.NewGuid(),
            OrganizationId = org ?? _org,
            Source = UsageSource.Workflow,
            Kind = kind,
            Quantity = seconds,
            BillingMode = UsageBillingMode.Platform,
            ProviderKind = InferenceProviderKind.OpenAICompatible,
            ModelName = "compute",
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            OccurredAt = at
        });
        db.SaveChanges();
    }

    private Guid Project()
    {
        using InferenceApiDbContext db = NewDb();
        Guid id = Guid.NewGuid();
        db.Organizations.Add(new Organization { Id = _org, Name = "o", Slug = "o" + id.ToString("N"), Kind = OrganizationKind.Team });
        db.Projects.Add(new Project { Id = id, OrganizationId = _org, Name = "p", OwnerId = Guid.NewGuid() });
        db.SaveChanges();
        return id;
    }

    private void File(Guid project, long bytes, DateTime uploadedAt, DateTime? outputProducedAt = null)
    {
        using InferenceApiDbContext db = NewDb();
        db.ProjectFiles.Add(new ProjectFile
        {
            Id = Guid.NewGuid(),
            ProjectId = project,
            OriginalFileName = Guid.NewGuid().ToString("N") + ".mp4",
            StorageKey = Guid.NewGuid().ToString("N"),
            SizeBytes = bytes,
            UploadedAt = uploadedAt,
            OutputProducedAt = outputProducedAt
        });
        db.SaveChanges();
    }

    private PlanGateService PlanGate(OpenBetaOptions? options)
    {
        Mock<IOrganizationEntitlements> entitlements = new();
        entitlements.Setup(e => e.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<OrganizationEntitlementSet>(OrganizationEntitlementSet.Unlimited));
        return new PlanGateService(NewDb(), entitlements.Object, null, options is null ? null : Options.Create(options), new FixedTime(_now));
    }

    private CreditGate CreditGate(OpenBetaOptions options)
    {
        DbContextOptions<WorkflowEngineDbContext> engine = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(_connection).Options;
        return new CreditGate(new Factory(engine), Options.Create(new CreditGateOptions()), NullLogger<CreditGate>.Instance,
            null, new FixedTime(_now), Options.Create(options));
    }

    [Fact]
    public async Task A_run_is_refused_once_todays_compute_reaches_the_limit_and_other_orgs_are_unaffected()
    {
        Meter(UsageKind.RenderOutputSeconds, 3000, _now.AddHours(-2));
        Meter(UsageKind.EncodeOutputSeconds, 1000, _now.AddHours(-1));
        Meter(UsageKind.AnalyzeMediaSeconds, 200, _now.AddMinutes(-5));
        Meter(UsageKind.RenderOutputSeconds, 99_999, _now.AddDays(-1));
        Meter(UsageKind.LlmInputTokens, 99_999, _now.AddHours(-1));
        Meter(UsageKind.RenderOutputSeconds, 99_999, _now.AddHours(-1), Guid.NewGuid());
        OpenBetaOptions options = new() { Enabled = true, ComputeSecondsPerDay = 4200 };

        PlanGateViolation? refused = await PlanGate(options).CheckExecuteAsync(_org, default);
        PlanGateViolation? other = await PlanGate(options).CheckExecuteAsync(Guid.NewGuid(), default);

        refused.Should().NotBeNull();
        (refused!.Code, refused.StatusCode, refused.Limit, refused.Current).Should().Be(("COMPUTE_QUOTA_EXCEEDED", 429, (long?)4200, (long?)4200));
        other.Should().BeNull();
    }

    [Fact]
    public async Task Compute_is_not_limited_below_the_limit_with_the_beta_off_or_with_the_limit_off()
    {
        Meter(UsageKind.RenderOutputSeconds, 4200, _now.AddHours(-1));

        (await PlanGate(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 7200 }).CheckExecuteAsync(_org, default)).Should().BeNull();
        (await PlanGate(new OpenBetaOptions { Enabled = false, ComputeSecondsPerDay = 10 }).CheckExecuteAsync(_org, default)).Should().BeNull();
        (await PlanGate(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 0 }).CheckExecuteAsync(_org, default)).Should().BeNull();
        (await PlanGate(null).CheckExecuteAsync(_org, default)).Should().BeNull();
    }

    [Fact]
    public async Task A_step_is_refused_with_the_named_code_once_the_org_is_over_its_compute_limit()
    {
        Meter(UsageKind.RenderOutputSeconds, 500, _now.AddHours(-1));

        CreditReservation over = await CreditGate(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 500 })
            .ReserveAsync(_org, Guid.NewGuid(), Guid.NewGuid(), 1000);
        CreditReservation under = await CreditGate(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 501 })
            .ReserveAsync(_org, Guid.NewGuid(), Guid.NewGuid(), 1000);
        CreditReservation off = await CreditGate(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 0 })
            .ReserveAsync(_org, Guid.NewGuid(), Guid.NewGuid(), 1000);

        over.Allowed.Should().BeFalse();
        over.Reason.Should().Be("COMPUTE_QUOTA_EXCEEDED");
        CreditRefusalException.For(over, new WorkflowStep { StepOrder = 1 }).Code.Should().Be("COMPUTE_QUOTA_EXCEEDED");
        under.Allowed.Should().BeTrue();
        off.Allowed.Should().BeTrue();
    }

    private sealed class ThrowingFactory : IDbContextFactory<WorkflowEngineDbContext>
    {
        public WorkflowEngineDbContext CreateDbContext() => throw new InvalidOperationException("db down");
    }

    [Fact]
    public async Task A_step_is_refused_as_a_platform_failure_when_the_compute_quota_cannot_be_read()
    {
        CreditGate gate = new(new ThrowingFactory(), Options.Create(new CreditGateOptions()), NullLogger<CreditGate>.Instance,
            null, new FixedTime(_now), Options.Create(new OpenBetaOptions { Enabled = true, ComputeSecondsPerDay = 500 }));

        CreditReservation result = await gate.ReserveAsync(_org, Guid.NewGuid(), Guid.NewGuid(), 1000);

        result.Allowed.Should().BeFalse();
        result.Reason.Should().Be("COMPUTE_QUOTA_UNAVAILABLE");
        CreditRefusalException refusal = CreditRefusalException.For(result, new WorkflowStep { StepOrder = 1 });
        refusal.Code.Should().Be("COMPUTE_QUOTA_UNAVAILABLE");
        refusal.FailureClass.Should().Be(FailureClass.PlatformInternal);
        FailureClassifier.ForCode("COMPUTE_QUOTA_UNAVAILABLE").Should().Be(FailureClass.PlatformInternal);
    }

    [Fact]
    public async Task Media_analysis_is_not_queued_once_the_organization_is_at_its_daily_compute_limit()
    {
        Meter(UsageKind.AnalyzeMediaSeconds, 500, _now);
        Guid project = Project();
        Mock<MassTransit.IPublishEndpoint> publish = new();
        MediaAnalysisRequest Row() => new() { Id = Guid.NewGuid(), RequestId = Guid.NewGuid(), ProjectId = project, OrganizationId = _org, MediaRef = "file:x", Kind = "transcript" };
        int previous = OpenBetaQuota.ConfiguredComputeSecondsPerDay;
        try
        {
            OpenBetaQuota.ConfiguredComputeSecondsPerDay = 500;
            using InferenceApiDbContext db = NewDb();
            bool queued = await ReelBolt.Inference.Api.Services.Editing.MediaAnalysisAccess.QueueAsync(
                db, publish.Object, project, _org, null, "k", null, [Row()], null, null,
                new System.Collections.Generic.Dictionary<string, ReelBolt.Inference.Api.Controllers.Dto.MediaAnalysisKindState>(), null, default, time: new FixedTime(_now));

            queued.Should().BeFalse();
            publish.Invocations.Should().BeEmpty();
            db.MediaAnalysisRequests.Should().BeEmpty();
        }
        finally
        {
            OpenBetaQuota.ConfiguredComputeSecondsPerDay = previous;
        }
    }

    [Fact]
    public async Task An_upload_is_refused_when_todays_uploads_would_pass_the_daily_limit_and_outputs_do_not_count()
    {
        Guid project = Project();
        File(project, 600, _now.AddHours(-1));
        File(project, 5000, _now.AddHours(-1), outputProducedAt: _now.AddHours(-1));
        File(project, 5000, _now.AddDays(-1));
        OpenBetaOptions options = new() { Enabled = true, UploadBytesPerDay = 1000 };

        PlanGateViolation? refused = await PlanGate(options).CheckUploadAsync(_org, 401, default);
        PlanGateViolation? fits = await PlanGate(options).CheckUploadAsync(_org, 400, default);

        refused.Should().NotBeNull();
        (refused!.Code, refused.StatusCode).Should().Be(("UPLOAD_DAILY_LIMIT_EXCEEDED", 413));
        fits.Should().BeNull();
    }
}

public sealed class AccountSuspensionTests
{
    private static ClaimsPrincipal Principal(Guid user, Guid org)
    {
        ClaimsIdentity id = new("test");
        id.AddClaim(new Claim("sub", user.ToString()));
        id.AddClaim(new Claim("org", org.ToString()));
        return new ClaimsPrincipal(id);
    }

    private static InferenceApiDbContext NewDb() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(bool Accepted, string? Failure)> Run(InferenceApiDbContext db, Guid user, Guid org)
    {
        TokenMembershipValidator validator = new(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        string? failure = await validator.ValidatePrincipalAsync(Principal(user, org), db, default);
        return (failure is null, failure);
    }

    private static async Task<(Guid User, Guid Org)> Seed(InferenceApiDbContext db, bool admin = false)
    {
        Guid user = Guid.NewGuid();
        Guid org = Guid.NewGuid();
        db.ApplicationUsers.Add(new ApplicationUser { Id = user, Email = user + "@x.y", IsAdmin = admin });
        db.Organizations.Add(new Organization { Id = org, Name = "o", Slug = org.ToString("N"), Kind = OrganizationKind.Team });
        db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = org, UserId = user, Role = OrganizationRole.Owner });
        await db.SaveChangesAsync();
        return (user, org);
    }

    [Fact]
    public async Task An_active_user_passes()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);

        (await Run(db, user, org)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_suspended_user_is_refused_with_the_suspension_reason()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        (await Run(db, user, org)).Should().Be((false, "ACCOUNT_SUSPENDED"));
    }

    [Fact]
    public async Task A_member_of_a_suspended_organization_is_refused_and_another_org_is_not()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);
        Guid other = Guid.NewGuid();
        db.Organizations.Add(new Organization { Id = other, Name = "p", Slug = other.ToString("N"), Kind = OrganizationKind.Team });
        db.OrganizationMemberships.Add(new OrganizationMembership { OrganizationId = other, UserId = user, Role = OrganizationRole.Owner });
        db.Organizations.Single(o => o.Id == org).SuspendedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        (await Run(db, user, org)).Should().Be((false, "ACCOUNT_SUSPENDED"));
        (await Run(db, user, other)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_suspended_platform_admin_is_never_locked_out()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db, admin: true);
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        (await Run(db, user, org)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task Suspending_evicts_the_cached_membership_so_it_applies_at_once_and_unsuspending_restores()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);
        TokenMembershipValidator validator = new(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        async Task<string?> Check() => await validator.ValidatePrincipalAsync(Principal(user, org), db, default);

        (await Check()).Should().BeNull();
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        (await Check()).Should().BeNull("the stale answer is cached");

        validator.EvictAll();
        (await Check()).Should().Be("ACCOUNT_SUSPENDED");

        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt = null;
        await db.SaveChangesAsync();
        validator.EvictAll();
        (await Check()).Should().BeNull();
    }

    [Fact]
    public async Task A_platform_admin_cannot_be_suspended_and_an_org_suspension_leaves_admins_in()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid admin, Guid org) = await Seed(db, admin: true);
        Caller caller = new(true);
        AccountSuspensionAdminController controller = new(db, caller);

        (await controller.SuspendUser(admin, default)).Should().BeOfType<BadRequestObjectResult>();
        (await controller.SuspendOrganization(org, default)).Should().BeOfType<OkObjectResult>();
        (await Run(db, admin, org)).Accepted.Should().BeTrue();
    }

    private sealed class RecordingEvictor(bool fail = false) : ReelBolt.Inference.Api.Services.Account.IGoSessionEvictor
    {
        public System.Collections.Generic.List<(Guid? User, Guid? Org)> Calls { get; } = [];

        public Task EvictAsync(Guid? userId, Guid? organizationId, CancellationToken ct)
        {
            Calls.Add((userId, organizationId));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Suspending_a_user_or_organization_asks_the_Go_API_to_evict_its_session_cache()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);
        RecordingEvictor evictor = new();
        AccountSuspensionAdminController controller = new(db, new Caller(true), null, null, evictor);

        await controller.SuspendUser(user, default);
        await controller.SuspendOrganization(org, default);

        evictor.Calls.Should().Equal([(user, (Guid?)null), (null, org)]);
    }

    [Fact]
    public async Task A_failing_Go_eviction_never_blocks_the_suspension()
    {
        System.Net.Http.HttpClient http = new(new ThrowingHandler()) { BaseAddress = new Uri("http://go-api:8080") };
        ReelBolt.Inference.Api.Services.Account.GoSessionEvictor evictor = new(
            http,
            Options.Create(new ReelBolt.Inference.Api.Services.Account.AccountOptions { InternalToken = "t" }),
            NullLogger<ReelBolt.Inference.Api.Services.Account.GoSessionEvictor>.Instance);
        using InferenceApiDbContext db = NewDb();
        (Guid user, _) = await Seed(db);

        (await new AccountSuspensionAdminController(db, new Caller(true), null, null, evictor).SuspendUser(user, default))
            .Should().BeOfType<OkObjectResult>();
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt.Should().NotBeNull();
    }

    private sealed class ThrowingHandler : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new System.Net.Http.HttpRequestException("down");
    }

    private sealed class Caller(bool admin) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "a@x.y";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => null;
        public OrganizationRole? OrgRole => null;
        public bool IsPlatformAdmin => admin;
    }

    [Fact]
    public async Task The_admin_route_suspends_and_unsuspends_and_refuses_non_admins_and_self()
    {
        using InferenceApiDbContext db = NewDb();
        (Guid user, Guid org) = await Seed(db);
        Caller admin = new(true);

        AccountSuspensionAdminController asAdmin = new(db, admin);
        AccountSuspensionAdminController asUser = new(db, new Caller(false));

        (await asUser.SuspendUser(user, default)).Should().BeOfType<ForbidResult>();
        (await asAdmin.SuspendUser(admin.UserId, default)).Should().BeOfType<BadRequestObjectResult>();
        (await asAdmin.SuspendUser(Guid.NewGuid(), default)).Should().BeOfType<NotFoundResult>();

        (await asAdmin.SuspendUser(user, default)).Should().BeOfType<OkObjectResult>();
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt.Should().NotBeNull();
        (await asAdmin.UnsuspendUser(user, default)).Should().BeOfType<OkObjectResult>();
        db.ApplicationUsers.Single(u => u.Id == user).SuspendedAt.Should().BeNull();

        (await asAdmin.SuspendOrganization(org, default)).Should().BeOfType<OkObjectResult>();
        db.Organizations.Single(o => o.Id == org).SuspendedAt.Should().NotBeNull();
        (await asAdmin.UnsuspendOrganization(org, default)).Should().BeOfType<OkObjectResult>();
        db.Organizations.Single(o => o.Id == org).SuspendedAt.Should().BeNull();
    }
}

public sealed class SignupInviteAdminTests
{
    private sealed class Caller(bool admin) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "a@x.y";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => null;
        public OrganizationRole? OrgRole => null;
        public bool IsPlatformAdmin => admin;
    }

    private static InferenceApiDbContext NewDb() =>
        new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task An_admin_creates_a_code_that_is_stored_only_as_its_hash_and_can_revoke_it()
    {
        using InferenceApiDbContext db = NewDb();
        SignupInvitesAdminController controller = new(db, new Caller(true));

        CreatedSignupInvite created = (CreatedSignupInvite)((OkObjectResult)await controller.Create(new CreateSignupInviteRequest("friend", 3, 7), default)).Value!;

        created.Code.Should().MatchRegex("^[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{4}$");
        SignupInvite stored = db.SignupInvites.Single();
        stored.CodeHash.Should().Be(SignupInvitesAdminController.HashCode(created.Code)).And.HaveLength(64);
        stored.CodeHash.Should().NotContain(created.Code.Replace("-", string.Empty));
        (stored.MaxUses, stored.UsedCount, stored.Label).Should().Be((3, 0, "friend"));
        stored.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(7), TimeSpan.FromMinutes(1));
        SignupInvitesAdminController.HashCode(" " + created.Code.ToLowerInvariant() + " ").Should().Be(stored.CodeHash);

        (await controller.Revoke(stored.Id, default)).Should().BeOfType<OkObjectResult>();
        db.SignupInvites.Single().RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Non_admins_are_refused_and_bad_limits_are_a_400()
    {
        using InferenceApiDbContext db = NewDb();

        (await new SignupInvitesAdminController(db, new Caller(false)).Create(null, default)).Should().BeOfType<ForbidResult>();
        (await new SignupInvitesAdminController(db, new Caller(false)).List(default)).Should().BeOfType<ForbidResult>();
        (await new SignupInvitesAdminController(db, new Caller(true)).Create(new CreateSignupInviteRequest(null, 0, null), default)).Should().BeOfType<BadRequestObjectResult>();
        (await new SignupInvitesAdminController(db, new Caller(true)).Create(new CreateSignupInviteRequest(null, 1, 400), default)).Should().BeOfType<BadRequestObjectResult>();
        db.SignupInvites.Should().BeEmpty();
    }
}

public sealed class EngineAdmissionSuspensionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=False");
    private readonly Guid _org = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _execution = Guid.NewGuid();

    public EngineAdmissionSuspensionTests()
    {
        _connection.Open();
        using InferenceApiDbContext owner = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseSqlite(_connection).Options);
        owner.Database.EnsureCreated();
        owner.Organizations.Add(new Organization { Id = _org, Name = "o", Slug = "o", Kind = OrganizationKind.Team });
        owner.ApplicationUsers.Add(new ApplicationUser { Id = _user, Email = "u@x.y" });
        owner.SaveChanges();
        UnsettledHoldTestKit.AddEngineTables(_connection);
        using WorkflowEngineDbContext engine = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(_connection).Options);
        engine.WorkflowExecutions.Add(new WorkflowExecution { Id = _execution, OrganizationId = _org, InitiatedByUserId = _user });
        engine.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private ReelBolt.WorkflowEngine.Execution.ExecutionAdmissionGuard Guard(bool openBeta = false)
    {
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseSqlite(_connection));
        ServiceProvider sp = services.BuildServiceProvider();
        return new ReelBolt.WorkflowEngine.Execution.ExecutionAdmissionGuard(
            new ReelBolt.WorkflowEngine.Tests.Execution.TestPlatformSwitches(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ReelBolt.WorkflowEngine.Execution.ExecutionAdmissionGuard>.Instance,
            openBeta: Options.Create(new OpenBetaOptions { Enabled = openBeta }));
    }

    private void Suspend(bool user, bool admin = false, bool clear = false)
    {
        using WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(_connection).Options);
        DateTime? at = clear ? null : DateTime.UtcNow;
        if (user)
        {
            ApplicationUser row = db.ApplicationUsers.Single(u => u.Id == _user);
            row.SuspendedAt = at;
            row.IsAdmin = admin;
        }
        else
        {
            db.Organizations.Single(o => o.Id == _org).SuspendedAt = at;
        }

        db.SaveChanges();
    }

    [Fact]
    public async Task A_queued_run_of_a_suspended_organization_or_initiator_is_not_admitted_and_runs_again_once_restored()
    {
        (await Guard().CheckAsync(_execution, _org)).Admitted.Should().BeTrue();

        Suspend(user: false);
        (await Guard().CheckAsync(_execution, _org)).Refusal.Should().Be(ReelBolt.WorkflowEngine.Execution.AdmissionRefusal.AccountSuspended);
        Suspend(user: false, clear: true);
        (await Guard().CheckAsync(_execution, _org)).Admitted.Should().BeTrue();

        Suspend(user: true);
        (await Guard().CheckAsync(_execution, _org)).Refusal.Should().Be(ReelBolt.WorkflowEngine.Execution.AdmissionRefusal.AccountSuspended);
        Suspend(user: true, admin: true);
        (await Guard().CheckAsync(_execution, _org)).Admitted.Should().BeTrue("a platform admin is never held");
    }

    [Fact]
    public async Task A_run_is_refused_with_a_named_code_when_the_suspension_state_cannot_be_read()
    {
        DropOrganizationsTable();

        ReelBolt.WorkflowEngine.Execution.AdmissionDecision decision = await Guard(openBeta: true).CheckAsync(_execution, _org);

        decision.Admitted.Should().BeFalse();
        decision.Refusal.Should().Be(ReelBolt.WorkflowEngine.Execution.AdmissionRefusal.SuspensionUnavailable);
        decision.Reason.Should().Be("suspension_unavailable");
    }

    [Fact]
    public async Task With_the_open_beta_off_an_unreadable_suspension_state_admits_the_run_as_before()
    {
        DropOrganizationsTable();

        (await Guard().CheckAsync(_execution, _org)).Admitted.Should().BeTrue();
    }

    private void DropOrganizationsTable()
    {
        using WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseSqlite(_connection).Options);
        db.Database.ExecuteSqlRaw("DROP TABLE organizations");
    }
}
