#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The compile itself, run on the new engine with program fades: the run timeline it commits carries the fades it resolved (its own fold is
/// given the kept plan, so nothing is dropped and the step does not fail), its output keeps the plan, and a fold from the stored artifact plus
/// that output (a resume, a change request, a replay) gives the same document as the compile's own fold.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class VideoCompileProgramPlanShadowTests
{
    private static readonly Guid ProjectId = VideoCompileReelFeatureTests.ProjectId;
    private static readonly Guid SourceFile = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");

    private sealed class FoldingWriter(ShadowAnchorsRegistry registry) : IRunTimelineWriter
    {
        public string? SeedJson { get; private set; }
        public List<TimelineAction> Actions { get; } = [];
        public EditTimeline? Folded { get; private set; }

        public Task<RunTimelineHead> EnsureAsync(Guid executionId, string seedDocumentJson, CancellationToken ct)
        {
            SeedJson = seedDocumentJson;
            return Task.FromResult(new RunTimelineHead(executionId, ProjectId, 0, 1, seedDocumentJson));
        }

        public Task<TimelineCommitResult> CommitAsync(TimelineCommitRequest request, CancellationToken ct)
        {
            Actions.AddRange(request.Actions);
            EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(SeedJson!, EditTimelineJson.Options)!;
            ITimelineAnchors anchors = registry.Get(request.ExecutionId) ?? new NoTimelineAnchors();
            TimelineBatch batch = new(Guid.NewGuid(), request.ExecutionId, request.StepResultId, null, null, null, null, null,
                TimelineBatchMode.Replace, 0, 1, 1, 0, request.Actions);
            TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(seed, [batch]);
            Folded = folded.Document;
            return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), folded.Dropped, 1));
        }

        public Task<TimelineSupersedeResult> SupersedeAsync(Guid executionId, Guid stepResultId, CancellationToken ct) =>
            Task.FromResult(new TimelineSupersedeResult(TimelineSupersedeOutcome.NothingToSupersede, 0, 0));
    }

    private static VideoAnalysisArtifact Artifact() => ReelCompileFixture.SingleSourceArtifact(10.0) with
    {
        Sources = [new VideoAnalysisSourceInfo(0, "k", new VideoAnalysisMedia(10, 30, 1, 1920, 1080, "h264", "aac"), ProjectFileId: SourceFile)]
    };

    private static string Json(EditTimeline document) => JsonSerializer.Serialize(document, EditTimelineJson.Options);

    [Fact]
    public async Task A_new_engine_compile_with_program_fades_commits_them_keeps_the_plan_and_a_refold_matches()
    {
        ShadowAnchorsRegistry registry = new();
        FoldingWriter writer = new(registry);
        ReelCompileFixture fixture = new(Artifact()) { TimelineWriter = writer, AnchorsRegistry = registry };
        fixture.OtherSteps.Add(new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 9,
            StepType = StepType.TimelineRender,
            TimelineRenderConfigJson = $"{{\"{RunTimelineConfigKeys.UseRunTimeline}\":true}}"
        });
        fixture.Config = c => c with
        {
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            ShadowTimeline = true,
            ShadowOnly = true,
            ProgramFadeInMs = 500,
            ProgramFadeOutMs = 1250,
            ProgramAudioFadeInMs = 300,
            ProgramAudioFadeOutMs = 750
        };

        StepExecutionResult result = await fixture.RunAsync(ReelCompileFixture.DecisionJson("s0"));

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        writer.Actions.Should().Contain(a => a.Kind == TimelineActionKind.SetProgramFades);
        ProgramFades? committed = writer.Folded!.Settings.Program?.Fades;
        committed.Should().NotBeNull("the compile's own fold is given the plan it resolved");
        (committed!.VideoInMs, committed.VideoOutMs, committed.AudioInMs, committed.AudioOutMs).Should().Be((500d, 1250d, 300d, 750d));

        JsonObject output = fixture.Output!;
        output[RunTimelineProgramPlan.Member].Should().NotBeNull("the plan is kept for later folds");
        RunTimelineProgramPlan.IsMissing(output.ToJsonString()).Should().BeFalse();
        FootageAnchors stored = new(Artifact());
        FootageAnchorsPart.ApplyKept(stored, null, null, RunTimelineProgramPlan.Read(output.ToJsonString()), null, RunTimelineResolvedSpans.Read(output.ToJsonString()));
        EditTimeline seed = JsonSerializer.Deserialize<EditTimeline>(writer.SeedJson!, EditTimelineJson.Options)!;
        TimelineBatch batch = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, null, TimelineBatchMode.Replace, 0, 1, 1, 0, writer.Actions);
        TimelineFoldResult refold = new TimelineFold(new TimelinePrimitives(), stored).Fold(seed, [batch]);
        refold.Dropped.Should().BeEmpty();
        Json(refold.Document).Should().Be(Json(writer.Folded));
    }
}
