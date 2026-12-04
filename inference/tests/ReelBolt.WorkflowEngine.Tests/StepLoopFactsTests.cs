using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Rooms;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Context;
using ReelBolt.WorkflowEngine.Execution.Decision;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Phase 0 of the shared project engine: what a step's model loop did is recorded next to its tokens
/// (workflow_step_results.model_calls and the other loop-fact columns). Measurement only, so the
/// contract here is "recorded when a model call happened, null when none did".
/// </summary>
public class StepLoopFactsTests
{
    [Fact]
    public async Task An_agent_step_records_its_loop_facts_on_the_context()
    {
        IReelBoltAgent agent = Agent(AgentType.ScriptwriterAgent, _ => new AgentRunResult
        {
            Output = "script",
            TokensUsed = 100,
            InputTokens = 80,
            OutputTokens = 20,
            ModelCalls = 3,
            ToolCalls = [new AgentToolCallTrace { ToolName = "t1" }, new AgentToolCallTrace { ToolName = "t2" }],
            CachedInputTokens = 40,
            PeakContextChars = 12_345,
            CharsCompacted = 600,
            CompactedCalls = 1,
            ToolLoopCapReached = true
        });
        StepExecutionContext context = Context(AgentType.ScriptwriterAgent);

        StepExecutionResult result = await Executor(agent).ExecuteAsync(context);

        result.Status.Should().Be(StepStatus.Completed);
        StepLoopFacts facts = context.LoopFacts;
        facts.HasData.Should().BeTrue();
        facts.ModelCalls.Should().Be(3);
        facts.ToolCallCount.Should().Be(2);
        facts.CachedInputTokens.Should().Be(40);
        facts.PeakContextChars.Should().Be(12_345);
        facts.CharsCompacted.Should().Be(600);
        facts.CompactedCalls.Should().Be(1);
        facts.IterationCapReached.Should().BeTrue();
        facts.InputChars.Should().BePositive("the prompt the agent was given is measured");
    }

    [Fact]
    public async Task An_agent_run_that_made_no_model_call_leaves_every_fact_null()
    {
        IReelBoltAgent agent = Agent(AgentType.ScriptwriterAgent, _ => new AgentRunResult { Output = "script" });
        StepExecutionContext context = Context(AgentType.ScriptwriterAgent);

        await Executor(agent).ExecuteAsync(context);

        StepLoopFacts facts = context.LoopFacts;
        facts.HasData.Should().BeFalse();
        facts.ModelCalls.Should().BeNull();
        facts.ToolCallCount.Should().BeNull();
        facts.CachedInputTokens.Should().BeNull();
        facts.InputChars.Should().BeNull();
        facts.PeakContextChars.Should().BeNull();
        facts.CharsCompacted.Should().BeNull();
        facts.CompactedCalls.Should().BeNull();
        facts.IterationCapReached.Should().BeNull();

        WorkflowStepResult row = new();
        WorkflowExecutorService.ApplyLoopFacts(row, facts);
        row.ModelCalls.Should().BeNull("a step with no model call is never zero-filled");
        row.IterationCapReached.Should().BeNull();
        row.CachedInputTokens.Should().BeNull();
    }

    [Fact]
    public void The_facts_are_written_onto_the_step_result_row()
    {
        StepLoopFacts facts = new();
        facts.RecordRun(
            new AgentRunResult
            {
                Output = "x",
                ModelCalls = 2,
                ToolCalls = [new AgentToolCallTrace { ToolName = "t" }],
                CachedInputTokens = 10,
                PeakContextChars = 500,
                CharsCompacted = 30,
                CompactedCalls = 1
            },
            inputChars: 111);
        facts.RecordRun(new AgentRunResult { Output = "y", ModelCalls = 1, PeakContextChars = 900, CharsCompacted = 5, CompactedCalls = 1 });
        WorkflowStepResult row = new();

        WorkflowExecutorService.ApplyLoopFacts(row, facts);

        row.ModelCalls.Should().Be(3);
        row.ToolCallCount.Should().Be(1);
        row.CachedInputTokens.Should().Be(10);
        row.InputChars.Should().Be(111);
        row.PeakContextChars.Should().Be(900, "the largest context over the step's runs");
        row.CharsCompacted.Should().Be(35);
        row.CompactedCalls.Should().Be(2);
        row.IterationCapReached.Should().BeFalse();
    }

    [Fact]
    public void A_room_sums_its_turns_and_synthesis_into_the_step_facts()
    {
        StepLoopFacts facts = new();
        EditRoomStepExecutor.RoomUsage usage = new(facts);

        usage.Add(new RoomTurnResult("Seat", "t", IsError: false, TimeSpan.Zero, 100, 10, CachedInputTokens: 60));
        usage.Add(new RoomTurnResult("Seat2", "t", IsError: false, TimeSpan.Zero, 100, 10));
        usage.Add(new RoomTurnResult("Seat3", "fallback", IsError: true, TimeSpan.Zero));
        usage.Add(new AgentRunResult { Output = "d", InputTokens = 5, OutputTokens = 5, ModelCalls = 2, CachedInputTokens = 3 });

        facts.ModelCalls.Should().Be(4, "two plain turns and a two-call synthesis; the errored turn made none");
        facts.CachedInputTokens.Should().Be(63);
        usage.InputOrNull.Should().Be(205, "the token split is unchanged by recording facts");
    }

    [Fact]
    public void A_room_of_seat_turns_only_leaves_the_tool_call_count_null()
    {
        StepLoopFacts facts = new();
        EditRoomStepExecutor.RoomUsage usage = new(facts);

        usage.Add(new RoomTurnResult("Seat", "t", IsError: false, TimeSpan.Zero, 100, 10));
        usage.Add(new RoomTurnResult("Seat2", "t", IsError: false, TimeSpan.Zero, 100, 10));

        facts.ModelCalls.Should().Be(2, "one counted call per seat turn (a lower bound)");
        facts.ToolCallCount.Should().BeNull("seat tool calls are not counted, so no false zero is reported");
    }

    [Fact]
    public void A_room_usage_without_facts_still_sums_tokens()
    {
        EditRoomStepExecutor.RoomUsage usage = new();
        usage.Add(new RoomTurnResult("Seat", "t", IsError: false, TimeSpan.Zero, 7, 3));
        usage.Total.Should().Be(10);
    }

    [Fact]
    public void The_loop_stats_sum_cached_input_tokens_clamped_per_call_and_stay_null_when_unreported()
    {
        ToolLoopRunStats none = new();
        none.RecordUsage(new UsageDetails { InputTokenCount = 100, OutputTokenCount = 5 });
        none.CachedInputTokens.Should().BeNull();

        ToolLoopRunStats stats = new();
        stats.RecordUsage(new UsageDetails { InputTokenCount = 100, CachedInputTokenCount = 60 });
        stats.RecordUsage(new UsageDetails { InputTokenCount = 10, CachedInputTokenCount = 50 });
        stats.CachedInputTokens.Should().Be(70, "a call's cached count is capped at its input, as metering does");
    }

    [Fact]
    public void The_baseline_report_is_one_read_only_statement_over_the_recorded_columns()
    {
        string path = Path.Combine(RepositoryRoot(), "infra", "metering", "agent-step-baseline.sql");
        if (!File.Exists(path))
        {
            if (File.Exists(Path.Combine(RepositoryRoot(), "COMMERCIAL.md")))
                return;
            File.Exists(path).Should().BeTrue();
        }
        string[] code = File.ReadAllLines(path).Where(l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal)).ToArray();
        string sql = string.Join("\n", code);

        sql.Count(c => c == ';').Should().Be(1, "one statement");
        sql.TrimEnd().Should().EndWith(";");
        Regex.IsMatch(sql, @"\b(insert|update|delete|alter|drop|create|grant|truncate)\b", RegexOptions.IgnoreCase)
            .Should().BeFalse("the report writes nothing");
        sql.TrimStart().Should().StartWith("WITH");

        sql.Should().NotContain("tool_calls_json", "powerbi_ro cannot read it, and the report runs as powerbi_ro");
        foreach (string needle in new[]
                 {
                     "usage_events", "LlmInputTokens", "LlmCachedInputTokens", "LlmOutputTokens", "from_cache", "template_key",
                     "model_calls", "tool_call_count", "input_chars", "peak_context_chars",
                     "credits_charged_millis", "percentile_cont", ":'since'", ":'until'", ":'template_keys'", ":'status'"
                 })
        {
            sql.Should().Contain(needle);
        }
    }

    [Fact]
    public void The_inference_api_model_maps_none_of_the_loop_fact_columns()
    {
        using ReelBolt.Inference.Api.Data.InferenceApiDbContext db = new(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<ReelBolt.Inference.Api.Data.InferenceApiDbContext>()
                .UseNpgsql("Host=localhost;Database=model-only")
                .Options);

        var entity = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
            .GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>(db).Model.FindEntityType(typeof(WorkflowStepResult))!;
        string[] columns = entity.GetProperties().Select(p => p.GetColumnName()).ToArray();

        columns.Should().Contain("tokens_used", "the API still maps the table");
        columns.Should().NotContain(
        [
            "cached_input_tokens", "model_calls", "tool_call_count", "input_chars",
            "peak_context_chars", "chars_compacted", "compacted_calls", "iteration_cap_reached"
        ]);
    }

    private static IReelBoltAgent Agent(AgentType type, Func<string, AgentRunResult> run)
    {
        var agent = new Mock<IReelBoltAgent>();
        agent.Setup(a => a.Name).Returns(type.ToString());
        agent.Setup(a => a.AgentType).Returns(type);
        agent.Setup(a => a.Tools).Returns(Array.Empty<AIFunction>());
        agent.Setup(a => a.OutputSchemaType).Returns((Type?)null);
        agent.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string prompt, Guid? _, CancellationToken _) => run(prompt));
        return agent.Object;
    }

    private static AgentStepExecutor Executor(IReelBoltAgent agent)
    {
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetByType(It.IsAny<AgentType>(), It.IsAny<Guid?>())).Returns(agent);
        return new AgentStepExecutor(
            registry.Object,
            new WorkflowExecutionContextAccessor(),
            Mock.Of<IMotionGraphicsPlacementAnnotator>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(),
            Mock.Of<IDecisionGate>(),
            NullLogger<AgentStepExecutor>.Instance);
    }

    private static StepExecutionContext Context(AgentType agentType)
    {
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = 1,
            StepType = StepType.Agent,
            AgentInputContextMode = AgentInputContextMode.FullWorkflow,
            AgentDefinition = new AgentDefinition
            {
                Id = Guid.NewGuid(),
                Name = agentType.ToString(),
                AgentType = agentType,
                Description = string.Empty,
                SystemPrompt = string.Empty,
                IsBuiltIn = true
            }
        };

        return new StepExecutionContext
        {
            Execution = new WorkflowExecution { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid() },
            Step = step,
            AllSteps = [step],
            AccumulatedOutput = "earlier output",
            StepOutputHistory = [],
            CurrentStepIndex = 0,
            IterationCount = 0,
            CorrelationId = "correlation",
            CancellationToken = CancellationToken.None
        };
    }

    private static string RepositoryRoot()
    {
        for (string? dir = Path.GetDirectoryName(typeof(StepLoopFactsTests).Assembly.Location); dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "inference", "ReelBolt.sln"))) return dir;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
