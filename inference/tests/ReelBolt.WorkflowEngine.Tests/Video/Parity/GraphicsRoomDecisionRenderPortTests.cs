#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

/// <summary>
/// The graphics room is a DECISION SOURCE, never a lane writer: its moderator's <c>MotionGraphicsPlanOutput</c> must reach the
/// run timeline exactly as the same decision from a solo <c>MotionGraphicsPlanner</c> does. The room's chat is never
/// authoritative, and the compile reads a room step's output by its shape, not by the step type that produced it. These tests
/// compile and fold the same decision twice (solo source vs room source) and compare the resolved timeline, and they cover the
/// room's failure paths so a room that renders identically cannot fail differently.
/// </summary>
[Collection(VideoFilterProbeCacheCollection.Name)]
public class GraphicsRoomDecisionRenderPortTests
{
    private const int W = 320, H = 240;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ConfigJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly TranslatorAuthor Author = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    private static string Key(params string[] parts) => string.Join("/", ["projects", "p", .. parts]);

    private static string AnalysisKey => Key("agentFiles", "video-analysis", "e", "step-1-analysis.json");

    private static string SourceVideoKey => Key("outputFiles", "e", "render.mp4");

    private static VideoAnalysisArtifact Artifact(double seconds = 3.0) => new(
        Version: 1,
        Media: new VideoAnalysisMedia(seconds, 30, 1, W, H, "h264", "aac"),
        Shots: [new VideoAnalysisShot("s0", 0.0, seconds)],
        SilenceSpans: [],
        Segments: [],
        Words: [],
        OfferedIds: ["s0"],
        Provenance: new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false),
        Placements: [new VideoAnalysisPlacement("p0", "s0", "CenterBand", new VideoAnalysisRect(0.0, 1.0 / 3, 1.0, 1.0 / 3), "ShotMiddle", 1.0, 2.5, 1.0, "Light", 0)],
        OfferedPlacementIds: ["p0"]);

    private static string PlanJson(string text = "HELLO")
    {
        object[] overlays =
        [
            new { placementId = "p0", kind = "Title", text, subtext = "", duration = "Medium", emphasis = "Normal", renderedAssetStorageKey = "", reason = "test" }
        ];
        return JsonSerializer.Serialize(new { overlays, inserts = Array.Empty<object>(), planRationale = "test" }, Web);
    }

    private static string EmptyPlanJson() => JsonSerializer.Serialize(new { overlays = Array.Empty<object>(), inserts = Array.Empty<object>(), planRationale = "none warranted" }, Web);

    private static string ViewJson(string[] placementIds)
    {
        var placements = placementIds.Select((id, i) => new
        {
            id,
            region = "CenterBand",
            startSec = 1.0 + i * 2.0,
            endSec = 2.5 + i * 2.0,
            fit = 80,
            text = "Light"
        });
        return JsonSerializer.Serialize(new
        {
            view = new { shots = new[] { new { id = "s0" } }, placements, insertRegions = Array.Empty<object>() },
            meta = new { offeredPlacementCount = placementIds.Length }
        }, Web);
    }

    private static string DecisionJson() => JsonSerializer.Serialize(
        new { keep = new[] { new { fromId = "s0", toId = "s0", reason = "keep" } }, editRationale = "test", suggestedTitle = "Test" }, Web);

    private sealed record RoomRun(StepExecutionResult Result, string Output);

    private static async Task<RoomRun> RunRoomAsync(
        string viewJson, string planJson, GraphicsRoomStepConfig config,
        Action<Mock<IAgentChatClientProvider>>? setupChatClients = null,
        Action<StepExecutionContext>? configureContext = null,
        Action<bool>? observedHost = null,
        bool newEngine = false)
    {
        var chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        var agentRegistry = new Mock<IAgentRegistry>();
        var workspace = new Mock<IProjectFileWorkspace>();
        var annotator = new Mock<IMotionGraphicsPlacementAnnotator>();
        annotator.Setup(a => a.AnnotateAsync(It.IsAny<StepExecutionContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        IWorkflowExecutionContextAccessor accessor = new WorkflowExecutionContextAccessor();

        var director = new Mock<IReelBoltAgent>();
        director.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                observedHost?.Invoke(TimelineStepAmbient.Host is not null);
                return Task.FromResult(new AgentRunResult { Output = planJson, Success = true });
            });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsDirector, It.IsAny<Guid?>())).Returns(director.Object);

        var solo = new Mock<IReelBoltAgent>();
        solo.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(solo.Object);

        setupChatClients?.Invoke(chatClients);
        if (setupChatClients is null)
            chatClients.Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CannedChatClient("A title on p0 reads well."));

        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.GraphicsRoom,
            GraphicsRoomConfigJson = JsonSerializer.Serialize(config, ConfigJson)
        };
        var context = new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = newEngine
                ? [step, new WorkflowStep
                    {
                        Id = Guid.NewGuid(),
                        StepOrder = 4,
                        StepType = StepType.TimelineRender,
                        TimelineRenderConfigJson = """{"version":1,"useRunTimeline":true}"""
                    }]
                : [step],
            AccumulatedOutput = viewJson,
            StepOutputHistory = [new StepOutputHistoryEntry(1, "Analyze", viewJson)],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
        configureContext?.Invoke(context);

        var executor = new GraphicsRoomStepExecutor(
            chatClients.Object, toolProvider.Object, agentRegistry.Object, workspace.Object,
            accessor, annotator.Object, NullLogger<GraphicsRoomStepExecutor>.Instance);
        StepExecutionResult result = await executor.ExecuteAsync(context);
        return new RoomRun(result, result.Output);
    }

    private static GraphicsRoomStepConfig RoomConfig(bool fallbackToSolo = true) =>
        new(View: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 1), Rounds: 1, MaxTurns: 2, FallbackToSoloPlanner: fallbackToSolo, PersistTranscript: false);

    private sealed record CompileRun(StepExecutionResult Result, string Output);

    private static async Task<CompileRun> CompileAsync(
        string planJson, StepType sourceType, bool shadowOnly,
        IVideoToolRunner? realRunner = null, IMediaProbe? realProbe = null, IOptions<VideoEditingOptions>? realOptions = null,
        string? realSource = null, string? outputCopy = null, bool registerProjectFile = false)
    {
        RunTimelinePlanner.ResetDrawtextAvailabilityCacheForTests();
        RunTimelinePlanner.ResetAmixNormalizeCacheForTests();
        ScreenInsertResolver.ResetPerspectiveAvailabilityCacheForTests();
        RunTimelinePlanner.ResetColorGradeFiltersCacheForTests();
        RunTimelinePlanner.ResetXfadeAvailabilityCacheForTests();

        VideoAnalysisArtifact artifact = Artifact() with { Sources = [new VideoAnalysisSourceInfo(0, "k", Artifact().Media, ProjectFileId: Guid.NewGuid())] };
        string artifactJson = JsonSerializer.Serialize(artifact, ConfigJson);

        var files = new Mock<IProjectFileWorkspace>();
        files.Setup(w => w.DownloadStorageKeyToFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, string, string, CancellationToken>((_, key, dest, _) =>
            {
                if (key == AnalysisKey)
                    File.WriteAllText(dest, artifactJson);
                else if (realSource is not null)
                    File.Copy(realSource, dest, overwrite: true);
                else
                    File.WriteAllBytes(dest, [0x00, 0x01]);
                return Task.CompletedTask;
            });
        files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<string>()))
            .ReturnsAsync(Key("agentFiles", "video-analysis", "e", "step-4-edl.json"));
        files.Setup(w => w.UploadBinaryFileAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid projectId, string localPath, string fileName, string mime, SummaryStatus _, FileIndexingStatus _,
                CancellationToken _, string category, string? _) =>
            {
                if (outputCopy is not null) File.Copy(localPath, outputCopy, overwrite: true);
                return new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category,
                    $"projects/{projectId}/{category}/{Guid.NewGuid():D}.mp4", mime, 1024, DateTime.UnixEpoch, null);
            });
        if (registerProjectFile)
        {
            files.Setup(w => w.UploadArtifactAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.Is<string>(n => !n.Contains('/')),
                    It.IsAny<string>(), It.IsAny<CancellationToken>(), "outputFiles"))
                .ReturnsAsync((Guid projectId, string localPath, string fileName, string mime, CancellationToken _, string category) =>
                {
                    if (outputCopy is not null) File.Copy(localPath, outputCopy, overwrite: true);
                    return $"projects/{projectId}/{category}/{fileName}";
                });
            files.Setup(w => w.RegisterStoredObjectAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<long>(), It.IsAny<SummaryStatus>(), It.IsAny<FileIndexingStatus>(), It.IsAny<CancellationToken>(), It.IsAny<string>()))
                .ReturnsAsync((Guid projectId, string key, string fileName, string mime, long size, SummaryStatus _, FileIndexingStatus _,
                    CancellationToken _, string category) =>
                    new ProjectWorkspaceFile(Guid.NewGuid(), projectId, fileName, null, category, key, mime, size, DateTime.UtcNow, null));
        }

        IVideoToolRunner runner;
        IMediaProbe probe;
        if (realRunner is not null)
        {
            runner = realRunner;
            probe = realProbe!;
        }
        else
        {
            var tools = new Mock<IVideoToolRunner>();
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, "... drawtext", string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>>()))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            tools.Setup(t => t.RunFfmpegAsync(It.Is<IReadOnlyList<string>>(a => !a.Contains("-filters")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new VideoToolResult(0, string.Empty, string.Empty, false));
            runner = tools.Object;

            var mediaProbe = new Mock<IMediaProbe>();
            mediaProbe.Setup(p => p.ProbeAsync(It.IsAny<IMediaWorkspace>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new MediaProbeResult(3, 30, 1, W, H, "h264", null, null));
            probe = mediaProbe.Object;
        }

        var options = realOptions ?? Options.Create(new VideoEditingOptions
        {
            ScratchPath = Path.Combine(Path.GetTempPath(), "graphicsroom-parity-" + Guid.NewGuid().ToString("N")),
            MaxConcurrentJobs = 1,
            AnalyzeTimeoutSeconds = 60,
            CompileTimeoutSeconds = 120
        });

        RunTimelineStepConfig config = new RunTimelineStepConfig(
            Version: 1,
            Decision: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 2),
            AnalysisStepOrder: 1,
            EnableGraphics: true,
            GraphicsPlan: new ExtractInputRef(ExtractInputSource.Step, StepOrder: 3)) with
        {
            Mode = RunTimelineMode.Reencode,
            PrePaddingMs = 0,
            PostPaddingMs = 0,
            LoudnessTarget = ProgramLoudness.Off,
            Crf = 0,
            RegisterProjectFile = registerProjectFile
        };

        var compileStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.VideoCompile,
            PlanConfigJson = JsonSerializer.Serialize(config, ConfigJson)
        };
        var analyzeStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.VideoAnalyze,
            VideoAnalyzeConfigJson = JsonSerializer.Serialize(new VideoAnalyzeStepConfig(Version: 1, Source: new VideoSourceRef(VideoSourceKind.PreviousStepOutput)), ConfigJson)
        };
        var sourceStep = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = sourceType,
            AgentDefinitionId = sourceType == StepType.Agent ? Guid.NewGuid() : Guid.Empty
        };

        StepExecutionContext context = new()
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = compileStep,
            AllSteps = [analyzeStep, sourceStep, compileStep],
            AccumulatedOutput = planJson,
            StepOutputHistory =
            [
                new StepOutputHistoryEntry(0, "Render", "{}", OutputStorageKey: SourceVideoKey, ArtifactStorageKey: null),
                new StepOutputHistoryEntry(1, "Analyze", "{}", OutputStorageKey: null, ArtifactStorageKey: AnalysisKey),
                new StepOutputHistoryEntry(2, "StoryEditor", DecisionJson()),
                new StepOutputHistoryEntry(3, sourceType == StepType.GraphicsRoom ? "GraphicsRoom" : "MotionGraphicsPlanner", planJson)
            ],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };

        using PlanToRenderHarness harness = new() { RealSource = realSource is null ? null : _ => realSource };
        PlanToRenderRun run = await harness.RunAsync(artifact, context, files,
            scopes => new RunTimelinePlanner(runner, probe, files.Object, scopes, options, NullLogger<RunTimelinePlanner>.Instance));
        if (run.Plan.Status == StepStatus.Completed)
            run.Render!.Status.Should().Be(StepStatus.Completed, (run.Render.ErrorDetails ?? run.Render.Output) + " " + run.Diagnostics);
        if (outputCopy is not null && run.Delivered is not null) File.Copy(run.Delivered, outputCopy, overwrite: true);
        return new CompileRun(run.Plan, run.Plan.ErrorDetails ?? run.Plan.Output);
    }

    private static JsonElement KeptMember(string compileOutput, string member)
    {
        using JsonDocument doc = JsonDocument.Parse(compileOutput);
        return doc.RootElement.TryGetProperty(member, out JsonElement value) ? value.Clone() : JsonDocument.Parse("[]").RootElement.Clone();
    }

    private static IReadOnlyList<ResolvedOverlay> Overlays() =>
    [
        new("p0", "Title", "HELLO", "", 1500, "Normal", 1.0, 2.5, new VideoAnalysisRect(0.0, 1.0 / 3, 1.0, 1.0 / 3), "white", PlacementRegion: "CenterBand")
    ];

    private static string FoldDocument(string compileOutput, IReadOnlyList<ResolvedOverlay> overlays)
    {
        FootageAnchors anchors = new(Artifact());
        FootageAnchorsPart.ApplyKept(anchors, RunTimelineGraphics.Read(compileOutput));
        ShadowTimelineTarget target = new(
            Guid.Parse("22222222-0000-4000-8000-000000000001"),
            Guid.Parse("22222222-0000-4000-8000-000000000002"),
            Author.Step,
            Guid.Parse("22222222-0000-4000-8000-000000000003"));
        List<TimelineAction> actions =
        [
            new(TimelineActionKind.KeepSpans, TimelineLane.Cut, ["s0"], new Dictionary<string, string>(), "", "test", "agent", Author.Step),
            .. GraphicsTranslator.Translate(Author, overlays).Actions
        ];
        TimelineBatch batch = new(Guid.Parse("22222222-0000-4000-8000-000000000004"), target.ExecutionId, target.StepResultId, null, null, null, null, null,
            TimelineBatchMode.Replace, 0, 1, 1, 0, actions);
        TimelineFoldResult folded = new TimelineFold(new TimelinePrimitives(), anchors)
            .Fold(ShadowTimelineWriter.SeedTimeline(target, anchors.Settings), [batch]);
        return JsonSerializer.Serialize(folded.Document, EditTimelineJson.Options);
    }

    [Fact]
    public async Task A_graphics_rooms_plan_resolves_through_the_same_anchors_and_fold_as_the_solo_planners()
    {
        string soloPlan = PlanJson();
        RoomRun room = await RunRoomAsync(ViewJson(["p0"]), soloPlan, RoomConfig());
        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

        CompileRun solo = await CompileAsync(soloPlan, StepType.Agent, shadowOnly: true);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);

        KeptMember(fromRoom.Output, RunTimelineGraphics.WindowsMember).GetRawText()
            .Should().Be(KeptMember(solo.Output, RunTimelineGraphics.WindowsMember).GetRawText(), "the same decision places the same windows");
        KeptMember(fromRoom.Output, RunTimelineGraphics.LooksMember).GetRawText()
            .Should().Be(KeptMember(solo.Output, RunTimelineGraphics.LooksMember).GetRawText(), "the same decision draws the same looks");
        FoldDocument(fromRoom.Output, Overlays()).Should().Be(FoldDocument(solo.Output, Overlays()), "the resolved run timeline is identical");
    }

    [Fact]
    public async Task An_empty_plan_is_valid_and_resolves_like_the_solo_planners_empty_plan()
    {
        string empty = EmptyPlanJson();
        RoomRun room = await RunRoomAsync(ViewJson(["p0"]), empty, RoomConfig());
        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(0);
        roomOutput.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32()
            .Should().Be(1, "an empty overlay plan is a valid synthesis outcome, never retried");

        CompileRun solo = await CompileAsync(empty, StepType.Agent, shadowOnly: true);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        KeptMember(fromRoom.Output, RunTimelineGraphics.WindowsMember).GetArrayLength().Should().Be(0);
        FoldDocument(fromRoom.Output, []).Should().Be(FoldDocument(solo.Output, []));
    }

    [Fact]
    public async Task A_room_that_falls_back_to_the_solo_planner_resolves_like_a_solo_planners_decision()
    {
        string plan = PlanJson();
        RoomRun room = await RunRoomAsync(
            ViewJson(["p0"]), plan, RoomConfig(fallbackToSolo: true),
            chatClients => chatClients
                .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured")));

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        CompileRun solo = await CompileAsync(plan, StepType.Agent, shadowOnly: true);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        KeptMember(fromRoom.Output, RunTimelineGraphics.WindowsMember).GetRawText()
            .Should().Be(KeptMember(solo.Output, RunTimelineGraphics.WindowsMember).GetRawText());
        FoldDocument(fromRoom.Output, Overlays()).Should().Be(FoldDocument(solo.Output, Overlays()));
    }

    [Fact]
    public async Task A_legibility_below_the_floor_is_retried_once_then_deferred_to_text_like_the_solo_planners()
    {
        string assetKey = Key("outputFiles", "e", "asset-p0.mp4");
        string plan = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "p0", kind = "Title", text = "HELLO", subtext = "", duration = "Medium", emphasis = "Normal", renderedAssetStorageKey = assetKey, reason = "test" }
            },
            inserts = Array.Empty<object>(),
            planRationale = "test"
        }, Web);

        RoomRun room = await RunRoomAsync(
            ViewJson(["p0"]), plan, RoomConfig(),
            configureContext: context =>
            {
                context.OverlayLegibility.Configure(new OverlayCanvas(W, H, 0.06));
                context.OverlayLegibility.Record(new OverlayLegibilityRecord(
                    assetKey, "comp", W, H, W, H, 0.06, 20, Measured: true, Passed: false, SmallestFontPx: 7));
            });

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("room").GetProperty("synthesisAttempts").GetInt32()
            .Should().Be(2, "the below-floor graphic buys exactly one policy retry");
        roomOutput.RootElement.GetProperty("overlayLegibility")[0].GetProperty("passed").GetBoolean()
            .Should().BeFalse("the retried answer is still below the floor, so the decision is kept and deferred");

        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        using JsonDocument compiled = JsonDocument.Parse(fromRoom.Output);
        compiled.RootElement.GetProperty("graphics").GetProperty("legibility")[0].GetProperty("action").GetString()
            .Should().Be("text_fallback", "a graphic left below the floor is drawn as its text at compile");
    }

    [Fact]
    public async Task A_failing_room_turn_does_not_kill_the_step_and_the_decision_still_resolves_like_the_solo_planners()
    {
        string plan = PlanJson();
        RoomRun room = await RunRoomAsync(
            ViewJson(["p0"]), plan, RoomConfig(),
            chatClients => chatClients
                .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FlakyChatClient("A title on p0 reads well.", failFirstCalls: 1)));

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        using JsonDocument roomOutput = JsonDocument.Parse(room.Output);
        roomOutput.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean()
            .Should().BeFalse("a lost turn is a seat's own fallback turn, not a room degrade");
        roomOutput.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(1);

        CompileRun solo = await CompileAsync(plan, StepType.Agent, shadowOnly: true);
        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        FoldDocument(fromRoom.Output, Overlays()).Should().Be(FoldDocument(solo.Output, Overlays()));
    }

    [Fact]
    public async Task The_room_proceeds_as_a_decision_source_on_the_new_engine_and_writes_no_lane_itself()
    {
        var host = new Mock<ITimelineHost>();
        host.Setup(h => h.StepId).Returns(Guid.NewGuid());
        host.Setup(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TimelineCommitResult(true, [], [], 1));
        bool? hostVisible = null;

        RoomRun room;
        using (TimelineStepAmbient.Enter(host.Object))
        {
            room = await RunRoomAsync(ViewJson(["p0"]), PlanJson(), RoomConfig(),
                observedHost: visible => hostVisible = visible, newEngine: true);
        }

        room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);
        hostVisible.Should().BeFalse("the host-hiding line keeps the room's synthesis run from writing a lane");
        host.Verify(h => h.CommitAsync(It.IsAny<IReadOnlyList<TimelineAction>>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never,
            "a room is a decision source, never a lane writer");

        CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: true);
        CompileRun solo = await CompileAsync(PlanJson(), StepType.Agent, shadowOnly: true);
        fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);
        solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
        FoldDocument(fromRoom.Output, Overlays()).Should().Be(FoldDocument(solo.Output, Overlays()),
            "the compile reads the room's decision by its shape, so the fold writes the same graphic the solo planner's would");
    }

    [GraphicsRoomRenderPortDrawtextFact]
    public async Task With_the_switch_off_the_rooms_decision_renders_the_same_film_as_the_solo_planners()
    {
        string work = Path.Combine(Path.GetTempPath(), "graphicsroom-parity-ffmpeg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            string clip = Path.Combine(work, "clip.mp4");
            RunFfmpeg(work, "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                $"color=black:s={W}x{H}:r=30:d=3", "-an", "-c:v", "libx264", "-crf", "0", "-pix_fmt", "yuv420p", clip);
            var options = Options.Create(new VideoEditingOptions
            {
                ScratchPath = Path.Combine(work, "scratch"),
                MaxConcurrentJobs = 1,
                AnalyzeTimeoutSeconds = 60,
                CompileTimeoutSeconds = 120
            });
            var runner = new FfmpegVideoToolRunner(options.Value, NullLogger<FfmpegVideoToolRunner>.Instance);
            var probe = new FfprobeMediaProbe(runner, options.Value, NullLogger<FfprobeMediaProbe>.Instance);
            string soloFile = Path.Combine(work, "solo.mp4"), roomFile = Path.Combine(work, "room.mp4");

            string soloPlan = PlanJson("HELLO");
            RoomRun room = await RunRoomAsync(ViewJson(["p0"]), soloPlan, RoomConfig());
            room.Result.Status.Should().Be(StepStatus.Completed, because: room.Output);

            CompileRun solo = await CompileAsync(soloPlan, StepType.Agent, shadowOnly: false,
                realRunner: runner, realProbe: probe, realOptions: options, realSource: clip, outputCopy: soloFile, registerProjectFile: true);
            CompileRun fromRoom = await CompileAsync(room.Output, StepType.GraphicsRoom, shadowOnly: false,
                realRunner: runner, realProbe: probe, realOptions: options, realSource: clip, outputCopy: roomFile, registerProjectFile: true);
            solo.Result.Status.Should().Be(StepStatus.Completed, because: solo.Output);
            fromRoom.Result.Status.Should().Be(StepStatus.Completed, because: fromRoom.Output);

            using JsonDocument compiled = JsonDocument.Parse(fromRoom.Output);
            compiled.RootElement.GetProperty("graphics").GetProperty("unavailable").GetBoolean()
                .Should().BeFalse("the drawtext gate skipped this test when the filter is unavailable");

            Brightest(work, soloFile, 0.2).Should().BeLessThan(20, "before the graphic the picture is the untouched black clip");
            Brightest(work, roomFile, 0.2).Should().BeLessThan(20);
            Brightest(work, soloFile, 1.5).Should().BeGreaterThan(100, "the solo planner's title is drawn");
            Brightest(work, roomFile, 1.5).Should().BeGreaterThan(100, "the room's title is drawn");

            byte[] a = GrayFrame(work, soloFile, 1.5), b = GrayFrame(work, roomFile, 1.5);
            a.Zip(b, (x, y) => Math.Abs(x - y)).Average().Should().BeLessThan(12, "both decisions draw the same picture");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static byte[] GrayFrame(string work, string video, double atSec)
    {
        string raw = Path.Combine(work, "frame-" + Guid.NewGuid().ToString("N") + ".raw");
        RunFfmpeg(work, "-hide_banner", "-loglevel", "error", "-y", "-ss", atSec.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            "-i", video, "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", raw);
        return File.ReadAllBytes(raw);
    }

    private static int Brightest(string work, string video, double atSec) => GrayFrame(work, video, atSec).Max(b => (int)b);

    private static void RunFfmpeg(string cwd, params string[] args)
    {
        ProcessStartInfo psi = new("ffmpeg") { WorkingDirectory = cwd, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using Process p = Process.Start(psi)!;
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, err);
    }

    private sealed class CannedChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FlakyChatClient(string text, int failFirstCalls) : IChatClient
    {
        private int _calls;

        private void MaybeFail()
        {
            if (Interlocked.Increment(ref _calls) <= failFirstCalls)
                throw new InvalidOperationException("the provider dropped this turn");
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            MaybeFail();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            MaybeFail();
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Runs only where real <c>ffmpeg</c>/<c>ffprobe</c> exist and the build exposes the <c>drawtext</c> filter, probed exactly as
/// <c>RunTimelinePlanner</c> probes it; elsewhere it is skipped with the reason rather than passing without drawing anything.
/// </summary>
public sealed class GraphicsRoomRenderPortDrawtextFactAttribute : FactAttribute
{
    public GraphicsRoomRenderPortDrawtextFactAttribute()
    {
        if (!OnPath("ffmpeg") || !OnPath("ffprobe"))
        {
            Skip = "Requires real ffmpeg and ffprobe binaries on PATH.";
            return;
        }

        try
        {
            ProcessStartInfo psi = new("ffmpeg") { RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-filters");
            using Process p = Process.Start(psi)!;
            string output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (!output.Contains("drawtext", StringComparison.Ordinal))
                Skip = "this ffmpeg has no drawtext, so the compile degrades to no graphics";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Skip = "ffmpeg is not available";
        }
    }

    private static bool OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)) || File.Exists(Path.Combine(dir, tool + ".exe")));
}
