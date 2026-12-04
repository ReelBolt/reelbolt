using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.IntegrationEvents;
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
/// The dailies room at the executor boundary: an ordinary canned group-chat run captured as a golden, and the same room
/// run through the opt-in team path. Both leave the take selection unchanged; the team path asks every judge, publishes a
/// scrubbed team event per turn, and reports token counters on progress.
/// </summary>
public class DailiesRoomStepExecutorTests
{
    private static readonly JsonSerializerOptions ConfigOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions DecisionOptions = new(JsonSerializerDefaults.Web);

    private static readonly Guid ProjectId = Guid.NewGuid();

    private static DailiesRoomStepExecutor CreateExecutor(
        out Mock<IAgentChatClientProvider> chatClients,
        out Mock<IAgentRegistry> agentRegistry,
        RoomTeamEventPublisher? teamEvents = null)
    {
        chatClients = new Mock<IAgentChatClientProvider>();
        var toolProvider = new Mock<IAgentToolProvider>();
        toolProvider.Setup(t => t.GetTools(It.IsAny<AgentType>())).Returns(Array.Empty<AIFunction>());
        agentRegistry = new Mock<IAgentRegistry>();
        var workspace = new Mock<IProjectFileWorkspace>();
        IWorkflowExecutionContextAccessor executionContextAccessor = new WorkflowExecutionContextAccessor();

        return new DailiesRoomStepExecutor(
            chatClients.Object, toolProvider.Object, agentRegistry.Object, workspace.Object,
            executionContextAccessor, NullLogger<DailiesRoomStepExecutor>.Instance, null!, null, null, teamEvents);
    }

    private static StepExecutionContext CreateContext(string? dailiesRoomConfigJson, IReadOnlyList<StepOutputHistoryEntry>? history = null)
    {
        var step = new WorkflowStep
        {
            Id = Guid.NewGuid(),
            StepOrder = 4,
            StepType = StepType.DailiesRoom,
            DailiesRoomConfigJson = dailiesRoomConfigJson
        };

        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = ProjectId },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = string.Empty,
            StepOutputHistory = history ?? [],
            CurrentStepIndex = 3,
            IterationCount = 0,
            CorrelationId = "test",
            CancellationToken = CancellationToken.None
        };
    }

    private static string BuildViewJson() => JsonSerializer.Serialize(new
    {
        view = new
        {
            sources = new object[]
            {
                new { src = 0, durationSec = 6.0, clipId = "v1t1", shots = new[] { new { id = "s0", startSec = 0.0, endSec = 6.0 } } },
                new { src = 1, durationSec = 6.0, clipId = "v1t2", shots = new[] { new { id = "s0", startSec = 0.0, endSec = 6.0 } } }
            }
        },
        meta = new { offeredIdCount = 2 }
    });

    private static string BuildSelectionJson(string takeId) => JsonSerializer.Serialize(new
    {
        selected = new[] { new { takeId, reason = "canned" } },
        planRationale = "canned"
    });

    private static Mock<IReelBoltAgent> DirectorReturning(Mock<IAgentRegistry> agentRegistry, string json)
    {
        var director = new Mock<IReelBoltAgent>();
        director
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = json, Success = true });
        agentRegistry.Setup(r => r.GetByType(AgentType.DailiesDirector, It.IsAny<Guid?>())).Returns(director.Object);
        return director;
    }

    /// <summary>Golden: every prompt, the synthesis prompt and the output of an ordinary dailies room, captured from the group-chat path.</summary>
    [Fact]
    public async Task TeamMode_off_room_is_byte_identical_to_the_golden_capture()
    {
        DailiesRoomStepExecutor executor = CreateExecutor(out Mock<IAgentChatClientProvider> chatClients, out Mock<IAgentRegistry> agentRegistry);
        var roomClient = new ReelBolt.WorkflowEngine.Tests.Team.GoldenCapturingChatClient("v1t1 holds the warmer look across the cut.");
        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(roomClient);
        string? synthesisPrompt = null;
        Mock<IReelBoltAgent> director = DirectorReturning(agentRegistry, BuildSelectionJson("v1t1"));
        director
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Guid?, CancellationToken>((prompt, _, _) => synthesisPrompt = prompt)
            .ReturnsAsync(new AgentRunResult { Output = BuildSelectionJson("v1t1"), Success = true });
        string config = JsonSerializer.Serialize(
            new DailiesRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), Rounds: 1, MaxTurns: 2), ConfigOptions);
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson())]);

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        string captured = string.Join("\n=====\n", roomClient.Prompts.Concat(["SYNTHESIS", synthesisPrompt ?? "", "OUTPUT", result.Output]));
        (bool ok, string message) = ReelBolt.WorkflowEngine.Tests.Team.RoomGolden.Compare("dailiesroom-off.txt", captured);
        ok.Should().BeTrue(message);
    }

    /// <summary>TeamMode on asks every judge, still yields the take selection, publishes a chat turn per turn and one scrubbed team event each.</summary>
    [Fact]
    public async Task TeamMode_on_asks_every_seat_and_publishes_one_scrubbed_event_per_turn()
    {
        List<WorkflowTeamEvent> published = [];
        var bus = new Mock<IBus>();
        bus
            .Setup(b => b.Publish(It.IsAny<WorkflowTeamEvent>(), It.IsAny<CancellationToken>()))
            .Callback<WorkflowTeamEvent, CancellationToken>((evt, _) => published.Add(evt))
            .Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        services.AddSingleton(bus.Object);
        using ServiceProvider provider = services.BuildServiceProvider();

        DailiesRoomStepExecutor executor = CreateExecutor(
            out Mock<IAgentChatClientProvider> chatClients, out Mock<IAgentRegistry> agentRegistry, new RoomTeamEventPublisher(provider));
        var roomClient = new ReelBolt.WorkflowEngine.Tests.Team.GoldenCapturingChatClient("v1t1 holds the warmer look across the cut.");
        chatClients
            .Setup(c => c.GetAsync(It.IsAny<AgentType>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(roomClient);
        Mock<IReelBoltAgent> director = DirectorReturning(agentRegistry, BuildSelectionJson("v1t1"));
        director
            .Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentRunResult { Output = BuildSelectionJson("v1t1"), Success = true });
        string config = JsonSerializer.Serialize(
            new DailiesRoomStepConfig(View: new ExtractInputRef(ExtractInputSource.Previous), Rounds: 1, MaxTurns: 8) with { TeamMode = true },
            ConfigOptions);
        StepExecutionContext context = CreateContext(config, history: [new StepOutputHistoryEntry(1, "Analyze", BuildViewJson())]);
        List<(string Speaker, string Text)> chatTurns = [];
        context.ChatTurnReporter = (index, total, speaker, role, text, ids, ct) =>
        {
            chatTurns.Add((speaker, text));
            return Task.CompletedTask;
        };

        StepExecutionResult result = await executor.ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        TakeSelectionOutput? selection = JsonSerializer.Deserialize<TakeSelectionOutput>(result.Output, DecisionOptions);
        selection!.Selected.Should().ContainSingle().Which.TakeId.Should().Be("v1t1");

        chatTurns.Should().Contain(t => t.Speaker == "Director");
        chatTurns.Should().Contain(t => t.Speaker == "ContinuityJudge");
        chatTurns.Should().HaveCount(5);
        published.Should().HaveCount(chatTurns.Count);
        published.Should().AllSatisfy(e => e.Text.Should().NotContain("v1t1"));
    }
}
