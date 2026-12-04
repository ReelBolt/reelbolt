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

/// <summary>
/// The edit room as a decision source: the same decision it hands over and the same decision a solo story editor hands over resolve to the
/// identical run timeline (and render to the identical film), and the room's failure paths still land on a resolvable decision. On a new-engine
/// snapshot the room proceeds as a decision source, writes no lane itself, and sees no timeline host while its director runs; the resolve step folds
/// its decision.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class EditRoomDecisionParityTests : IDisposable
{
    private static readonly Guid ProjectId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid FilmFile = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000e9");
    private static readonly AssetRef Film = new(AssetRefKind.ProjectFile, FilmFile, null);

    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly string _work = Path.Combine(Path.GetTempPath(), "editroom-parity-" + Guid.NewGuid().ToString("N"));

    public EditRoomDecisionParityTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static VideoAnalysisArtifact Artifact()
    {
        VideoAnalysisMedia media = new(4, 30, 1, 320, 180, "h264", "aac");
        return new VideoAnalysisArtifact(
            Version: 2,
            Media: media,
            Shots: [new("s0", 0, 1), new("s1", 1, 2), new("s2", 2, 3), new("s3", 3, 4)],
            SilenceSpans: [],
            Segments: [],
            Words: [],
            OfferedIds: ["s0", "s1", "s2", "s3"],
            Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
            Sources: [new VideoAnalysisSourceInfo(0, "k", media, ProjectFileId: FilmFile)]);
    }

    private const string TwoShotDecision = """{"keep":[{"fromId":"s0","toId":"s0","reason":"a"},{"fromId":"s2","toId":"s2","reason":"b"}],"editRationale":"parity","suggestedTitle":"Parity"}""";

    private static string ViewJson() => JsonSerializer.Serialize(new
    {
        view = new
        {
            shots = new object[]
            {
                new { id = "s0", startSec = 0.0, endSec = 1.0, durationSec = 1.0 },
                new { id = "s1", startSec = 1.0, endSec = 2.0, durationSec = 1.0 },
                new { id = "s2", startSec = 2.0, endSec = 3.0, durationSec = 1.0 },
                new { id = "s3", startSec = 3.0, endSec = 4.0, durationSec = 1.0 }
            },
            silences = Array.Empty<object>(),
            segments = Array.Empty<object>()
        },
        meta = new { offeredIdCount = 4 }
    });

    private static WorkflowStep RoomStep(string configJson) => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 2,
        StepType = StepType.EditRoom,
        EditRoomConfigJson = configJson
    };

    private static WorkflowStep NewEngineRender() => new()
    {
        Id = Guid.NewGuid(),
        StepOrder = 3,
        StepType = StepType.TimelineRender,
        TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}"""
    };

    private static StepExecutionContext Context(string configJson, bool newEngine, IReadOnlyList<StepOutputHistoryEntry>? history = null)
    {
        WorkflowStep step = RoomStep(configJson);
        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = newEngine ? [step, NewEngineRender()] : [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history ?? [new StepOutputHistoryEntry(1, "Analyze", ViewJson())],
            CurrentStepIndex = 1,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static EditRoomStepConfig RoomConfig(bool fallback = true, int attempts = 2) => new(
        View: new ExtractInputRef(ExtractInputSource.Previous),
        Seats: [new EditRoomSeat("Seat0", "first")],
        Rounds: 1,
        MaxTurns: 2,
        Termination: EditRoomTerminationMode.FixedTurns,
        RoomTimeoutSeconds: 20,
        PersistTranscript: false,
        FallbackToSoloEditor: fallback,
        MaxSynthesisAttempts: attempts);

    private static string ConfigText(EditRoomStepConfig config) => JsonSerializer.Serialize(config, ConfigJson);

    private sealed record RoomRun(EditRoomStepExecutor Executor, Mock<IAgentChatClientProvider> Chat, Mock<IAgentRegistry> Registry, Mock<ITimelineHost> Host, StepExecutionContext Context);

    private static RoomRun BuildRoom(string configJson, bool newEngine, Func<string>? directorDecision = null, string prose = "Let's keep s0 and s2.", Func<Exception?>? chatFault = null, string? soloDecision = null, Func<IChatClient>? chat = null, Action<bool>? observedHost = null)
    {
        var chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        var registry = new Mock<IAgentRegistry>();
        var workspace = new Mock<IProjectFileWorkspace>();
        var host = new Mock<ITimelineHost>();
        host.Setup(h => h.StepId).Returns(Guid.NewGuid());
        host.Setup(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimelineCommitResult(true, [], [], 1));
        host.Setup(h => h.ListBatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<TimelineBatch>());

        if (chatFault?.Invoke() is { } fault)
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ThrowsAsync(fault);
        else if (chat is not null)
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(chat());
        else
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProseChatClient(prose));

        if (directorDecision is not null)
        {
            var director = new Mock<IReelBoltAgent>();
            director
                .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns(async (string _, Guid? _, CancellationToken ct) =>
                {
                    observedHost?.Invoke(TimelineStepAmbient.Host is not null);
                    if (TimelineStepAmbient.Host is { } visible)
                        await visible.CommitAsync([], 0, ct);
                    return new AgentRunResult { Output = directorDecision(), Success = true };
                });
            registry.Setup(r => r.GetByType(AgentType.VideoEditDirector, null)).Returns(director.Object);
        }

        var solo = new Mock<IReelBoltAgent>();
        solo
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = soloDecision ?? TwoShotDecision, Success = true });
        registry.Setup(r => r.GetByType(AgentType.VideoStoryEditor, null)).Returns(solo.Object);

        var executor = new EditRoomStepExecutor(
            chatClients.Object, toolProvider.Object, registry.Object, workspace.Object,
            new WorkflowExecutionContextAccessor(),
            NullLogger<EditRoomStepExecutor>.Instance,
            null!);
        return new RoomRun(executor, chatClients, registry, host, Context(configJson, newEngine));
    }

    private static async Task<StepExecutionResult> RunRoom(RoomRun run)
    {
        using IDisposable scope = TimelineStepAmbient.Enter(run.Host.Object);
        return await run.Executor.ExecuteAsync(run.Context);
    }

    private sealed record Resolved(StepExecutionResult Result, IReadOnlyList<AnchorResolvedSpan> Spans, IReadOnlyList<TimelineAction> Actions);

    private static async Task<Resolved> ResolveAsync(string decisionOutput)
    {
        VideoAnalysisArtifact artifact = Artifact();
        var workspace = new Mock<IProjectFileWorkspace>();
        workspace
            .Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, long, CancellationToken>((_, _, dest, _, _) =>
            {
                File.WriteAllText(dest, JsonSerializer.Serialize(artifact, ConfigJson));
                return Task.CompletedTask;
            });

        List<TimelineAction> actions = [];
        var writer = new Mock<IRunTimelineWriter>();
        writer.Setup(w => w.EnsureAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, CancellationToken>((execution, seed, _) => Task.FromResult(new RunTimelineHead(execution, ProjectId, 0, 1, seed)));
        writer.Setup(w => w.CommitAsync(It.IsAny<TimelineCommitRequest>(), It.IsAny<CancellationToken>()))
            .Returns<TimelineCommitRequest, CancellationToken>((request, _) =>
            {
                actions.AddRange(request.Actions);
                return Task.FromResult(new TimelineCommitResult(true, TimelineItemKeys.KeysFor(request.Actions), [], 1));
            });

        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IRunTimelineWriter))).Returns(writer.Object);
        provider.Setup(p => p.GetService(typeof(ShadowAnchorsRegistry))).Returns(new ShadowAnchorsRegistry());
        var scope = new Mock<IServiceScope>();
        scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(f => f.CreateScope()).Returns(scope.Object);

        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.ResolveRunTimeline,
            VideoCompileConfigJson = JsonSerializer.Serialize(
                new VideoCompileStepConfig(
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
            AllSteps = [step],
            AccumulatedOutput = decisionOutput,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: VideoCompileReelFeatureTests.AnalysisKey),
                new StepOutputHistoryEntry(2, "Decision", decisionOutput)
            ],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        var executor = new ResolveRunTimelineStepExecutor(workspace.Object, factory.Object, NullLogger<ResolveRunTimelineStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        IReadOnlyList<AnchorResolvedSpan> spans = RunTimelineResolvedSpans.Read(result.Output) ?? [];
        return new Resolved(result, spans, actions);
    }

    private static string ErrorCode(StepExecutionResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    private static string ActionsJson(IReadOnlyList<TimelineAction> actions) => JsonSerializer.Serialize(
        actions.Select(a => new
        {
            a.Kind,
            a.Lane,
            Ids = a.Ids.ToArray(),
            Words = a.Words.OrderBy(w => w.Key, StringComparer.Ordinal).Select(w => $"{w.Key}={w.Value}").ToArray(),
            a.Text,
            a.Reason,
            a.AuthorAgent
        }));

    private static string SpansJson(IReadOnlyList<AnchorResolvedSpan> spans) => JsonSerializer.Serialize(spans);

    [Fact]
    public async Task The_same_decision_from_the_room_and_from_a_solo_editor_resolves_to_the_identical_run_timeline()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed, because: roomResult.ErrorDetails ?? roomResult.Output);

        Resolved fromRoom = await ResolveAsync(roomResult.Output);
        Resolved fromSolo = await ResolveAsync(TwoShotDecision);

        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Result.ErrorDetails ?? fromRoom.Result.Output);
        fromSolo.Result.Status.Should().Be(StepStatus.Completed, because: fromSolo.Result.ErrorDetails ?? fromSolo.Result.Output);
        ActionsJson(fromRoom.Actions).Should().Be(ActionsJson(fromSolo.Actions), "the room's decision and the solo editor's are the same run timeline");
        SpansJson(fromRoom.Spans).Should().Be(SpansJson(fromSolo.Spans));
    }

    [Fact]
    public async Task The_room_proceeds_as_a_decision_source_on_the_new_engine_and_writes_no_lane_itself()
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

        Resolved folded = await ResolveAsync(result.Output);
        folded.Result.Status.Should().Be(StepStatus.Completed, because: folded.Result.ErrorDetails ?? folded.Result.Output);
        folded.Actions.Should().NotBeEmpty("the fold, not the room, writes the lanes");
    }

    [Fact]
    public async Task The_new_engine_hides_the_timeline_host_from_the_rooms_director_run()
    {
        bool? hostVisible = null;
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: true,
            directorDecision: () => TwoShotDecision, observedHost: visible => hostVisible = visible);
        await RunRoom(room);

        hostVisible.Should().BeFalse("the host-hiding line makes the room's synthesis run see no timeline host, so it cannot write a lane");
    }

    [Fact]
    public async Task With_the_new_engine_off_the_room_still_enters_the_timeline_host_for_its_director_run()
    {
        bool? hostVisible = null;
        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: false,
            directorDecision: () => TwoShotDecision, observedHost: visible => hostVisible = visible);
        await RunRoom(room);

        hostVisible.Should().BeTrue("with the switch off the old path is unchanged and the director may write");
    }

    [Fact]
    public async Task The_room_output_is_deterministic_across_runs_with_the_engine_off()
    {
        RoomRun first = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult firstResult = await RunRoom(first);

        RoomRun second = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult secondResult = await RunRoom(second);

        firstResult.Status.Should().Be(StepStatus.Completed);
        secondResult.Status.Should().Be(StepStatus.Completed);
        secondResult.Output.Should().Be(firstResult.Output, "the room's decision bytes are deterministic for the same inputs");
    }

    [Fact]
    public async Task A_room_that_falls_back_to_the_solo_editor_resolves_like_the_solo_editor()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)), newEngine: false,
            chatFault: () => new InvalidOperationException("no chat-capable provider configured"),
            soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        Resolved resolved = await ResolveAsync(result.Output);
        Resolved solo = await ResolveAsync(TwoShotDecision);
        resolved.Result.Status.Should().Be(StepStatus.Completed);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson(solo.Actions));
    }

    [Fact]
    public async Task An_empty_decision_is_retried_then_deferred_to_the_solo_editor_and_resolves()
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

        Resolved resolved = await ResolveAsync(result.Output);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveAsync(TwoShotDecision)).Actions));
    }

    [Fact]
    public async Task A_decision_naming_unknown_ids_is_dropped_then_deferred_to_the_solo_editor_and_resolves()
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

        Resolved resolved = await ResolveAsync(result.Output);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveAsync(TwoShotDecision)).Actions));
    }

    [Fact]
    public async Task A_failing_room_turn_does_not_kill_the_step_and_still_resolves()
    {
        RoomRun room = BuildRoom(ConfigText(RoomConfig(fallback: true)), newEngine: false,
            chat: () => new FaultingChatClient(),
            soloDecision: TwoShotDecision);
        StepExecutionResult result = await RunRoom(room);

        result.Status.Should().Be(StepStatus.Completed);
        using (JsonDocument doc = JsonDocument.Parse(result.Output))
            doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        Resolved resolved = await ResolveAsync(result.Output);
        resolved.Result.Status.Should().Be(StepStatus.Completed);
        ActionsJson(resolved.Actions).Should().Be(ActionsJson((await ResolveAsync(TwoShotDecision)).Actions));
    }

    private static FootageAnchors FoldAnchors(Resolved resolved)
    {
        VideoAnalysisArtifact artifact = Artifact();
        FootageAnchors anchors = new(artifact);
        anchors.SetResolvedSpans(resolved.Spans);
        return anchors;
    }

    private static EditTimeline Fold(Resolved resolved)
    {
        FootageAnchors anchors = FoldAnchors(resolved);
        var target = new ShadowTimelineTarget(Guid.NewGuid(), ProjectId, Guid.Parse("11111111-1111-1111-1111-111111111111"), Guid.NewGuid());
        TimelineBatch batch = new(Guid.NewGuid(), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, resolved.Actions);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors).Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        folded.Dropped.Should().BeEmpty(because: string.Join(",", folded.Dropped.Select(d => d.Reason)));
        return folded.Document;
    }

    private string Source()
    {
        string source = Path.Combine(_work, "source.mp4");
        if (File.Exists(source)) return source;
        string[] colours = ["0xd02020", "0x20d020", "0x2030d0", "0xd0d020"];
        List<string> args = [];
        foreach (string c in colours) args.AddRange(["-f", "lavfi", "-i", $"color=c={c}:s=320x180:r=30:d=1"]);
        foreach (int hz in new[] { 330, 660, 990, 1320 }) args.AddRange(["-f", "lavfi", "-i", $"sine=frequency={hz}:sample_rate=48000:duration=1"]);
        args.AddRange(["-filter_complex", "[0:v][1:v][2:v][3:v]concat=n=4:v=1:a=0[v];[4:a][5:a][6:a][7:a]concat=n=4:v=0:a=1,aformat=channel_layouts=stereo[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-g", "15", "-c:a", "aac", "-b:a", "192k", "-y", source]);
        MediaOverlayParityRealFfmpegTests.Ffmpeg(args.ToArray());
        return source;
    }

    private async Task<string> RenderFilm(EditTimeline document)
    {
        string source = Source();
        Dictionary<AssetRef, LocalAsset> assets = new() { [Film] = new LocalAsset(source, "film|1", new MediaProbeResult(4, 30, 1, 320, 180, "h264", "aac", 48000)) };
        FfmpegVideoToolRunner runner = new(Options.Create(new VideoEditingOptions { ScratchPath = Path.GetTempPath(), MaxConcurrentJobs = 2, CompileTimeoutSeconds = 120 }),
            NullLogger<FfmpegVideoToolRunner>.Instance);
        string scratch = Path.Combine(_work, "scratch-" + Guid.NewGuid().ToString("N"));
        string output = Path.Combine(_work, "out-" + Guid.NewGuid().ToString("N") + ".mp4");
        TimelineRenderEnvironment env = new(runner, scratch, "/fonts/missing.ttf", TimeSpan.FromMinutes(2), 2, NullRegionCache.Instance, ProjectId) { Clearance = StoredClearance.For(document) };
        await new TimelineRenderer(NullLogger.Instance).RenderAsync(document, new TimelineRenderStepConfig(document.Id, Preset: TimelineRenderPreset.Master), assets, output, env, CancellationToken.None);
        return output;
    }

    [Fact]
    public async Task The_room_and_the_solo_editor_film_identically_with_real_ffmpeg_where_the_picture_changes()
    {
        if (!MediaOverlayParityRealFfmpegTests.FfmpegWithX264()) return;

        RoomRun room = BuildRoom(ConfigText(RoomConfig()), newEngine: false, directorDecision: () => TwoShotDecision);
        StepExecutionResult roomResult = await RunRoom(room);
        roomResult.Status.Should().Be(StepStatus.Completed);

        Resolved fromRoom = await ResolveAsync(roomResult.Output);
        Resolved fromSolo = await ResolveAsync(TwoShotDecision);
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

    private sealed class ProseChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class FaultingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromException<ChatResponse>(new InvalidOperationException("the turn blew up"));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("the turn blew up");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
