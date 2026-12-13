using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Briefs;
using ReelBolt.Inference.Api.Services.DesignSystems;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class TimelineRangePinningTests
{
    private const int DocumentFrames = 300;

    private sealed class FakeUser(Guid userId, Guid organizationId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email => "t@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId { get; } = organizationId;
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => false;
    }

    private sealed class Fixture
    {
        public InferenceApiDbContext Db { get; } = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        public Project Project { get; }
        public Project OtherProject { get; }
        public Guid WorkflowId { get; } = Guid.NewGuid();
        public RunStartGate Gate { get; }

        public Fixture(bool enabled = true, IWorkflowCostEstimator? estimator = null)
        {
            Guid userId = Guid.NewGuid();
            Guid orgId = TestTenancy.OrgOf(userId);
            Project = new Project { Id = Guid.NewGuid(), Name = "P", OwnerId = userId, OrganizationId = orgId };
            OtherProject = new Project { Id = Guid.NewGuid(), Name = "Q", OwnerId = userId, OrganizationId = orgId };
            Db.Projects.AddRange(Project, OtherProject);
            Db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = WorkflowId, Name = "W", ProjectId = Project.Id });
            var designBuild = new Mock<IDesignBuildEstimateGate>();
            designBuild
                .Setup(g => g.CheckAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(DesignBuildGateResult.NotApplicable);
            designBuild
                .Setup(g => g.CheckRunAsync(It.IsAny<Guid?>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(DesignBuildGateResult.NotApplicable);
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [AppsOnTimeline.EnabledKey] = enabled ? "true" : "false" })
                .Build();
            Gate = new RunStartGate(Db, new FakeUser(userId, orgId),
                ReelBolt.WorkflowEngine.Tests.Billing.SpendGateTestDoubles.AllowAllPlanGate(),
                estimator ?? ReelBolt.WorkflowEngine.Tests.Billing.SpendGateTestDoubles.BillingOffEstimator(),
                designBuild.Object,
                ReelBolt.WorkflowEngine.Tests.Billing.SpendGateTestDoubles.SourceGate(Db),
                configuration: configuration);
        }

        public Guid AddTimeline(Guid? projectId = null, int revision = 1, bool deleted = false)
        {
            Guid id = Guid.NewGuid();
            Guid project = projectId ?? Project.Id;
            EditTimeline document = new(
                id: id,
                projectId: project,
                name: "Cut",
                settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
                tracks:
                [
                    new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                        [new MediaClip(Guid.NewGuid(), "Clip", 0, DocumentFrames, new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: Guid.NewGuid()))])
                ],
                markers: []);
            Db.EditTimelines.Add(new EditTimelineEntity
            {
                Id = id,
                ProjectId = project,
                Name = "Cut",
                Revision = revision,
                DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options),
                DeletedAt = deleted ? DateTime.UtcNow : null
            });
            return id;
        }

        public WorkflowStep AddAnalyze(int order, string sourceJson)
        {
            var step = new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = WorkflowId,
                StepOrder = order,
                StepType = StepType.VideoAnalyze,
                VideoAnalyzeConfigJson = "{\"source\":" + sourceJson + "}"
            };
            Db.WorkflowSteps.Add(step);
            return step;
        }

        public async Task<RunStartDecision> RunAsync(RunStartPricing pricing, RunStartRun? run = null)
        {
            await Db.SaveChangesAsync();
            return await Gate.RefuseAsync(Project, WorkflowId, null, pricing, null, CancellationToken.None, run: run);
        }
    }

    private static string Source(Guid timelineId, int? revision = null, long? inFrame = null, long? outFrame = null)
    {
        Dictionary<string, object> source = new() { ["kind"] = "TimelineRange", ["timelineId"] = timelineId };
        if (revision is { } r) source["timelineRevision"] = r;
        if (inFrame is { } i) source["timelineInFrame"] = i;
        if (outFrame is { } o) source["timelineOutFrame"] = o;
        return JsonSerializer.Serialize(source);
    }

    private static JsonElement SourceOf(WorkflowStep step) =>
        JsonDocument.Parse(step.VideoAnalyzeConfigJson!).RootElement.GetProperty("source").Clone();

    private static (int Status, string Json) Read(RunStartDecision decision)
    {
        var o = (ObjectResult)decision.Refusal!;
        return (o.StatusCode ?? 200, JsonSerializer.Serialize(o.Value));
    }

    [Fact]
    public async Task A_null_revision_is_pinned_into_the_run_and_the_saved_step_is_untouched()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 4);
        WorkflowStep step = f.AddAnalyze(1, Source(timeline, inFrame: 30, outFrame: 120));
        string saved = step.VideoAnalyzeConfigJson!;

        RunStartDecision decision = await f.RunAsync(RunStartPricing.SavedWorkflow);

        decision.Outcome.IsRefused.Should().BeFalse();
        decision.TimelinePins.Should().ContainSingle().Which.Should().Be(new TimelinePin(1, 0, timeline, 4, 30, 120));
        (await f.Db.WorkflowSteps.AsNoTracking().SingleAsync(s => s.Id == step.Id)).VideoAnalyzeConfigJson.Should().Be(saved);
        step.VideoAnalyzeConfigJson.Should().Be(saved);
    }

    [Fact]
    public async Task A_whole_timeline_source_is_pinned_to_the_document_length()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 2);
        f.AddAnalyze(1, Source(timeline));

        RunStartDecision decision = await f.RunAsync(RunStartPricing.SavedWorkflow);

        decision.TimelinePins.Should().ContainSingle().Which.Should().Be(new TimelinePin(1, 0, timeline, 2, 0, DocumentFrames));
    }

    [Fact]
    public async Task The_credit_preflight_prices_the_steps_with_the_pins_laid_on()
    {
        Mock<IWorkflowCostEstimator> estimator = new();
        estimator.SetupGet(e => e.BillingEnabled).Returns(true);
        IReadOnlyList<WorkflowStep>? priced = null;
        estimator
            .Setup(e => e.PreflightAsync(It.IsAny<Guid?>(), It.IsAny<IReadOnlyList<WorkflowStep>>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid?, IReadOnlyList<WorkflowStep>, int?, CancellationToken>((_, steps, _, _) => priced = steps)
            .ReturnsAsync(new WorkflowPreflightResult(WorkflowPreflightOutcome.Allowed, new WorkflowCostEstimate(true, false, 0, 0, 0, [], 0, 0, "", 0, []), 0));
        var f = new Fixture(estimator: estimator.Object);
        Guid timeline = f.AddTimeline(revision: 4);
        f.AddAnalyze(1, Source(timeline));

        (await f.RunAsync(RunStartPricing.SavedWorkflow)).Outcome.IsRefused.Should().BeFalse();

        priced.Should().NotBeNull();
        SourceOf(priced!.Single()).GetProperty("timelineOutFrame").GetInt64().Should().Be(DocumentFrames);
        SourceFootageCredits.TimelineRenderMillis(priced!.Single(), SeedProfilePricer.Instance).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_current_explicit_revision_is_accepted()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 3);
        f.AddAnalyze(1, Source(timeline, revision: 3, inFrame: 0, outFrame: 60));

        (await f.RunAsync(RunStartPricing.SavedWorkflow)).Outcome.IsRefused.Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_explicit_revision_is_a_409_with_the_current_revision()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 5);
        WorkflowStep step = f.AddAnalyze(1, Source(timeline, revision: 3, inFrame: 0, outFrame: 60));

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

        status.Should().Be(409);
        json.Should().Contain("TIMELINE_CHANGED").And.Contain("\"currentRevision\":5");
        SourceOf(step).GetProperty("timelineRevision").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task A_deleted_a_foreign_and_a_missing_timeline_are_all_404_TIMELINE_NOT_FOUND()
    {
        foreach (Func<Fixture, Guid> pick in new Func<Fixture, Guid>[]
        {
            f => f.AddTimeline(deleted: true),
            f => f.AddTimeline(projectId: f.OtherProject.Id),
            _ => Guid.NewGuid()
        })
        {
            var f = new Fixture();
            f.AddAnalyze(1, Source(pick(f), inFrame: 0, outFrame: 60));

            (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

            status.Should().Be(404);
            json.Should().Contain("TIMELINE_NOT_FOUND");
        }
    }

    [Theory]
    [InlineData(60L, 60L)]
    [InlineData(90L, 30L)]
    [InlineData(0L, DocumentFrames + 1L)]
    [InlineData(-5L, 30L)]
    public async Task An_empty_backwards_or_out_of_bounds_range_is_a_400(long inFrame, long outFrame)
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline();
        f.AddAnalyze(1, Source(timeline, inFrame: inFrame, outFrame: outFrame));

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

        status.Should().Be(400);
        json.Should().Contain("TIMELINE_RANGE_INVALID");
    }

    private static WorkflowStep UnpinnedSnapshotStep(Fixture f, Guid timeline) => new()
    {
        Id = Guid.NewGuid(),
        WorkflowDefinitionId = f.WorkflowId,
        StepOrder = 1,
        StepType = StepType.VideoAnalyze,
        VideoAnalyzeConfigJson = "{\"source\":" + Source(timeline) + "}"
    };

    [Fact]
    public async Task A_retry_reads_the_stored_pins_and_never_pins_again()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 7);
        f.Db.EditTimelineSnapshots.Add(new EditTimelineSnapshot { Id = Guid.NewGuid(), TimelineId = timeline, Revision = 4 });
        WorkflowStep step = UnpinnedSnapshotStep(f, timeline);
        string before = step.VideoAnalyzeConfigJson!;
        RunStartRun run = new(Guid.NewGuid(), null, [new TimelinePin(1, 0, timeline, 4, 0, 60)]);

        RunStartDecision decision = await f.RunAsync(RunStartPricing.Charged([step], [1]), run);

        decision.Outcome.IsRefused.Should().BeFalse();
        decision.TimelinePins.Should().BeNull();
        step.VideoAnalyzeConfigJson.Should().Be(before);
    }

    [Fact]
    public async Task A_retry_whose_pinned_snapshot_is_gone_is_a_409_TIMELINE_CHANGED()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 7);
        WorkflowStep step = UnpinnedSnapshotStep(f, timeline);
        RunStartRun run = new(Guid.NewGuid(), null, [new TimelinePin(1, 0, timeline, 4, 0, 60)]);

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.Charged([step], [1]), run));

        status.Should().Be(409);
        json.Should().Contain("TIMELINE_CHANGED");
    }

    [Fact]
    public async Task A_retry_with_no_stored_pin_is_a_409_never_a_fresh_pin()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 7);
        WorkflowStep step = UnpinnedSnapshotStep(f, timeline);

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.Charged([step], [1]), new RunStartRun(Guid.NewGuid(), null)));

        status.Should().Be(409);
        json.Should().Contain("TIMELINE_CHANGED");
    }

    [Fact]
    public void Pins_lay_onto_the_snapshot_copy_only_and_none_changes_nothing()
    {
        Guid timeline = Guid.NewGuid();
        WorkflowStep saved = new() { StepOrder = 2, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":" + Source(timeline) + "}" };
        string before = saved.VideoAnalyzeConfigJson!;
        WorkflowStep clone = new() { StepOrder = 2, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = before };

        TimelineSourceConfig.ApplyPins([clone], null);
        clone.VideoAnalyzeConfigJson.Should().Be(before);
        TimelineSourceConfig.ApplyPins([clone], [new TimelinePin(2, 0, timeline, 9, 10, 50), new TimelinePin(2, 0, Guid.NewGuid(), 1, 0, 5)]);

        JsonElement source = SourceOf(clone);
        source.GetProperty("timelineRevision").GetInt32().Should().Be(9);
        source.GetProperty("timelineInFrame").GetInt64().Should().Be(10);
        source.GetProperty("timelineOutFrame").GetInt64().Should().Be(50);
        saved.VideoAnalyzeConfigJson.Should().Be(before);
    }

    [Fact]
    public void A_stored_brief_with_pins_round_trips_and_one_without_is_unchanged()
    {
        Guid timeline = Guid.NewGuid();
        StoredRunBrief withPins = new(TimelinePins: [new TimelinePin(1, 0, timeline, 3, 0, 90)]);

        RunBriefJson.TryParse(RunBriefJson.Serialize(withPins))!.TimelinePins.Should().ContainSingle().Which.Revision.Should().Be(3);
        withPins.IsEmpty.Should().BeFalse();
        RunBriefJson.Serialize(new StoredRunBrief(Language: "en")).Should().NotContain("timelinePins");
    }

    [Fact]
    public async Task A_config_that_repeats_a_key_ignoring_case_is_refused_not_read_as_no_source()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline();
        WorkflowStep step = f.AddAnalyze(1, Source(timeline));
        step.VideoAnalyzeConfigJson = "{\"source\":" + Source(timeline) + ",\"Source\":{\"kind\":\"ProjectFile\"}}";

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

        status.Should().Be(400);
        json.Should().Contain("TIMELINE_SOURCE_UNREADABLE");
    }

    [Fact]
    public async Task A_config_that_does_not_parse_but_names_a_range_is_refused()
    {
        var f = new Fixture();
        WorkflowStep step = f.AddAnalyze(1, "{}");
        step.VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\"";

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

        status.Should().Be(400);
        json.Should().Contain("TIMELINE_SOURCE_UNREADABLE");
    }

    private static string QuotedNumberKindWithRepeatedKey(Guid timeline) =>
        "{\"source\":{\"kind\":\"ProjectFile\"},\"Source\":{\"kind\":\"" + (int)VideoSourceKind.TimelineRange + "\",\"timelineId\":\"" + timeline + "\"}}";

    [Fact]
    public void A_quoted_number_kind_binds_to_a_timeline_range_and_is_named()
    {
        WorkflowStep step = new() { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = QuotedNumberKindWithRepeatedKey(Guid.NewGuid()) };

        TimelineSourceConfig.IsUnreadable(step).Should().BeTrue();
        TimelineSourceConfig.NamesTimelineRange(step).Should().BeTrue();
        TimelineSourceConfig.BindsTimelineRange(step).Should().BeTrue("the engine reads the last key");
        TimelineSourceConfig.MayReadTimelineRange(new WorkflowStep { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"ProjectFile\"}}" }).Should().BeFalse();
    }

    [Fact]
    public async Task A_supplied_step_list_with_an_unreadable_config_that_binds_to_a_range_is_refused()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline();
        WorkflowStep step = f.AddAnalyze(1, Source(timeline));
        step.VideoAnalyzeConfigJson = QuotedNumberKindWithRepeatedKey(timeline);

        (int savedStatus, string savedJson) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));
        (int suppliedStatus, string suppliedJson) = Read(await f.RunAsync(RunStartPricing.AllOf([step])));
        (int chargedStatus, string chargedJson) = Read(await f.RunAsync(RunStartPricing.Charged([step], [1])));
        (int retryStatus, string retryJson) = Read(await f.RunAsync(RunStartPricing.AllOf([step]), new RunStartRun(Guid.NewGuid(), null)));

        new[] { savedStatus, suppliedStatus, chargedStatus, retryStatus }.Should().OnlyContain(status => status == 400);
        new[] { savedJson, suppliedJson, chargedJson, retryJson }.Should().OnlyContain(json => json.Contains("TIMELINE_SOURCE_UNREADABLE"));
    }

    [Fact]
    public async Task A_supplied_step_list_with_an_unreadable_range_config_is_refused_as_disabled_with_the_switch_off()
    {
        var f = new Fixture(enabled: false);
        Guid timeline = f.AddTimeline();
        WorkflowStep step = f.AddAnalyze(1, Source(timeline));
        step.VideoAnalyzeConfigJson = QuotedNumberKindWithRepeatedKey(timeline);

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.AllOf([step])));

        status.Should().Be(400);
        json.Should().Contain("TIMELINE_SOURCE_DISABLED");
    }

    [Fact]
    public async Task A_quoted_number_kind_in_a_readable_config_is_pinned_when_the_steps_are_supplied()
    {
        var f = new Fixture();
        Guid timeline = f.AddTimeline(revision: 5);
        WorkflowStep step = f.AddAnalyze(1, "{\"kind\":\"" + (int)VideoSourceKind.TimelineRange + "\",\"timelineId\":\"" + timeline + "\"}");

        RunStartDecision decision = await f.RunAsync(RunStartPricing.AllOf([step]));

        decision.Outcome.IsRefused.Should().BeFalse();
        decision.TimelinePins.Should().ContainSingle().Which.Revision.Should().Be(5);
    }

    [Fact]
    public void The_engine_refuses_a_timeline_range_that_was_not_pinned_to_a_revision()
    {
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoAnalyzeStepExecutor.IsUnpinnedTimelineRange(
            new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: Guid.NewGuid())).Should().BeTrue();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoAnalyzeStepExecutor.IsUnpinnedTimelineRange(
            new VideoSourceRef(VideoSourceKind.TimelineRange, TimelineId: Guid.NewGuid(), TimelineRevision: 3)).Should().BeFalse();
        ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoAnalyzeStepExecutor.IsUnpinnedTimelineRange(
            new VideoSourceRef(VideoSourceKind.ProjectFile)).Should().BeFalse();
        AppsOnTimeline.SourceUnpinnedCode.Should().Be("TIMELINE_SOURCE_UNPINNED");
    }

    [Fact]
    public async Task With_the_switch_off_a_timeline_source_is_refused_and_nothing_is_pinned()
    {
        var f = new Fixture(enabled: false);
        Guid timeline = f.AddTimeline();
        WorkflowStep step = f.AddAnalyze(1, Source(timeline));
        string before = step.VideoAnalyzeConfigJson!;

        (int status, string json) = Read(await f.RunAsync(RunStartPricing.SavedWorkflow));

        status.Should().Be(400);
        json.Should().Contain("TIMELINE_SOURCE_DISABLED");
        (await f.Db.WorkflowSteps.AsNoTracking().SingleAsync(s => s.Id == step.Id)).VideoAnalyzeConfigJson.Should().Be(before);
    }

    [Fact]
    public async Task A_run_without_a_timeline_source_is_untouched_whatever_the_switch()
    {
        foreach (bool enabled in new[] { false, true })
        {
            var f = new Fixture(enabled);
            WorkflowStep step = f.AddAnalyze(1, "{\"kind\":\"ProjectFile\"}");
            string before = step.VideoAnalyzeConfigJson!;

            (await f.RunAsync(RunStartPricing.SavedWorkflow)).Outcome.IsRefused.Should().BeFalse();

            (await f.Db.WorkflowSteps.AsNoTracking().SingleAsync(s => s.Id == step.Id)).VideoAnalyzeConfigJson.Should().Be(before);
        }
    }

    [Fact]
    public void A_pinned_range_is_priced_as_compute_and_an_unpinned_one_at_the_ceiling()
    {
        Guid timeline = Guid.NewGuid();
        WorkflowStep Step(string source) => new()
        {
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = "{\"source\":" + source + "}"
        };

        long oneMinute = SourceFootageCredits.TimelineRenderMillis(Step(Source(timeline, 1, 0, 1800)), SeedProfilePricer.Instance);
        long twoMinutes = SourceFootageCredits.TimelineRenderMillis(Step(Source(timeline, 1, 0, 3600)), SeedProfilePricer.Instance);

        oneMinute.Should().BeGreaterThan(0);
        twoMinutes.Should().BeGreaterThan(oneMinute);
        long ceiling = SourceFootageCredits.TimelineRenderMillis(Step(Source(timeline)), SeedProfilePricer.Instance);
        ceiling.Should().BeGreaterThan(twoMinutes);
        SourceFootageCredits.TimelineRenderMillis(new WorkflowStep { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\"" }, SeedProfilePricer.Instance)
            .Should().Be(ceiling);
        SourceFootageCredits.TimelineRenderMillis(Step("{\"kind\":\"ProjectFile\"}"), SeedProfilePricer.Instance).Should().Be(0);
    }

    [Fact]
    public void An_unreadable_config_is_priced_at_the_worst_case_encode_of_the_default_max_seconds()
    {
        WorkflowStep noFrames = new() { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\"}}" };
        long worstCase = SourceFootageCredits.TimelineRenderMillis(noFrames, SeedProfilePricer.Instance);
        WorkflowStep unreadableNamingARange = new() { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\"" };
        WorkflowStep unreadableNumeric = new() { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "{\"source\":{\"kind\":" + (int)VideoSourceKind.TimelineRange };
        WorkflowStep unreadablePlain = new() { StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = "not json" };

        SourceFootageCredits.TimelineRenderMillis(unreadableNamingARange, SeedProfilePricer.Instance).Should().BePositive().And.Be(worstCase);
        SourceFootageCredits.TimelineRenderMillis(unreadableNumeric, SeedProfilePricer.Instance).Should().Be(worstCase);
        SourceFootageCredits.TimelineRenderMillis(unreadablePlain, SeedProfilePricer.Instance).Should().Be(0);
    }

    [Fact]
    public async Task A_timeline_source_must_name_a_timeline_of_the_same_project_at_save()
    {
        var f = new Fixture();
        Guid own = f.AddTimeline();
        Guid foreign = f.AddTimeline(projectId: f.OtherProject.Id);
        await f.Db.SaveChangesAsync();
        CreateWorkflowStepRequest Request(Guid id) => new(
            Guid.NewGuid(), 1, null, null, StepType: "VideoAnalyze",
            VideoAnalyzeConfigJson: "{\"source\":" + Source(id) + "}");

        (await TimelineSourceSaveValidator.ValidateAsync(f.Db, f.Project.Id, [Request(own)], CancellationToken.None)).Should().BeEmpty();
        (await TimelineSourceSaveValidator.ValidateAsync(f.Db, f.Project.Id, [Request(foreign)], CancellationToken.None))
            .Should().ContainSingle().Which.Should().Contain("not in this project");
        TimelineSourceSaveValidator.Validate(f.Db, f.Project.Id, [Request(foreign)]).Should().ContainSingle();
        TimelineSourceSaveValidator.Validate(f.Db, f.Project.Id, [Request(own) with { VideoAnalyzeConfigJson = "{\"source\":" + Source(own) + ",\"SOURCE\":{}}" }])
            .Should().ContainSingle().Which.Should().Contain("could not be read");
        TimelineSourceSaveValidator.Validate(f.Db, f.Project.Id, [Request(Guid.NewGuid())]).Should().ContainSingle();
    }

    private static WorkflowStep AnalyzeWith(string configJson) =>
        new() { StepOrder = 1, StepType = StepType.VideoAnalyze, VideoAnalyzeConfigJson = configJson };

    [Theory]
    [InlineData("numeric")]
    [InlineData("escaped")]
    public void A_timeline_kind_written_numerically_or_with_escapes_is_a_timeline_source_and_is_priced(string form)
    {
        string kind = form == "numeric" ? ((int)VideoSourceKind.TimelineRange).ToString() : "\"Timeline\\u0052ange\"";
        string config = "{\"source\":{\"kind\":" + kind + ",\"timelineId\":\"" + Guid.NewGuid() + "\"}}";
        WorkflowStep step = AnalyzeWith(config);

        TimelineSourcePinning.HasTimelineSource([step]).Should().BeTrue();
        SourceFootageCredits.TimelineRenderMillis(step, SeedProfilePricer.Instance).Should().BeGreaterThan(0);
    }

    [Fact]
    public void A_repeated_key_ignoring_case_is_unreadable_even_when_the_kind_is_escaped()
    {
        WorkflowStep step = AnalyzeWith("{\"source\":{\"kind\":\"Timeline\\u0052ange\"},\"Source\":{\"kind\":\"ProjectFile\"}}");

        TimelineSourceConfig.IsUnreadable(step).Should().BeTrue();
        TimelineSourceConfig.SlotsOf(step).Should().BeEmpty();
    }

    [Fact]
    public void A_config_that_does_not_parse_is_priced_at_the_ceiling_whatever_it_spells()
    {
        long ceiling = SourceFootageCredits.TimelineRenderMillis(
            AnalyzeWith("{\"source\":{\"kind\":\"Timeline\\u0052ange\""), SeedProfilePricer.Instance);

        ceiling.Should().BeGreaterThan(0);
    }
}
