using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Storage;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Covers the parts of <see cref="GraphicsRoomStepExecutor"/> reasonably testable without a real
/// chat-completions backend, mirroring <c>EditRoomStepExecutorTests</c>'s approach exactly:
/// config validation, view resolution/offered-placement-id extraction, the graphics room's
/// distinctive validation (an empty overlay plan is VALID; a view with zero placements completes
/// with an empty plan instead of failing), the solo-fallback degrade path, offered-id filtering,
/// and ChatTranscriptJson persistence through a full canned-<see cref="IChatClient"/> room run.
/// The live group chat's scheduling/termination is exercised separately by
/// <c>GraphicsRoomGroupChatManagerTests</c> (and generically by <c>EditRoomGroupChatManagerTests</c>).
/// </summary>
public class GraphicsRoomStepExecutorTests
{
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Guid ProjectId = Guid.NewGuid();

    private static GraphicsRoomStepExecutor CreateExecutor(
        out Mock<IAgentChatClientProvider> chatClients,
        out Mock<IAgentToolProvider> toolProvider,
        out Mock<IAgentRegistry> agentRegistry,
        out Mock<IProjectFileWorkspace> workspace)
    {
        chatClients = new Mock<IAgentChatClientProvider>();
        toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        agentRegistry = new Mock<IAgentRegistry>();
        workspace = new Mock<IProjectFileWorkspace>();

        // The annotator soft-fails to a no-op by contract; a canned no-op stands in for it here
        // (its actual inEdit math is covered by MotionGraphicsPlacementAnnotatorTests).
        var annotator = new Mock<IMotionGraphicsPlacementAnnotator>();
        annotator
            .Setup(a => a.AnnotateAsync(It.IsAny<StepExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // The real (not mocked) accessor — same rationale as EditRoomStepExecutorTests: it is a
        // pure AsyncLocal wrapper, and using it means these tests exercise BeginScope actually
        // being opened.
        IWorkflowExecutionContextAccessor executionContextAccessor = new WorkflowExecutionContextAccessor();

        return new GraphicsRoomStepExecutor(
            chatClients.Object, toolProvider.Object, agentRegistry.Object, workspace.Object,
            executionContextAccessor, annotator.Object,
            NullLogger<GraphicsRoomStepExecutor>.Instance);
    }

    private static StepExecutionContext CreateContext(string? graphicsRoomConfigJson, IReadOnlyList<StepOutputHistoryEntry>? history = null)
    {
        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 3,
            StepType = StepType.GraphicsRoom,
            GraphicsRoomConfigJson = graphicsRoomConfigJson
        };

        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history ?? [],
            CurrentStepIndex = 2,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static string BuildViewJson(params string[] placementIds) =>
        BuildViewJson(placementIds, []);

    /// <summary>
    /// The room's view carries BOTH id vocabularies it decides over: <c>p{n}</c> overlay
    /// placements and <c>r{n}</c> tracked insert regions, exactly as a <c>VideoAnalyze</c> step
    /// with both <c>EmitOverlayPlacements</c> and <c>DetectInsertRegions</c> on emits them.
    /// </summary>
    private static string BuildViewJson(string[] placementIds, string[] insertRegionIds)
    {
        var placements = placementIds.Select((id, i) => new
        {
            id,
            region = "LowerThird",
            startSec = i * 2.0,
            endSec = i * 2.0 + 2.0,
            fit = 80,
            text = "Light"
        });
        var insertRegions = insertRegionIds.Select((id, i) => new
        {
            id,
            shotId = "s0",
            startSec = i * 2.0,
            endSec = i * 2.0 + 2.0,
            conf = "high",
            size = "medium",
            motion = "Slow",
            aspect = 0.56,
            color = "green",
            surface = "Flat"
        });
        return JsonSerializer.Serialize(new
        {
            view = new { shots = new[] { new { id = "s0" } }, placements, insertRegions },
            meta = new
            {
                offeredPlacementIdCount = placementIds.Length,
                offeredInsertRegionIdCount = insertRegionIds.Length
            }
        });
    }

    /// <summary>Golden: every prompt, the synthesis prompt and the output of an ordinary graphics room, captured from the group-chat path.</summary>
    [Fact]
    public async Task TeamMode_off_room_is_byte_identical_to_the_golden_capture()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);
        var roomClient = new ReelBolt.WorkflowEngine.Tests.Team.GoldenCapturingChatClient("A lower third on p0 reads well.");
        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(roomClient);
        string planJson = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "p0", kind = "LowerThird", text = "Hello", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "canned" }
            },
            planRationale = "canned"
        });
        string? synthesisPrompt = null;
        var director = new Mock<IReelBoltAgent>();
        director
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid?, CancellationToken>((prompt, _, _) => synthesisPrompt = prompt)
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(It.IsAny<AgentType>(), It.IsAny<Guid?>())).Returns(director.Object);
        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), Rounds: 1, MaxTurns: 2), ConfigOptions);
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson("p0", "p1"))]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        string captured = string.Join("\n=====\n", roomClient.Prompts.Concat(["SYNTHESIS", synthesisPrompt ?? "", "OUTPUT", result.Output]));
        (bool ok, string message) = ReelBolt.WorkflowEngine.Tests.Team.RoomGolden.Compare("graphicsroom-off.txt", captured);
        ok.Should().BeTrue(message);
    }

    private static string ErrorCode(StepExecutionResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    [Fact]
    public async Task Missing_config_json_fails_cleanly_with_GRAPHICS_ROOM_CONFIG_INVALID()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        StepExecutionContext context = CreateContext(graphicsRoomConfigJson: null);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("GRAPHICS_ROOM_CONFIG_INVALID");
    }

    [Fact]
    public async Task Malformed_config_json_fails_cleanly_with_GRAPHICS_ROOM_CONFIG_INVALID()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        StepExecutionContext context = CreateContext(graphicsRoomConfigJson: "{not valid json");

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("GRAPHICS_ROOM_CONFIG_INVALID");
    }

    [Fact]
    public async Task No_prior_step_output_to_resolve_the_view_from_fails_with_VIEW_UNRESOLVED()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        string config = JsonSerializer.Serialize(new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        StepExecutionContext context = CreateContext(config, history: []);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("VIEW_UNRESOLVED");
    }

    [Fact]
    public async Task A_view_with_zero_placements_completes_with_an_empty_plan_instead_of_failing()
    {
        // The distinctive graphics-room behavior: a video whose analysis offered no placement
        // candidates legitimately warrants zero overlays — unlike the edit room, where a view
        // with nothing to keep is an upstream error and fails VIEW_UNRESOLVED.
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        string config = JsonSerializer.Serialize(new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        string viewWithoutPlacements = JsonSerializer.Serialize(new
        {
            view = new { shots = new[] { new { id = "s0" } } },
            meta = new { }
        });
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", viewWithoutPlacements)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("room").GetProperty("terminationReason").GetString().Should().Be("empty-view");
        doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task An_empty_plan_names_the_analysis_budget_when_the_analysis_left_placements_out()
    {
        // Run a60d5aae: the analysis dropped its placements for budget, this room answered
        // "empty-view", and nothing on the run said why. The analysis step's own warning travels into
        // this step's warnings so the customer and the reviewer see the real cause.
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        string config = JsonSerializer.Serialize(new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        string analysis = JsonSerializer.Serialize(new
        {
            view = new { shots = new[] { new { id = "s0" } } },
            meta = new { },
            warnings = new[]
            {
                new { code = VideoAnalyzeStepExecutor.PlacementsSuppressedWarning, message = "Raise maxOutputChars on this analysis step (now 24000)." }
            }
        });
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", analysis)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("room").GetProperty("terminationReason").GetString().Should().Be("empty-view");
        JsonElement warning = doc.RootElement.GetProperty("warnings").EnumerateArray().Single();
        warning.GetProperty("code").GetString().Should().Be("graphics_nothing_offered");
        warning.GetProperty("message").GetString().Should().Contain("maxOutputChars");
    }

    [Fact]
    public async Task An_empty_plan_from_an_analysis_that_offered_nothing_carries_no_warning()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(out _, out _, out _, out _);
        string config = JsonSerializer.Serialize(new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        string analysis = JsonSerializer.Serialize(new { view = new { shots = new[] { new { id = "s0" } } }, meta = new { } });
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", analysis)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.TryGetProperty("warnings", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Room_construction_failure_falls_back_to_the_solo_planner_and_still_completes()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        // Force "the room failed to start" the cheapest reliable way — no fake IChatClient needed.
        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string planJson = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "p0", kind = "LowerThird", text = "Hello", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "solo fallback" }
            },
            planRationale = "solo fallback"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });

        agentRegistry
            .Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null))
            .Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), FallbackToSoloPlanner: true),
            ConfigOptions);
        string viewJson = BuildViewJson("p0", "p1");
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", viewJson)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays")[0].GetProperty("placementId").GetString().Should().Be("p0");
        doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeTrue();

        soloAgent.Verify(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // --- Tracked screen inserts are the OTHER half of MotionGraphicsPlanOutput, and for a while
    // the graphics room could not produce them at all: its charter, director directive, synthesis
    // instruction, offered-id extraction and filter were every one of them overlay-only, so a room
    // handed two real chroma plates deliberated placements for all eight turns and synthesized an
    // empty inserts list — two blank green screens in the finished film, every step green. ---

    [Fact]
    public async Task A_plan_keeps_an_insert_whose_region_id_was_offered()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string planJson = JsonSerializer.Serialize(new
        {
            overlays = Array.Empty<object>(),
            inserts = new[]
            {
                new { regionId = "r0", renderedAssetStorageKey = "projects/x/outputFiles/y/panel.mp4", reason = "the phone plate" }
            },
            planRationale = "one plate filled"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        StepExecutionContext context = CreateContext(
            config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson(["p0"], ["r0"]))]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("inserts").GetArrayLength().Should().Be(1);
        doc.RootElement.GetProperty("inserts")[0].GetProperty("regionId").GetString().Should().Be("r0");
        doc.RootElement.GetProperty("room").GetProperty("droppedSpanCount").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_plan_drops_an_insert_whose_region_id_was_never_offered()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        // r0 was offered; r9 was never shown, and "p0" is a placement id — the wrong KIND of id
        // for an insert, which membership alone would wave through if both vocabularies shared
        // one set.
        string planJson = JsonSerializer.Serialize(new
        {
            overlays = Array.Empty<object>(),
            inserts = new[]
            {
                new { regionId = "r0", renderedAssetStorageKey = "projects/x/outputFiles/y/a.mp4", reason = "real" },
                new { regionId = "r9", renderedAssetStorageKey = "projects/x/outputFiles/y/b.mp4", reason = "hallucinated" },
                new { regionId = "p0", renderedAssetStorageKey = "projects/x/outputFiles/y/c.mp4", reason = "wrong id kind" }
            },
            planRationale = "two bad, one good"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        StepExecutionContext context = CreateContext(
            config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson(["p0"], ["r0"]))]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("inserts").GetArrayLength().Should().Be(1);
        doc.RootElement.GetProperty("inserts")[0].GetProperty("regionId").GetString().Should().Be("r0");
        doc.RootElement.GetProperty("room").GetProperty("droppedSpanCount").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task An_overlay_anchored_to_an_insert_region_id_is_dropped()
    {
        // The mirror of the previous test, and the reason the two vocabularies are filtered
        // against their own list rather than the combined offered set.
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string planJson = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "r0", kind = "Tag", text = "wrong id kind", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "bad" }
            },
            inserts = Array.Empty<object>(),
            planRationale = "overlay on a region id"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        StepExecutionContext context = CreateContext(
            config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson(["p0"], ["r0"]))]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("room").GetProperty("droppedSpanCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_view_offering_only_insert_regions_still_runs_the_room()
    {
        // EmitOverlayPlacements and DetectInsertRegions are independent config flags. With
        // placements off and plates present the room previously short-circuited to an empty plan
        // before a single turn, because "offered ids" meant placements alone.
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string planJson = JsonSerializer.Serialize(new
        {
            overlays = Array.Empty<object>(),
            inserts = new[]
            {
                new { regionId = "r0", renderedAssetStorageKey = "projects/x/outputFiles/y/a.mp4", reason = "the only plate" }
            },
            planRationale = "plates only"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        StepExecutionContext context = CreateContext(
            config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson([], ["r0"]))]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("inserts").GetArrayLength().Should().Be(1,
            "a plates-only view is a real decision space, not an empty one");
    }

    [Fact]
    public async Task Room_failure_with_fallback_disabled_fails_cleanly_with_GRAPHICS_ROOM_FAILED()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out _, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), FallbackToSoloPlanner: false),
            ConfigOptions);
        string viewJson = BuildViewJson("p0");
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", viewJson)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Failed);
        ErrorCode(result).Should().Be("GRAPHICS_ROOM_FAILED");
    }

    [Fact]
    public async Task Solo_fallback_drops_an_overlay_referencing_a_placement_id_that_was_never_offered()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        // p0 was offered; p99 was never shown to any agent.
        string planJson = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "p0", kind = "LowerThird", text = "valid", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "ok" },
                new { placementId = "p99", kind = "Title", text = "hallucinated", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "bad" }
            },
            planRationale = "solo fallback"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        string viewJson = BuildViewJson("p0", "p1");
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", viewJson)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(1,
            "the overlay referencing the unoffered id 'p99' must be dropped, never trusted");
        doc.RootElement.GetProperty("overlays")[0].GetProperty("placementId").GetString().Should().Be("p0");
        doc.RootElement.GetProperty("room").GetProperty("droppedSpanCount").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Solo_fallback_producing_an_empty_plan_is_still_a_valid_completed_result()
    {
        // The second distinctive graphics-room behavior: unlike the edit room (where a solo
        // fallback with no usable Keep spans is an error), a plan with zero overlays is valid.
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no chat-capable provider configured"));

        string planJson = JsonSerializer.Serialize(new
        {
            overlays = Array.Empty<object>(),
            planRationale = "nothing warrants an overlay"
        });

        var soloAgent = new Mock<IReelBoltAgent>();
        soloAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.MotionGraphicsPlanner, null)).Returns(soloAgent.Object);

        string config = JsonSerializer.Serialize(
            new GraphicsRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous)), ConfigOptions);
        string viewJson = BuildViewJson("p0");
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", viewJson)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays").GetArrayLength().Should().Be(0);
        doc.RootElement.GetProperty("planRationale").GetString().Should().Be("nothing warrants an overlay");
    }

    [Fact]
    public async Task A_completed_room_run_persists_ChatTranscriptJson_with_one_entry_per_turn()
    {
        GraphicsRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out _, out Mock<IAgentRegistry> agentRegistry, out _);

        // Every room-participant agent (each seat and the director) resolves through this same
        // provider call — a single canned FakeChatClient stands in for a real model, mentioning
        // the offered id "p1" so ExtractOfferedIdMentions has something to find.
        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FakeChatClient("A lower third at p1 works best."));

        // Outside the live chat loop, the director's STANDALONE synthesis call (via IAgentRegistry,
        // not IAgentChatClientProvider) converts the room's discussion into the final plan.
        string planJson = JsonSerializer.Serialize(new
        {
            overlays = new[]
            {
                new { placementId = "p1", kind = "LowerThird", text = "Hello", subtext = "", duration = "Short", emphasis = "Normal", renderedAssetStorageKey = "", reason = "room agreed" }
            },
            planRationale = "room synthesis"
        });
        var directorAgent = new Mock<IReelBoltAgent>();
        directorAgent
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = planJson, Success = true });
        agentRegistry
            .Setup(r => r.GetByType(AgentType.MotionGraphicsDirector, null))
            .Returns(directorAgent.Object);

        // One seat, one round, a 2-turn ceiling, FixedTurns — the smallest room shape that still
        // produces a deterministic "seat then director" transcript, same as the edit room's test.
        var config = new GraphicsRoomStepConfig(
            View: new ExtractInputRef(ExtractInputSource.Previous),
            Seats: [new EditRoomSeat("Seat0", "first")],
            Rounds: 1,
            MaxTurns: 2,
            Termination: EditRoomTerminationMode.FixedTurns,
            RoomTimeoutSeconds: 20,
            PersistTranscript: false);
        string configJson = JsonSerializer.Serialize(config, ConfigOptions);
        string viewJson = BuildViewJson("p0", "p1");
        StepExecutionContext context = CreateContext(configJson, history: [new StepOutputHistoryEntry(1, "Analyze", viewJson)]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        result.ChatTranscriptJson.Should().NotBeNullOrEmpty();

        using JsonDocument transcriptDoc = JsonDocument.Parse(result.ChatTranscriptJson!);
        List<JsonElement> turnList = transcriptDoc.RootElement.EnumerateArray().ToList();

        turnList.Should().HaveCount(2, "one seat turn plus one director turn, per the 1-seat/1-round/2-turn-ceiling config");

        turnList[0].GetProperty("turnIndex").GetInt32().Should().Be(0);
        turnList[0].GetProperty("speaker").GetString().Should().Be("Seat0");
        turnList[0].GetProperty("speakerRole").GetString().Should().Be("editor");
        turnList[0].GetProperty("text").GetString().Should().Be("A lower third at p1 works best.");
        turnList[0].GetProperty("idsMentioned").EnumerateArray().Select(e => e.GetString()).Should().Contain("p1");

        turnList[1].GetProperty("speaker").GetString().Should().Be("Director");
        turnList[1].GetProperty("speakerRole").GetString().Should().Be("director");

        using JsonDocument doc = JsonDocument.Parse(result.Output);
        doc.RootElement.GetProperty("overlays")[0].GetProperty("placementId").GetString().Should().Be("p1");
        doc.RootElement.GetProperty("room").GetProperty("degraded").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Room_turn_tools_are_restricted_to_the_read_only_allowlist()
    {
        // The seats'/director's backing agent types carry sandbox+render tools for the standalone
        // synthesis call — an in-room prose turn must only ever see the ProjectRead +
        // WorkflowControl subset.
        var chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider
            .Setup(t => t.GetTools(AgentType.MotionGraphicsDirector))
            .Returns(
            [
                AIFunctionFactory.Create(() => "x", "ListProjectFiles"),
                AIFunctionFactory.Create(() => "x", "ReadProjectFile"),
                AIFunctionFactory.Create(() => "x", "EnsureSandbox"),
                AIFunctionFactory.Create(() => "x", "RenderVideoAndUploadToStorage"),
                AIFunctionFactory.Create(() => "x", "FailWorkflow")
            ]);
        var annotator = new Mock<IMotionGraphicsPlacementAnnotator>();
        annotator
            .Setup(a => a.AnnotateAsync(It.IsAny<StepExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var executor = new TestableGraphicsRoomStepExecutor(
            chatClients.Object, toolProvider.Object, new Mock<IAgentRegistry>().Object,
            new Mock<IProjectFileWorkspace>().Object, new WorkflowExecutionContextAccessor(),
            annotator.Object, NullLogger<GraphicsRoomStepExecutor>.Instance);

        IReadOnlyList<AIFunction> roomTurnTools = executor.GetRoomTurnToolsPublic(AgentType.MotionGraphicsDirector);

        roomTurnTools.Select(t => t.Name).Should().BeEquivalentTo(
            ["ListProjectFiles", "ReadProjectFile", "FailWorkflow"],
            "sandbox/render tools must never be reachable from a room-participant turn");
    }

    /// <summary>Exposes the protected room-turn tool restriction for direct assertion.</summary>
    private sealed class TestableGraphicsRoomStepExecutor : GraphicsRoomStepExecutor
    {
        public TestableGraphicsRoomStepExecutor(
            IAgentChatClientProvider chatClients,
            IAgentToolProvider toolProvider,
            IAgentRegistry agentRegistry,
            IProjectFileWorkspace workspace,
            IWorkflowExecutionContextAccessor executionContextAccessor,
            IMotionGraphicsPlacementAnnotator placementAnnotator,
            Microsoft.Extensions.Logging.ILogger<GraphicsRoomStepExecutor> logger)
            : base(chatClients, toolProvider, agentRegistry, workspace, executionContextAccessor, placementAnnotator, logger)
        {
        }

        public IReadOnlyList<AIFunction> GetRoomTurnToolsPublic(AgentType agentType) => GetRoomTurnTools(agentType);
    }

    /// <summary>
    /// Trivial canned <see cref="IChatClient"/> — always returns the same fixed assistant text on
    /// both paths (the group chat host drives participants through the streaming one). Zero
    /// network calls. Same shape as EditRoomStepExecutorTests' FakeChatClient.
    /// </summary>
    private sealed class FakeChatClient : IChatClient
    {
        private readonly string _text;

        public FakeChatClient(string text) => _text = text;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _text)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, _text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
