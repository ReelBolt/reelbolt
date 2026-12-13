#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Messaging;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The film's one encode is metered by the <see cref="StepType.TimelineRender"/> step, the way the retired compile step
/// metered it: <see cref="UsageKind.EncodeOutputSeconds"/>, the duration and short-side tier of the file the step produced,
/// recorded only when the render succeeded. The editor's hidden export workflow
/// (<see cref="WorkflowDefinitionKind.TimelineRender"/>) is left exactly as it was and records nothing.
/// </summary>
public sealed class TimelineRenderEncodeMeteringTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("c5c5c5c5-0000-4000-8000-0000000000c5");
    private static readonly Guid OrgId = Guid.Parse("0a0a0a0a-0000-4000-8000-00000000000a");
    private static readonly Guid FileId = Guid.Parse("f2f2f2f2-0000-4000-8000-0000000000f2");
    private static readonly EditTimelineSettings Hd = new(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0);

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "tr-meter-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
    }

    [Fact]
    public async Task A_workflow_render_records_one_encode_row_for_the_file_it_produced()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, _) = await RunAsync(WorkflowDefinitionKind.Standard, 60, 1920, 1080);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
        UsageEvent row = rows.Should().ContainSingle().Subject;
        row.Kind.Should().Be(UsageKind.EncodeOutputSeconds);
        row.Quantity.Should().Be(60m);
        row.Variant.Should().Be(ComputeMetering.Tier1080);
        row.OrganizationId.Should().Be(OrgId);
        row.CreditsMillis.Should().BePositive();
    }

    [Theory]
    [InlineData(1280, 720, "720p")]
    [InlineData(720, 1280, "720p")]
    [InlineData(1920, 1080, "1080p")]
    [InlineData(1080, 1920, "1080p")]
    [InlineData(3840, 2160, "uhd")]
    [InlineData(0, 0, "720p")]
    public async Task The_variant_is_the_short_side_tier_of_the_produced_file(int width, int height, string variant)
    {
        (_, IReadOnlyList<UsageEvent> rows, _) = await RunAsync(WorkflowDefinitionKind.Standard, 7.25, width, height);

        UsageEvent row = rows.Should().ContainSingle().Subject;
        row.Variant.Should().Be(variant);
        row.Quantity.Should().Be(7.25m);
    }

    [Fact]
    public async Task A_workflow_render_is_charged_what_the_meter_prices_for_those_seconds_and_that_is_what_settle_reads()
    {
        (_, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(WorkflowDefinitionKind.Standard, 60, 1920, 1080);

        long expected = await MeterAsync(UsageKind.EncodeOutputSeconds, 60, 1920, 1080);
        expected.Should().Be(489, "60 s at the 1080p encode rate of 0.000040725 USD/s, times the 1.2 markup, over 0.006 USD per credit, rounded");
        rows.Single().CreditsMillis.Should().Be(expected);
        running.Should().Be(expected, "the step's settle charges UsageScope.RunningCreditsMillis, which is exactly the recorded row");
    }

    [Fact]
    public async Task A_failed_render_records_no_encode_usage()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, failRender: true);

        result.Status.Should().Be(StepStatus.Failed);
        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    [Fact]
    public async Task The_editors_hidden_export_workflow_is_unchanged_and_records_nothing()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(WorkflowDefinitionKind.TimelineRender, 60, 1920, 1080);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    [Fact]
    public async Task A_render_with_no_recorder_wired_completes_as_before()
    {
        (StepExecutionResult result, _, _) = await RunAsync(WorkflowDefinitionKind.Standard, 60, 1920, 1080, withRecorder: false);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
    }

    [Fact]
    public async Task A_film_delivered_on_the_second_attempt_is_charged_once()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, uploadFailures: 1, retryLoop: true);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_step_that_fails_after_the_film_is_stored_has_still_recorded_its_encode_once()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, manifestFailures: 1);

        result.Status.Should().Be(StepStatus.Failed);
        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_retry_after_a_failure_past_the_delivery_bills_one_row_and_one_charge()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, manifestFailures: 2, retryLoop: true);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_run_resumed_after_a_crash_writes_the_same_ledger_key()
    {
        Guid execution = Guid.NewGuid(), stepResult = Guid.NewGuid();

        (_, IReadOnlyList<UsageEvent> first, _) = await RunAsync(WorkflowDefinitionKind.Standard, 60, 1920, 1080, manifestFailures: 1, executionId: execution, stepResultId: stepResult);
        (_, IReadOnlyList<UsageEvent> second, _) = await RunAsync(WorkflowDefinitionKind.Standard, 60, 1920, 1080, executionId: execution, stepResultId: stepResult);

        first.Single().IdempotencyKey.Should().Be(second.Single().IdempotencyKey);
        first.Single().IdempotencyKey.Should().NotContain("0:EncodeOutputSeconds", "the key carries no per-attempt call number");
    }

    [Fact]
    public async Task A_render_whose_every_attempt_fails_to_store_records_nothing()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, uploadFailures: 3, retryLoop: true);

        result.Status.Should().Be(StepStatus.Failed);
        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_probe_of_the_finished_file_leaves_the_render_completed_and_unmetered()
    {
        (StepExecutionResult result, IReadOnlyList<UsageEvent> rows, _) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, outputProbeThrows: true);

        result.Status.Should().Be(StepStatus.Completed, result.Output + " " + result.ErrorDetails);
        rows.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkflowDefinitionKind.Standard, 1)]
    [InlineData(WorkflowDefinitionKind.TimelineRender, 0)]
    public async Task The_kind_is_read_from_the_loaded_definition_when_the_execution_carries_it(WorkflowDefinitionKind kind, int expectedRows)
    {
        (_, IReadOnlyList<UsageEvent> rows, _) = await RunAsync(kind, 60, 1920, 1080, definitionLoaded: true);

        rows.Should().HaveCount(expectedRows);
    }

    [Fact]
    public void The_production_registrations_hand_the_usage_recorder_to_the_step()
    {
        using CompositionRootHarness root = CompositionRootHarness.Build(
            "render-metering", (services, configuration) => services.AddWorkflowEngineServices(configuration));
        using IServiceScope scope = root.Services.CreateScope();

        TimelineRenderStepExecutor step = scope.ServiceProvider.GetServices<IStepExecutor>().OfType<TimelineRenderStepExecutor>().Should().ContainSingle().Subject;

        typeof(TimelineRenderStepExecutor)
            .GetField("_usageRecorder", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(step).Should().NotBeNull();
    }

    private async Task<(IReadOnlyList<UsageEvent> Rows, long Running)> Billed(
        WorkflowEngineDbContext db, string? outputFileName = null, bool stepCacheEnabled = true, int? crf = null, double? audioGain = null, long clipFrames = 60, long chargedMillis = 489, long? unsettledMillis = null,
        StepStatus status = StepStatus.Completed, TimeSpan? completedAgo = null, Guid? ownerProject = null, bool record = true)
    {
        Guid result = Guid.NewGuid();
        (_, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, sharedDb: db, crf: crf, audioGain: audioGain, clipFrames: clipFrames, stepResultId: result, outputFileName: outputFileName, stepCacheEnabled: stepCacheEnabled);
        if (record)
        {
            Guid execution = Guid.NewGuid();
            db.WorkflowExecutions.Add(new WorkflowExecution { Id = execution, WorkflowDefinitionId = Guid.NewGuid(), ProjectId = ownerProject ?? ProjectId, OrganizationId = OrgId });
            db.WorkflowStepResults.Add(new WorkflowStepResult
            {
                Id = result,
                WorkflowExecutionId = execution,
                WorkflowStepId = Guid.NewGuid(),
                Status = status,
                CreditsChargedMillis = chargedMillis,
                CreditsUnsettledMillis = unsettledMillis,
                CompletedAt = DateTime.UtcNow - (completedAgo ?? TimeSpan.Zero)
            });
        }

        await db.SaveChangesAsync();
        return (rows, running);
    }

    [Fact]
    public async Task A_lookup_that_throws_charges_the_film_instead_of_leaving_it_unbilled()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db);

        (_, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(
            WorkflowDefinitionKind.Standard, 60, 1920, 1080, sharedDb: db, clock: new ThrowingClock());

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    private sealed class ThrowingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("clock down");
    }

    private static WorkflowEngineDbContext NewDb() => new(new DbContextOptionsBuilder<WorkflowEngineDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task An_identical_re_run_of_a_paid_film_is_free()
    {
        using WorkflowEngineDbContext db = NewDb();

        (IReadOnlyList<UsageEvent> first, long firstRunning) = await Billed(db);
        (IReadOnlyList<UsageEvent> second, long secondRunning) = await Billed(db);

        first.Should().ContainSingle();
        firstRunning.Should().Be(489);
        second.Should().BeEmpty();
        secondRunning.Should().Be(0);
    }

    [Fact]
    public async Task An_identical_re_run_under_another_output_name_is_free()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, outputFileName: "first-run.mp4");

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db, outputFileName: "run-" + Guid.NewGuid().ToString("N") + ".mp4");

        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    [Fact]
    public async Task With_the_step_cache_disabled_an_identical_paid_re_run_is_charged()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db, stepCacheEnabled: false);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_paid_row_of_another_organization_with_the_same_project_and_film_does_not_excuse()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db);
        foreach (UsageEvent row in db.UsageEvents) row.OrganizationId = Guid.NewGuid();
        await db.SaveChangesAsync();

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task An_audio_only_edit_is_charged_in_full()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, audioGain: -6);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db, audioGain: -12);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(30)]
    public async Task A_changed_encode_setting_is_charged_in_full(int crf)
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db, crf: crf);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_changed_region_is_charged_in_full()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db, clipFrames: 90);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_film_another_project_paid_for_is_still_charged_here()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, ownerProject: Guid.NewGuid());

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task A_refunded_original_does_not_excuse_a_re_run()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, chargedMillis: 0);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task An_unsettled_original_does_not_excuse_a_re_run()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, unsettledMillis: 489);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task An_original_older_than_the_step_cache_lifetime_does_not_excuse_a_re_run()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, completedAgo: TimeSpan.FromHours(169));

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task An_original_inside_the_step_cache_lifetime_excuses_a_re_run()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, completedAgo: TimeSpan.FromHours(167));

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    [Fact]
    public async Task A_first_run_that_never_settled_does_not_excuse_the_next()
    {
        using WorkflowEngineDbContext db = NewDb();
        await Billed(db, status: StepStatus.Failed);

        (IReadOnlyList<UsageEvent> rows, long running) = await Billed(db);

        rows.Should().ContainSingle();
        running.Should().Be(489);
    }

    [Fact]
    public async Task The_editor_export_records_nothing_even_for_a_new_film()
    {
        using WorkflowEngineDbContext db = NewDb();

        (_, IReadOnlyList<UsageEvent> rows, long running) = await RunAsync(WorkflowDefinitionKind.TimelineRender, 60, 1920, 1080, sharedDb: db);

        rows.Should().BeEmpty();
        running.Should().Be(0);
    }

    private static async Task<long> MeterAsync(UsageKind kind, double seconds, int width, int height)
    {
        UsageRecorder recorder = new(new NonChatPriceService(), new DiscardSink(), NullLogger<UsageRecorder>.Instance);
        using IDisposable scope = UsageScope.Begin(OrgId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), UsageSource.Workflow);
        return await ComputeMetering.RecordSecondsAsync(recorder, kind, seconds, width, height, null);
    }

    private async Task<(StepExecutionResult Result, IReadOnlyList<UsageEvent> Rows, long RunningMillis)> RunAsync(
        WorkflowDefinitionKind kind, double outputSeconds, int outputWidth, int outputHeight, bool failRender = false, bool withRecorder = true,
        int uploadFailures = 0, int manifestFailures = 0, bool retryLoop = false, bool outputProbeThrows = false, bool definitionLoaded = false,
        Guid? executionId = null, Guid? stepResultId = null,
        WorkflowEngineDbContext? sharedDb = null, int? crf = null, double? audioGain = null, long clipFrames = 60, TimeProvider? clock = null, string? outputFileName = null, bool stepCacheEnabled = true)
    {
        WorkflowEngineDbContext db = sharedDb ?? new(new DbContextOptionsBuilder<WorkflowEngineDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        Guid timelineId = Guid.NewGuid();
        Guid workflowId = Guid.NewGuid();
        AssetRef file = new(AssetRefKind.ProjectFile, FileId, null);
        MediaClip clip = new(Guid.Parse("c1c1c1c1-0000-4000-8000-000000000001"), "clip", 0, clipFrames, file, 0, 1.0, true, null, null);
        Track video = new(Guid.Parse("a1a1a1a1-0000-4000-8000-000000000001"), TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip]);
        List<Track> tracks = [video];
        if (audioGain is { } gain)
        {
            MediaClip sound = new(Guid.Parse("c2c2c2c2-0000-4000-8000-000000000002"), "sound", 0, clipFrames, file, 0, 1.0, true, null, new Keyframed<double>(gain));
            tracks.Add(new Track(Guid.Parse("a2a2a2a2-0000-4000-8000-000000000002"), TrackKind.Audio, "A1", null, 48, false, true, false, false, null, [sound]));
        }

        EditTimeline document = new(timelineId, ProjectId, "doc", Hd, tracks, [], null, null);
        db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = ProjectId, Name = "w", Kind = kind, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        if (!await db.ProjectFiles.AnyAsync(f => f.Id == FileId))
            db.ProjectFiles.Add(new ProjectFile
            {
                Id = FileId,
                ProjectId = ProjectId,
                OriginalFileName = "a.mp4",
                StorageKey = $"projects/{ProjectId:D}/files/a.mp4",
                MimeType = "video/mp4",
                SizeBytes = 100,
                UploadedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = ProjectId,
            Name = "doc",
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
            Revision = 1
        });
        await db.SaveChangesAsync();

        Mock<IServiceProvider> provider = new();
        provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        Mock<IServiceScope> scope = new();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        Mock<IServiceScopeFactory> scopeFactory = new();
        scopeFactory.Setup(f => f.CreateScope()).Returns(scope.Object);

        Mock<IMediaProbe> probe = new();
        probe.Setup(p => p.ProbeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MediaProbeResult(60, 30, 1, 1920, 1080, "h264", "aac", 48000));
        probe.Setup(p => p.ProbeAsync(It.Is<string>(path => Path.GetFileName(path).StartsWith("delivery")), It.IsAny<CancellationToken>()))
            .Returns(() => outputProbeThrows
                ? throw new InvalidOperationException("ffprobe failed")
                : Task.FromResult(new MediaProbeResult(outputSeconds, 30, 1, outputWidth, outputHeight, "h264", "aac", 48000)));

        Mock<IProjectFileWorkspace> workspace = new();
        int remainingUploadFailures = uploadFailures;
        int remainingManifestFailures = manifestFailures;
        workspace.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .Returns((Guid _, string localPath, string name, string _, CancellationToken _, string _) =>
                (Path.GetFileName(localPath).StartsWith("delivery") && remainingUploadFailures-- > 0)
                    || (Path.GetFileName(localPath) == "timeline.json" && remainingManifestFailures-- > 0)
                    ? throw new IOException("upload failed")
                    : Task.FromResult($"projects/{ProjectId:D}/artifacts/{name}"));

        CapturingSink sink = new();
        UsageRecorder recorder = new(new NonChatPriceService(), sharedDb is null ? sink : new DbSink(db, sink), NullLogger<UsageRecorder>.Instance);
        TimelineRenderStepExecutor executor = new(
            new SucceedingRunner(failRender),
            probe.Object,
            workspace.Object,
            Options.Create(new VideoEditingOptions { ScratchPath = _scratch }),
            scopeFactory.Object,
            NullLogger<TimelineRenderStepExecutor>.Instance,
            usageRecorder: withRecorder ? recorder : null,
            clock: clock,
            stepCache: Options.Create(new StepCacheOptions { Enabled = stepCacheEnabled }));

        TimelineRenderStepConfig config = new(timelineId, Preset: TimelineRenderPreset.Master, RegisterProjectFile: false,
            OutputFileName: outputFileName ?? "render.mp4",
            Encode: crf is { } c ? new TimelineRenderEncodeSettings(Crf: c) : null);
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = JsonSerializer.Serialize(config, TimelineRenderStepExecutor.ConfigJsonOptions)
        };
        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution
            {
                Id = executionId ?? Guid.NewGuid(),
                WorkflowDefinitionId = workflowId,
                WorkflowDefinition = definitionLoaded ? await db.WorkflowDefinitions.FirstAsync() : null!,
                ProjectId = ProjectId,
                OrganizationId = OrgId
            },
            Step = step,
            StepResultId = stepResultId ?? Guid.NewGuid(),
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        StepExecutionResult result;
        long running;
        using (UsageScope.Begin(OrgId, ProjectId, context.Execution.Id, context.StepResultId, null, UsageSource.Workflow))
        {
            if (retryLoop)
            {
                WorkflowExecutorService service = new(
                    scopeFactory: null!,
                    eventPublisher: null!,
                    logger: NullLogger<WorkflowExecutorService>.Instance,
                    executors: [executor],
                    rabbitHelper: new RabbitMqHelper(new ConfigurationBuilder().Build()),
                    hardeningOptions: Options.Create(new WorkflowHardeningOptions { MaxStepRetries = 3, RetryBaseDelaySeconds = 0 }),
                    cancellationRegistry: new ExecutionCancellationRegistry());
                try
                {
                    result = await service.ExecuteStepWithRetryAsync(executor, context, step, CancellationToken.None);
                }
                catch (InvalidOperationException ex)
                {
                    result = new StepExecutionResult { Output = "{}", NextStepIndex = 1, Status = StepStatus.Failed, ErrorDetails = ex.Message };
                }
            }
            else
            {
                result = await executor.ExecuteAsync(context);
            }

            await recorder.StartAsync(CancellationToken.None);
            await recorder.StopAsync(CancellationToken.None);
            running = UsageScope.RunningCreditsMillis;
        }

        return (result, sink.Events, running);
    }

    private sealed class DbSink(WorkflowEngineDbContext db, CapturingSink inner) : IUsageEventSink
    {
        public async Task WriteAsync(IReadOnlyList<UsageEvent> events, CancellationToken ct)
        {
            await inner.WriteAsync(events, ct);
            db.UsageEvents.AddRange(events.Where(e => !db.UsageEvents.Any(x => x.IdempotencyKey == e.IdempotencyKey)));
            await db.SaveChangesAsync(ct);
        }
    }

    private sealed class SucceedingRunner(bool fail) : IVideoToolRunner
    {
        private Task<VideoToolResult> Record(IReadOnlyList<string> args)
        {
            if (fail) return Task.FromResult(new VideoToolResult(1, string.Empty, "boom", false));
            string output = args[^1];
            if (output != "-" && output.Contains(Path.DirectorySeparatorChar))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.WriteAllBytes(output, [0]);
            }

            return Task.FromResult(new VideoToolResult(0, string.Empty, string.Empty, false));
        }

        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Record(args);
        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfprobeAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, VideoToolPriority priority) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) => Record(args);
        public Task<VideoToolResult> RunFfmpegAsync(IMediaWorkspace workspace, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, Action<string> onStdOutLine) => Record(args);
    }
}
