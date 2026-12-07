using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Telemetry;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Services.Telemetry;

/// <summary>
/// editor-phone-and-preview T-008 (server half): <c>editor.perf_summary</c> is one appended row per
/// sampled session, carrying its bounded aggregate numbers in the new <c>metrics</c> column. Metrics
/// are accepted on that one event only, and a bad payload refuses the whole batch.
/// </summary>
public class EditorPerfTelemetryTests
{
    private static readonly Guid User = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Org = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class FakeLog : IProductEventLog
    {
        private readonly HashSet<(Guid UserId, string ClaimKey)> _claimed = [];

        public List<ProductEvent> Appended { get; } = [];

        public int TodayCount { get; set; }

        public List<string> ClaimKeys { get; } = [];

        public Task<bool> ClaimAndAppendWithMetricsAsync(
            Guid userId, Guid? organizationId, string eventName, string claimKey, string metricsJson, string source,
            DateTimeOffset since, int maxSince, CancellationToken ct)
        {
            ClaimKeys.Add(claimKey);
            if (TodayCount >= maxSince) return Task.FromResult(false);
            if (!_claimed.Add((userId, claimKey))) return Task.FromResult(false);
            Appended.Add(new ProductEvent
            {
                UserId = userId,
                OrganizationId = organizationId,
                Event = eventName,
                OccurredAt = DateTimeOffset.UtcNow,
                Source = source,
                Metrics = metricsJson,
            });
            return Task.FromResult(true);
        }

        public Task AppendAsync(ProductEvent entry, CancellationToken ct)
        {
            Appended.Add(entry);
            return Task.CompletedTask;
        }

        public Task<bool> ClaimAndAppendAsync(Guid userId, Guid? organizationId, string eventName, string source, CancellationToken ct)
        {
            Appended.Add(new ProductEvent
            {
                UserId = userId,
                OrganizationId = organizationId,
                Event = eventName,
                OccurredAt = DateTimeOffset.UtcNow,
                Source = source,
            });
            return Task.FromResult(true);
        }

        public Task<bool> ClaimAndAppendWithDetailAsync(
            Guid userId, Guid? organizationId, string eventName, string claimKey, string? detail, string source, CancellationToken ct)
        {
            Appended.Add(new ProductEvent
            {
                UserId = userId,
                OrganizationId = organizationId,
                Event = eventName,
                OccurredAt = DateTimeOffset.UtcNow,
                Source = source,
                Detail = detail,
            });
            return Task.FromResult(true);
        }

        public Task<bool> ClaimAndAppendFirstPaymentAsync(Guid organizationId, Guid? userId, CancellationToken ct)
            => Task.FromResult(false);
    }

    private sealed class FakeUser(Guid userId, Guid? organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email { get; } = "test@example.com";
        public bool IsAuthenticated { get; } = true;
        public bool IsPlatformAdmin { get; } = false;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole => OrganizationRole.Member;
    }

    private static TelemetryController Controller(IProductEventLog log, bool enabled = true, int maxPerDay = 200) => new(
        new FakeUser(User, Org),
        Options.Create(new AlphaTelemetryOptions { ClientIngestEnabled = enabled, EditorPerfMaxPerUserPerDay = maxPerDay }),
        new ConfigurationBuilder().Build(),
        log);

    private static EditorPerfMetricsDto ValidMetrics() => new()
    {
        SessionId = "55555555-5555-4555-8555-555555555555",
        SampledFraction = 0.05,
        DurationSec = 42.5,
        FramesPresented = 1800,
        FramesDropped = 42,
        AchievedFps = 59.5,
        FrameTimeMsP50 = 16.7,
        FrameTimeMsP95 = 22.1,
        LayersVisibleAvg = 4.5,
        LayersDrawnAvg = 3.25,
        DecodePath = "worker",
        SoftwareGl = false,
        GovernorSteps = 2,
        GovernorStartScale = 1,
        GovernorEndScale = 0.75,
        Seeks = 12,
        SeekFailures = 1,
        SeekLatencyMsP50 = 80,
        SeekLatencyMsP95 = 240,
        E2eLagMsP50 = 30,
        E2eLagMsP95 = 90,
        Tracks = 3,
        VideoTracks = 2,
        AudioTracks = 1,
        Clips = 12,
        CaptionClips = 2,
    };

    private static ClientEventsDto Summary(EditorPerfMetricsDto? metrics) => new()
    {
        Events = [new ClientFunnelEventDto { Name = ProductEventNames.EditorPerfSummary, Metrics = metrics }],
    };

    [Fact]
    public async Task A_valid_summary_is_appended_once_its_metrics_stored()
    {
        var log = new FakeLog();

        IActionResult result = await Controller(log).Events(Summary(ValidMetrics()), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        ProductEvent row = log.Appended.Should().ContainSingle().Subject;
        row.Event.Should().Be("editor.perf_summary");
        row.Source.Should().Be(ProductEventSources.Client);
        row.Detail.Should().BeNull();
        row.UserId.Should().Be(User);
        row.OrganizationId.Should().Be(Org);
        row.Metrics.Should().NotBeNull();
        using JsonDocument stored = JsonDocument.Parse(row.Metrics!);
        stored.RootElement.GetProperty("sessionId").GetString()
            .Should().Be("55555555-5555-4555-8555-555555555555");
        stored.RootElement.GetProperty("decodePath").GetString().Should().Be("worker");
        stored.RootElement.GetProperty("sampledFraction").GetDouble().Should().Be(0.05);
        stored.RootElement.GetProperty("framesPresented").GetInt64().Should().Be(1800,
            "a real session presents thousands of frames, not at most 240");
    }

    [Fact]
    public async Task Metrics_on_another_event_refuse_the_whole_batch()
    {
        var log = new FakeLog();
        var batch = new ClientEventsDto
        {
            Events =
            [
                new ClientFunnelEventDto { Name = "alpha.first_project" },
                new ClientFunnelEventDto { Name = "alpha.first_run", Metrics = ValidMetrics() },
            ],
        };

        IActionResult result = await Controller(log).Events(batch, CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        log.Appended.Should().BeEmpty("one bad entry must not half-write the batch");
    }

    [Fact]
    public async Task An_out_of_range_number_refuses_the_batch()
    {
        var log = new FakeLog();
        EditorPerfMetricsDto metrics = ValidMetrics();
        metrics.AchievedFps = 241;

        IActionResult result = await Controller(log).Events(Summary(metrics), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        log.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task A_summary_without_metrics_or_with_a_bad_scale_refuses_the_batch()
    {
        var missing = new FakeLog();
        (await Controller(missing).Events(Summary(null), CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
        missing.Appended.Should().BeEmpty();

        var badScale = new FakeLog();
        EditorPerfMetricsDto metrics = ValidMetrics();
        metrics.GovernorEndScale = 0.9;
        (await Controller(badScale).Events(Summary(metrics), CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
        badScale.Appended.Should().BeEmpty();
    }

    [Fact]
    public void An_unknown_metrics_field_is_refused_by_deserialization()
    {
        string valid = JsonSerializer.Serialize(Summary(ValidMetrics()), Web);
        JsonSerializer.Deserialize<ClientEventsDto>(valid, Web).Should().NotBeNull();

        string tampered = valid.Replace("\"softwareGl\"", "\"gpuName\":\"RTX\",\"softwareGl\"");
        Action deserialize = () => JsonSerializer.Deserialize<ClientEventsDto>(tampered, Web);
        deserialize.Should().Throw<JsonException>("metrics is a closed shape with no free-text field");
    }

    [Fact]
    public async Task A_duplicate_summary_for_the_same_session_appends_once()
    {
        var log = new FakeLog();
        TelemetryController controller = Controller(log);

        await controller.Events(Summary(ValidMetrics()), CancellationToken.None);
        await controller.Events(Summary(ValidMetrics()), CancellationToken.None);

        log.Appended.Should().ContainSingle("a retried beacon for one session is not a second session");
    }

    [Fact]
    public async Task A_summary_over_the_daily_cap_is_dropped_without_an_error()
    {
        var log = new FakeLog { TodayCount = 200 };

        IActionResult result = await Controller(log).Events(Summary(ValidMetrics()), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        log.Appended.Should().BeEmpty("the cap drops the row silently so the client does not retry");
    }

    [Fact]
    public void The_claim_statement_counts_the_day_inside_the_claim_and_runs_under_a_per_user_lock()
    {
        ProductEventLog.ClaimAndAppendWithMetricsSql.Should().Contain("count(*) FROM product_events")
            .And.Contain("< @p_max");
        ProductEventLog.UserAdvisoryLockSql.Should().Contain("pg_advisory_xact_lock");
    }

    [Fact]
    public async Task A_summary_one_below_the_daily_cap_is_still_appended()
    {
        var log = new FakeLog { TodayCount = 199 };

        await Controller(log).Events(Summary(ValidMetrics()), CancellationToken.None);

        log.Appended.Should().ContainSingle();
    }

    [Fact]
    public async Task The_claim_key_is_scoped_to_the_event_and_the_session()
    {
        var log = new FakeLog();

        await Controller(log).Events(Summary(ValidMetrics()), CancellationToken.None);

        log.ClaimKeys.Should().ContainSingle()
            .Which.Should().Be("editor.perf_summary:55555555-5555-4555-8555-555555555555")
            .And.NotBe("editor.perf_summary", "a bare event-name key would collide with the once-per-user funnel claims");
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("55555555-5555-4555-8555-55555555555A")]
    [InlineData("{55555555-5555-4555-8555-555555555555}")]
    [InlineData("55555555555545558555555555555555")]
    [InlineData(" 55555555-5555-4555-8555-555555555555 ")]
    [InlineData("(55555555-5555-4555-8555-555555555555)")]
    public async Task A_session_id_that_is_not_a_v4_guid_is_refused(string sessionId)
    {
        var log = new FakeLog();
        EditorPerfMetricsDto metrics = ValidMetrics();
        metrics.SessionId = sessionId;

        IActionResult result = await Controller(log).Events(Summary(metrics), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        log.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_v4_session_id_is_refused()
    {
        var log = new FakeLog();
        EditorPerfMetricsDto metrics = ValidMetrics();
        metrics.SessionId = "11111111-1111-1111-1111-111111111111";

        IActionResult result = await Controller(log).Events(Summary(metrics), CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        log.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task The_event_answers_404_until_the_deployment_opts_in()
    {
        var log = new FakeLog();

        (await Controller(log, enabled: false).Events(Summary(ValidMetrics()), CancellationToken.None))
            .Should().BeOfType<NotFoundResult>();
        log.Appended.Should().BeEmpty();
    }
}
