#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The <see cref="StepType.ResolveRunTimeline"/> step contract: it reads the analysis artifact and the story decision by their step references, writes
/// one <c>Replace</c> batch keyed to the step for the cut lane and keeps <c>resolvedSpans</c> in its own output; a retry replaces its batch; a missing
/// artifact or an unreadable decision fails with <c>RENDER_PART_UNSUPPORTED</c>; no writer fails with <c>RENDER_NOT_WRITTEN</c>; it is never cacheable.
/// </summary>
public class ResolveRunTimelineStepExecutorTests
{
    private static readonly Guid ProjectId = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private const string AnalysisKey = VideoCompileReelFeatureTests.AnalysisKey;

    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.ShotsArtifact(5, 5, 5, 5) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(20, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: Guid.NewGuid())]
    };

    private static string Decision() => JsonSerializer.Serialize(new
    {
        keep = new object[]
        {
            new { fromId = "s0", toId = "s0", reason = "a" },
            new { fromId = "s2", toId = "s2", reason = "b" }
        },
        editRationale = "test",
        suggestedTitle = "Test"
    });

    private sealed record Harness(
        ResolveRunTimelineStepExecutor Executor,
        ShadowAnchorsRegistry Registry,
        List<TimelineCommitRequest> Commits);

    private static Harness Build(bool registerWriter = true, WorkflowEngineDbContext? db = null, VideoAnalysisArtifact? artifact = null)
    {
        var workspace = new Mock<IProjectFileWorkspace>();
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, key, dest, _, _) =>
            {
                if (key == AnalysisKey)
                    File.WriteAllText(dest, JsonSerializer.Serialize(artifact ?? Artifact(), ConfigJson));
                else
                    throw new FileNotFoundException(key);
                return Task.CompletedTask;
            });

        var registry = new ShadowAnchorsRegistry();
        List<TimelineCommitRequest> commits = [];
        var writer = new Mock<IRunTimelineWriter>();
        writer
            .Setup(w => w.EnsureAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, CancellationToken>((execution, seed, _) => Task.FromResult(new RunTimelineHead(execution, ProjectId, 0, 1, seed)));
        writer
            .Setup(w => w.CommitAsync(It.IsAny<TimelineCommitRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TimelineCommitRequest, CancellationToken>((request, _) =>
            {
                commits.Add(request);
                return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
            });

        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(registerWriter ? writer.Object : null);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(registry);
        if (db is not null)
            provider.Setup(p => p.GetService(typeof(WorkflowEngineDbContext))).Returns(db);
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        var executor = new ResolveRunTimelineStepExecutor(workspace.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        return new Harness(executor, registry, commits);
    }

    private static StepExecutionContext Context(WorkflowStep step, string? decisionJson = null, bool hasAnalysisKey = true, Guid? projectId = null,
        IReadOnlyList<StepOutputHistoryEntry>? extraHistory = null)
    {
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = projectId ?? ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = decisionJson ?? Decision(),
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: hasAnalysisKey ? AnalysisKey : null),
                new StepOutputHistoryEntry(2, "StoryEditor", decisionJson ?? Decision()),
                .. (extraHistory ?? [])
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static WorkflowStep Step() => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 3,
        StepType = StepType.ResolveRunTimeline,
        VideoCompileConfigJson = JsonSerializer.Serialize(new VideoCompileStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            PrePaddingMs: 0,
            PostPaddingMs: 0), ConfigJson)
    };

    private static readonly DateTime Marker = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);

    private static async Task<(WorkflowEngineDbContext Db, Guid ProjectId, Guid ResultId)> SeedAsync(DateTime firstStart, DateTime executed)
    {
        WorkflowEngineDbContext db = new(new DbContextOptionsBuilder<WorkflowEngineDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid projectId = Guid.NewGuid(), resultId = Guid.NewGuid();
        WorkflowExecution run = new() { Id = Guid.NewGuid(), ProjectId = projectId, FirstStartedAt = firstStart };
        db.Projects.Add(new Project { Id = projectId, Name = "p", ContentQuarantinedAt = Marker });
        db.WorkflowExecutions.Add(run);
        db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = resultId,
            WorkflowExecutionId = run.Id,
            WorkflowStepId = Guid.NewGuid(),
            Status = StepStatus.Completed,
            ExecutedAt = executed,
            ArtifactStorageKey = AnalysisKey
        });
        await db.SaveChangesAsync();
        return (db, projectId, resultId);
    }

    private static WorkflowStep ExplicitStep(Guid resultId) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 3,
        StepType = StepType.ResolveRunTimeline,
        VideoCompileConfigJson = JsonSerializer.Serialize(new VideoCompileStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            AnalysisStepResultId: resultId,
            PrePaddingMs: 0,
            PostPaddingMs: 0), ConfigJson)
    };

    [Theory]
    [InlineData(3600, 3600, true)]
    [InlineData(-3600, -3600, false)]
    [InlineData(3600, -3600, false)]
    public async Task An_explicit_analysis_result_is_refused_when_it_may_predate_the_quarantine_marker(
        int firstStartOffset, int executedOffset, bool allowed)
    {
        (WorkflowEngineDbContext db, Guid projectId, Guid resultId) = await SeedAsync(Marker.AddSeconds(firstStartOffset), Marker.AddSeconds(executedOffset));
        Harness harness = Build(db: db);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(ExplicitStep(resultId), projectId: projectId));

        if (allowed)
        {
            result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
            harness.Commits.Should().ContainSingle();
        }
        else
        {
            result.Status.Should().Be(StepStatus.Failed);
            result.FailureCode.Should().Be("ANALYSIS_NOT_FOUND", "the same named refusal the compile gives a result that may predate the marker");
            harness.Commits.Should().BeEmpty("nothing is written over a refused analysis");
        }
    }

    [Fact]
    public async Task It_reads_the_artifact_and_the_decision_by_step_and_writes_one_replace_batch_of_the_cut_keyed_to_the_step()
    {
        Harness harness = Build();
        WorkflowStep step = Step();

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(step));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        harness.Commits.Should().ContainSingle();
        TimelineCommitRequest commit = harness.Commits[0];
        commit.Mode.Should().Be(TimelineBatchMode.Replace);
        commit.WorkflowStepId.Should().Be(step.Id);
        commit.Actions.Should().NotBeEmpty().And.OnlyContain(a => a.Kind == TimelineActionKind.KeepSpans);

        JsonObject output = JsonNode.Parse(result.Output)!.AsObject();
        IReadOnlyList<AnchorResolvedSpan>? spans = RunTimelineResolvedSpans.Read(output.ToJsonString());
        spans.Should().NotBeNull();
        spans!.Should().HaveCount(2, "s0 and s2 are two separate resolved spans with a gap between them");
        spans.Select(s => (s.Id, s.Kind, s.SourceStartSec, s.SourceEndSec))
            .Should().Equal(("rs0", "footage", 0.0, 5.0), ("rs1", "footage", 10.0, 15.0));
    }

    [Fact]
    public async Task A_retry_replaces_its_batch_rather_than_stacking()
    {
        Harness harness = Build();
        WorkflowStep step = Step();

        await harness.Executor.ExecuteAsync(Context(step));
        await harness.Executor.ExecuteAsync(Context(step));

        harness.Commits.Should().HaveCount(2);
        harness.Commits.Should().OnlyContain(c => c.Mode == TimelineBatchMode.Replace && c.WorkflowStepId == step.Id);
    }

    [Fact]
    public async Task A_missing_artifact_fails_with_ANALYSIS_NOT_FOUND_and_is_not_retried()
    {
        Harness harness = Build();
        WorkflowStep step = Step();
        StepExecutionContext context = Context(step, hasAnalysisKey: false);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("ANALYSIS_NOT_FOUND");
        result.Retryable.Should().BeFalse();
        harness.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unreadable_decision_fails_with_RENDER_PART_UNSUPPORTED()
    {
        Harness harness = Build();

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(Step(), decisionJson: "not json"));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_PART_UNSUPPORTED");
        result.Retryable.Should().BeFalse();
    }

    [Fact]
    public async Task No_writer_registered_fails_with_RENDER_NOT_WRITTEN_and_is_retried()
    {
        Harness harness = Build(registerWriter: false);

        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(Step()));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_NOT_WRITTEN");
        result.Retryable.Should().BeTrue();
    }

    [Fact]
    public void While_the_switch_is_off_a_recipe_holding_the_step_is_refused()
    {
        NewEngine.StartRefusal? refusal = NewEngine.CheckStart(enabled: false, hasSnapshot: false, templateKey: null, [Step()]);

        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(NewEngine.OffCode);
    }

    [Fact]
    public void The_step_is_never_cacheable()
    {
        WorkflowStep step = Step();
        step.InputMappingJson = "{\"lanes\":{\"reads\":[\"Cut\"],\"writes\":[\"Cut\"]}}";

        new StepCachePolicy().IsCacheable(step).Should().BeFalse();
    }

    private static VideoAnalysisArtifact EventArtifact(int width = 1920, int height = 1080) => Artifact() with
    {
        Events = [new VideoAnalysisRenderEvent("e0", "hit", "hit", 30, 1.0, SourceIndex: 0, Type: "Hit", Origin: "Pixels", Strength: 0.9)],
        OfferedEventIds = ["e0"],
        Words = [new VideoAnalysisWord("w0", 1.0, 2.0, "word", 0)],
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(20, 30, 1, width, height, "h264", "aac"), ProjectFileId: Guid.NewGuid())]
    };

    private static WorkflowStep MotionStep(VideoOutputFormat format) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 3,
        StepType = StepType.ResolveRunTimeline,
        VideoCompileConfigJson = JsonSerializer.Serialize(new VideoCompileStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            PrePaddingMs: 0,
            PostPaddingMs: 0) with
        {
            Mode = VideoCompileMode.Reencode,
            OutputFormat = format,
            OutputFit = VideoOutputFit.Crop,
            EnableMotion = true,
            MotionPlan = new ExtractInputRef(ExtractInputSource.Step, StepOrder: 4)
        }, ConfigJson)
    };

    private const string PlainMotionPlan = """{"cues":[{"eventId":"e0","action":"PunchIn","reasonKind":"Event","reasonRef":"e0","reason":"impact"}]}""";

    private const string QuoteFallbackMotionPlan = "{'cues':[{'eventId':'e0','action':'PunchIn','reasonKind':'Event','reasonRef':'e0','reason':'impact'}]}";

    private const string EmphasisMotionPlan = """{"cues":[{"eventId":"","action":"PunchIn","reasonKind":"Emphasis","reasonRef":"w0","reason":"key word"}]}""";

    private static StepExecutionContext MotionContext(WorkflowStep step, string plan = PlainMotionPlan) =>
        Context(step, extraHistory: [new StepOutputHistoryEntry(4, "Motion", plan)]);

    [Fact]
    public async Task A_motion_plan_move_on_a_source_the_format_would_fit_is_refused_by_name()
    {
        Harness harness = Build(artifact: EventArtifact());

        StepExecutionResult result = await harness.Executor.ExecuteAsync(MotionContext(MotionStep(VideoOutputFormat.Vertical)));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("source 1")
            .And.Contain(VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit)))
            .And.NotContain("e0");
        harness.Commits.Should().BeEmpty("nothing is rendered from a refused frame");
    }

    [Fact]
    public async Task A_quote_fallback_motion_plan_is_read_as_the_compile_reads_it_and_refused()
    {
        Harness harness = Build(artifact: EventArtifact());

        StepExecutionResult result = await harness.Executor.ExecuteAsync(MotionContext(MotionStep(VideoOutputFormat.Vertical), QuoteFallbackMotionPlan));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("source 1").And.Contain(VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit)));
        harness.Commits.Should().BeEmpty("a plan the compile applies can never slip past the guard");
    }

    [Fact]
    public async Task An_emphasis_move_on_a_source_the_format_would_fit_is_refused_by_name()
    {
        Harness harness = Build(artifact: EventArtifact());

        StepExecutionResult result = await harness.Executor.ExecuteAsync(MotionContext(MotionStep(VideoOutputFormat.Vertical), EmphasisMotionPlan));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("source 1")
            .And.Contain(VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit)))
            .And.NotContain("w0");
        harness.Commits.Should().BeEmpty("the emphasis cue reframes the word's source, so the fit cannot be laid on it");
    }

    [Fact]
    public async Task A_motion_plan_that_cannot_be_read_is_refused_rather_than_treated_as_no_moves()
    {
        Harness harness = Build(artifact: EventArtifact());

        StepExecutionResult result = await harness.Executor.ExecuteAsync(
            MotionContext(MotionStep(VideoOutputFormat.Vertical), """{"cues": [1,]}"""));

        result.Status.Should().Be(StepStatus.Failed);
        result.FailureCode.Should().Be("RENDER_SETTING_UNAVAILABLE");
        result.ErrorDetails.Should().Contain("could not be read")
            .And.Contain(VideoCompileParityInventory.LabelOf(nameof(VideoCompileStepConfig.OutputFit)));
        harness.Commits.Should().BeEmpty();
    }

    [Fact]
    public async Task An_identity_format_fit_lets_the_motion_plan_move_through()
    {
        Harness harness = Build(artifact: EventArtifact(width: 1080, height: 1920));

        StepExecutionResult result = await harness.Executor.ExecuteAsync(MotionContext(MotionStep(VideoOutputFormat.Vertical)));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        harness.Commits.Should().ContainSingle();
    }

    [Fact]
    public async Task Its_output_carries_resolved_spans_and_no_other_kept_member()
    {
        Harness harness = Build();
        StepExecutionResult result = await harness.Executor.ExecuteAsync(Context(Step()));

        JsonObject output = JsonNode.Parse(result.Output)!.AsObject();
        output.ContainsKey(RunTimelineResolvedSpans.Member).Should().BeTrue();
        output.ContainsKey(RunTimelineProgramPlan.Member).Should().BeFalse();
        output.ContainsKey("graphics").Should().BeFalse();
        output.ContainsKey(RunTimelineVoiceMix.Member).Should().BeFalse();
    }
}
