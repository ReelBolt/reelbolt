#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.Video.Parity.SeamParityRealFfmpegTests;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public partial class EditRoomDecisionParityTests
{
    private const string RenderAnalysisKey = "projects/p/agentFiles/video-analysis/e/step-1-analysis.json";

    private static async Task<Resolved> ResolveThroughRenderAsync(string decisionOutput)
    {
        VideoAnalysisArtifact artifact = Artifact();
        var workspace = new Mock<IProjectFileWorkspace>();
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, _, dest, _) =>
            {
                File.WriteAllText(dest, JsonSerializer.Serialize(artifact, ConfigJson));
                return Task.CompletedTask;
            });

        WorkflowStep analyze = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze };
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.ResolveRunTimeline,
            PlanConfigJson = JsonSerializer.Serialize(
                new RunTimelineStepConfig(
                    Version: 1,
                    Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
                    AnalysisStepOrder: 1,
                    PrePaddingMs: 0,
                    PostPaddingMs: 0), ConfigJson)
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [analyze, step],
            AccumulatedOutput = decisionOutput,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: RenderAnalysisKey),
                new StepOutputHistoryEntry(2, "Decision", decisionOutput)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        using PlanToRenderHarness harness = new();
        PlanToRenderRun run = await harness.RunAsync(artifact, context, workspace, scopes => RunTimelinePlannerTests.CreateExecutor(workspace, scopeFactory: scopes));
        if (run.Plan.Status == StepStatus.Completed)
            run.Render!.Status.Should().Be(StepStatus.Completed, run.Render.ErrorDetails ?? run.Render.Output);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(run.Plan.Output) ?? [];
        return new Resolved(run.Plan, spans, run.CommittedActions);
    }

    [Fact]
    public async Task The_same_decision_from_the_room_and_from_a_solo_editor_resolves_to_the_identical_run_timeline_on_the_render()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed, because: roomResult.ErrorDetails ?? roomResult.Output);

        Resolved fromRoom = await ResolveThroughRenderAsync(roomResult.Output);
        Resolved fromSolo = await ResolveThroughRenderAsync(TwoShotDecision);

        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Result.ErrorDetails ?? fromRoom.Result.Output);
        fromSolo.Result.Status.Should().Be(StepStatus.Completed, because: fromSolo.Result.ErrorDetails ?? fromSolo.Result.Output);
        ActionsJson(fromRoom.Actions).Should().Be(ActionsJson(fromSolo.Actions), "the room's decision and the solo editor's are the same run timeline");
        SpansJson(fromRoom.Spans).Should().Be(SpansJson(fromSolo.Spans));
    }

    [Fact]
    public async Task The_room_proceeds_as_a_decision_source_on_the_new_engine_and_writes_no_lane_itself_on_the_render()
    {
        bool? hostVisible = null;
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: true,
            directorDecision: () => TwoShotDecision, observedHost: visible => hostVisible = visible);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed, because: result.ErrorDetails ?? result.Output);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("keep").GetArrayLength().Should().Be(2, "the room hands over its structured decision");

        room.Host.Verify(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never,
            "a room is a decision source, never a lane writer");

        Resolved folded = await ResolveThroughRenderAsync(result.Output);
        folded.Result.Status.Should().Be(StepStatus.Completed, because: folded.Result.ErrorDetails ?? folded.Result.Output);
        folded.Actions.Should().NotBeEmpty("the fold, not the room, writes the lanes");
    }

    [Fact]
    public async Task A_room_that_falls_back_to_the_solo_editor_resolves_like_the_solo_editor_on_the_render()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)), newEngine: false,
            chatFault: () => new InvalidOperationException("no chat-capable provider configured"),
            soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        Resolved resolved = await ResolveThroughRenderAsync(result.Output);
        Resolved solo = await ResolveThroughRenderAsync(TwoShotDecision);
        resolved.Result.Status.Should().Be(StepStatus.Completed);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson(solo.Actions));
    }

    [Fact]
    public async Task An_empty_decision_is_retried_then_deferred_to_the_solo_editor_and_resolves_on_the_render()
    {
        const string empty = """{"keep":[],"editRationale":"nothing","suggestedTitle":"Empty"}""";
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true, attempts: 2)), newEngine: false,
            directorDecision: () => empty, soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        room.Registry.Verify(r => r.GetByType(AgentType.VideoEditDirector, null), Times.Once);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
        {
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32().Should().Be(2, "the empty Keep list is sent back once and deferred after the last attempt");
        }

        Resolved resolved = await ResolveThroughRenderAsync(result.Output);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveThroughRenderAsync(TwoShotDecision)).Actions));
    }

    [Fact]
    public async Task A_decision_naming_unknown_ids_is_dropped_then_deferred_to_the_solo_editor_and_resolves_on_the_render()
    {
        const string unknown = """{"keep":[{"fromId":"zz9","toId":"zz9","reason":"invented"}],"editRationale":"invented","suggestedTitle":"Unknown"}""";
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)), newEngine: false,
            directorDecision: () => unknown, soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
        {
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();
            doc.RootElement.GetProperty("keep").EnumerateArray()
                .Select(k => k.GetProperty("fromId").GetString() ?? string.Empty)
                .Should().NotContain("zz9", "the invented id never reaches the decision or the timeline");
        }

        Resolved resolved = await ResolveThroughRenderAsync(result.Output);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveThroughRenderAsync(TwoShotDecision)).Actions));
    }

    [Fact]
    public async Task A_failing_room_turn_does_not_kill_the_step_and_still_resolves_on_the_render()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)), newEngine: false,
            chat: () => new FaultingChatClient(),
            soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        Resolved resolved = await ResolveThroughRenderAsync(result.Output);
        resolved.Result.Status.Should().Be(StepStatus.Completed);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveThroughRenderAsync(TwoShotDecision)).Actions));
    }

    [X264Fact]
    public async Task The_room_and_the_solo_editor_film_identically_with_real_ffmpeg_where_the_picture_changes_on_the_render()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed);

        Resolved fromRoom = await ResolveThroughRenderAsync(roomResult.Output);
        Resolved fromSolo = await ResolveThroughRenderAsync(TwoShotDecision);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Result.ErrorDetails ?? fromRoom.Result.Output);

        double[] times = [0.2, 0.6, 1.2, 1.6];
        string soloFilm = await RenderFilm(Fold(fromSolo) with { Name = "solo" });
        string soloFilmAgain = await RenderFilm(Fold(fromSolo) with { Name = "solo" });
        string roomFilm = await RenderFilm(Fold(fromRoom) with { Name = "room" });

        Seen solo = Look(soloFilm, times), soloAgain = Look(soloFilmAgain, times), fromTheRoom = Look(roomFilm, times);
        (double basePicture, double baseSound, double baseLength) = Gap(solo, soloAgain);
        (double picture, double sound, double length) = Gap(fromTheRoom, solo);

        picture.Should().BeLessThanOrEqualTo(basePicture + 0.01, $"the two-compile baseline is {basePicture:0.0}; the room's film matches it");
        sound.Should().BeLessThanOrEqualTo(baseSound + 0.01, $"the two-compile baseline is {baseSound:0.0}");
        length.Should().BeLessThanOrEqualTo(baseLength + 0.01, "the room's film is as long as the solo editor's");
        Math.Abs(solo.Picture[0][0] - solo.Picture[2][0]).Should().BeGreaterThan(8, "the kept spans cut from one source stretch to another: the picture changes");
    }
}
