using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Apps;
using ReelBolt.Shared.Workflows.StepOutputs;
using ReelBolt.Shared.Workflows.VideoEvents;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Agents.Tools;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Messaging;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// One run of each receipt edition through <c>WorkflowExecutorService</c> itself (the real step loop, the real
/// <c>AgentStepExecutor</c> and ambient scopes) against fakes: fake agents record what they were handed, fake executors stand in
/// for the other step types. The footage editions reach their compile; the promo edition reaches the Author step.
/// </summary>
public class ReceiptEditionRunTests
{
    private const string ReceiptEnvelope =
        "{\"view\":{\"ok\":true,\"has\":{\"shots\":4,\"speech\":3}},\"meta\":{\"viewMode\":\"Receipt\",\"receipt\":{\"ranges\":[{\"kind\":\"shots\",\"src\":0,\"ids\":\"s0-s3\"}],\"multiSource\":false}}}";

    private sealed class NoOpEventPublisher : IWorkflowEventPublisher
    {
        public Task PublishExecutionRunningAsync(WorkflowExecution execution, CancellationToken ct) => Task.CompletedTask;
        public Task PublishStepStartedAsync(WorkflowExecution execution, WorkflowStep step, WorkflowStepResult stepResult, string? inputPreview, CancellationToken ct) => Task.CompletedTask;
        public Task PublishStepCompletedAsync(WorkflowExecution execution, WorkflowStep step, WorkflowStepResult stepResult, StepExecutionResult stepExecutionResult, CancellationToken ct) => Task.CompletedTask;
        public Task PublishStepProgressAsync(WorkflowExecution execution, WorkflowStep step, WorkflowStepResult stepResult, string stage, int? percentComplete, CancellationToken ct, int? tokensUsedSoFar = null, int? inputTokensSoFar = null, int? outputTokensSoFar = null) => Task.CompletedTask;
        public Task PublishStepChatTurnAsync(WorkflowExecution execution, WorkflowStep step, WorkflowStepResult stepResult, int turnIndex, int? totalTurns, string speaker, string speakerRole, string text, IReadOnlyList<string> idsMentioned, CancellationToken ct) => Task.CompletedTask;
        public Task PublishStepDiagnosticsAsync(WorkflowExecution execution, WorkflowStep step, WorkflowStepResult stepResult, StepExecutionResult stepExecutionResult, CancellationToken ct) => Task.CompletedTask;
        public Task PublishExecutionCompletedAsync(WorkflowExecution execution, CancellationToken ct) => Task.CompletedTask;
        public Task PublishExecutionFailedAsync(WorkflowExecution execution, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeExecutor(StepType type, Func<StepExecutionContext, StepExecutionResult> run) : IStepExecutor
    {
        public StepType StepType => type;
        public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context) => Task.FromResult(run(context));
    }

    /// <summary>What a fake agent was handed and what the ambient scopes gave the agent it stands for.</summary>
    private sealed record AgentSeen(AgentType Type, string Input, string[] Tools, string Prompt);

    private sealed class Run(IReadOnlyList<AgentSeen> agents, List<StepType> reached, ExecutionStatus status, WorkflowExecution execution, Exception? error)
    {
        public Exception? Error => error;
        public IReadOnlyList<AgentSeen> Agents => agents;
        public List<StepType> Reached => reached;
        public ExecutionStatus Status => status;
        public WorkflowExecution Execution => execution;
    }

    private static AIFunction Fn(string name) => AIFunctionFactory.Create(() => "x", name);

    private static async Task<Run> RunEditionAsync(string key, Func<WorkflowStep, int, string> agentOutput, StepType stopAt)
    {
        WorkflowTemplateDefinition edition = WorkflowTemplateCatalog.GetByKey(key)!;
        string db = Guid.NewGuid().ToString();
        ServiceCollection services = new();
        services.AddDbContext<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(db));
        Mock<IAgentToolProvider> provider = new();
        provider.Setup(p => p.GetTools(It.IsAny<AgentType>())).Returns([]);
        provider.Setup(p => p.GetReceiptTools(It.IsAny<AgentType>())).Returns([Fn("GetVideoOutline")]);
        provider.Setup(p => p.GetStepOutputReadTools()).Returns([Fn("ReadAnalysisSection")]);
        services.AddSingleton(provider.Object);
        ServiceProvider root = services.BuildServiceProvider();
        using IServiceScope seedScope = root.CreateScope();
        WorkflowEngineDbContext context = seedScope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();

        Guid projectId = Guid.NewGuid(), definitionId = Guid.NewGuid(), executionId = Guid.NewGuid();
        Dictionary<AgentType, AgentDefinition> agents = edition.Steps.Select(s => s.AgentType).Distinct()
            .ToDictionary(t => t, t => new AgentDefinition { Id = Guid.NewGuid(), Name = t.ToString(), AgentType = t, IsBuiltIn = t == AgentType.VideoTransform, SystemPrompt = "" });
        List<WorkflowStep> steps = [.. edition.Steps.Select((d, i) => new WorkflowStep
        {
            Id = Guid.NewGuid(), WorkflowDefinitionId = definitionId, StepOrder = i + 1, StepType = d.StepType, Label = d.Label,
            AgentDefinitionId = agents[d.AgentType].Id, AgentDefinition = agents[d.AgentType],
            AgentInputContextMode = d.AgentInputContextMode,
            SelectedPriorStepOrdersJson = d.SelectedPriorStepOrders is { Count: > 0 } o ? JsonSerializer.Serialize(o) : null,
            VideoAnalyzeConfigJson = d.VideoAnalyzeConfigJson,
            CacheMode = StepCacheMode.Never
        })];
        WorkflowDefinition definition = new() { Id = definitionId, Name = "t", ProjectId = projectId, Steps = steps };
        WorkflowExecution execution = new() { Id = executionId, WorkflowDefinitionId = definitionId, ProjectId = projectId, Status = ExecutionStatus.Queued, WorkflowDefinition = definition };
        context.AgentDefinitions.AddRange(agents.Values);
        context.WorkflowDefinitions.Add(definition);
        context.WorkflowExecutions.Add(execution);
        await context.SaveChangesAsync();

        List<AgentSeen> seen = [];
        List<StepType> reached = [];
        Mock<IAgentRegistry> registry = new();
        foreach (AgentType type in agents.Keys)
        {
            Mock<IReelBoltAgent> agent = new();
            agent.Setup(a => a.Name).Returns(type.ToString());
            agent.Setup(a => a.AgentType).Returns(type);
            agent.Setup(a => a.Tools).Returns([]);
            AgentType captured = type;
            agent.Setup(a => a.RunAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string input, Guid? _, CancellationToken _) =>
                {
                    IReadOnlyList<AIFunction> tools = StepOutputReadAmbient.Augment(AnalysisReadAmbient.Augment([], captured));
                    string prompt = StepOutputReadAmbient.Decorate(AnalysisReadAmbient.Decorate("PROMPT", captured));
                    seen.Add(new AgentSeen(captured, input, [.. tools.Select(t => t.Name)], prompt));
                    return new AgentRunResult { Success = true, Output = agentOutput(steps.First(s => s.AgentDefinition!.AgentType == captured), seen.Count) };
                });
            registry.Setup(r => r.GetByType(type, It.IsAny<Guid?>())).Returns(agent.Object);
        }

        Mock<IWorkflowExecutionContextAccessor> accessor = new();
        accessor.Setup(a => a.BeginScope(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<Guid?>()))
            .Returns(Mock.Of<IDisposable>());
        AgentStepExecutor agentExecutor = new(registry.Object, accessor.Object, Mock.Of<IMotionGraphicsPlacementAnnotator>(),
            new ConfigurationBuilder().Build(), Mock.Of<ReelBolt.WorkflowEngine.Execution.Decision.IDecisionGate>(), NullLogger<AgentStepExecutor>.Instance);

        List<IStepExecutor> executors = [agentExecutor];
        foreach (StepType type in edition.Steps.Select(s => s.StepType).Distinct().Where(t => t != StepType.Agent))
        {
            StepType captured = type;
            executors.Add(new FakeExecutor(type, c =>
            {
                reached.Add(captured);
                bool stop = captured == stopAt;
                return new StepExecutionResult
                {
                    Output = captured == StepType.VideoAnalyze ? ReceiptEnvelope : "{\"ok\":true}",
                    NextStepIndex = stop ? c.AllSteps.Count : c.CurrentStepIndex + 1,
                    NewIterationCount = c.IterationCount,
                    Status = StepStatus.Completed
                };
            }));
        }

        executors.AddRange(ConvertedFilmStubs.ForTheStepsTheEngineAddsAroundAFilmStep([.. executors]).Where(stub => executors.All(e => e.StepType != stub.StepType)));

        WorkflowExecutorService service = new(
            scopeFactory: root.GetRequiredService<IServiceScopeFactory>(),
            eventPublisher: new NoOpEventPublisher(),
            logger: NullLogger<WorkflowExecutorService>.Instance,
            executors: executors,
            rabbitHelper: new RabbitMqHelper(new ConfigurationBuilder().Build()),
            hardeningOptions: Options.Create(new WorkflowHardeningOptions()),
            cancellationRegistry: new ExecutionCancellationRegistry());
        Exception? error = null;
        try
        {
            await service.ExecuteAsync(executionId, "corr", CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            error = ex;
        }

        WorkflowExecution after = await context.WorkflowExecutions.AsNoTracking().SingleAsync(e => e.Id == executionId);
        return new Run(seen, reached, after.Status, after, error);
    }

    [Theory]
    [InlineData(ReceiptEditions.EditMyVideoKey)]
    [InlineData(ReceiptEditions.SoundEffectsKey)]
    public async Task A_footage_edition_runs_through_the_executor_hands_its_agents_the_receipt_and_the_read_tools_and_reaches_the_compile(string key)
    {
        Run run = await RunEditionAsync(key, (_, _) => "{\"keep\":[],\"editRationale\":\"x\"}", StepType.ResolveRunTimeline);

        run.Error.Should().BeNull();
        run.Status.Should().Be(ExecutionStatus.Passed, because: run.Execution.ErrorMessage);
        run.Reached.Should().Contain(StepType.ResolveRunTimeline, "the run reached the compile");
        run.Agents.Should().NotBeEmpty();
        AgentSeen first = run.Agents[0];
        first.Input.Should().Contain("\"has\"").And.NotContain("\"receipt\"", "the agent is handed the receipt view, not meta.receipt");
        first.Tools.Should().Contain("GetVideoOutline", "the analysis read tools reach the agent of a receipt run");
        first.Tools.Should().NotContain("ReadAnalysisSection");
        first.Prompt.Should().Contain(AnalysisReadGuidance.Marker);
    }

    private static string ReceiptsOf(string input)
    {
        int from = input.IndexOf(StepOutputReceipts.Marker, StringComparison.Ordinal);
        int to = input.IndexOf("[END STEP OUTPUT RECEIPTS]", StringComparison.Ordinal);
        return from < 0 || to < from ? string.Empty : input[from..to];
    }

    [Fact]
    public async Task The_promo_edition_runs_through_the_executor_with_receipts_and_the_read_tool_on_the_later_agents_and_reaches_the_author()
    {
        Run run = await RunEditionAsync(ReceiptEditions.LeanContextPromoKey,
            (step, n) => new JsonObject { ["step"] = step.StepOrder, ["items"] = new JsonArray("a", "b"), ["note"] = "SECRET-" + n }.ToJsonString(),
            StepType.ReviewLoop);

        // The fake Author never renders, so the real Author step ends the run with its own render check: that is the Author stage reached.
        run.Error.Should().NotBeNull().And.Subject.As<Exception>().Message.Should().Contain("Author step did not produce a rendered media artifact");
        WorkflowTemplateDefinition edition = WorkflowTemplateCatalog.GetByKey(ReceiptEditions.LeanContextPromoKey)!;
        int[] receiptSteps = [.. edition.Steps.Select((s, i) => (s, i)).Where(x => x.s.AgentInputContextMode == AgentInputContextMode.SelectedPriorStepsReceipts).Select(x => x.i + 1)];
        receiptSteps.Should().Equal(7, 8, 10, 11);

        AgentSeen[] receipts = [.. run.Agents.Where(a => a.Input.Contains(StepOutputReceipts.Marker, StringComparison.Ordinal))];
        receipts.Select(a => a.Type).Distinct().Should().Equal(AgentType.RemotionComponentTranslator, AgentType.AnimationStrategyAgent, AgentType.DirectorAgent, AgentType.AuthorAgent);
        receipts.Should().OnlyContain(a => a.Tools.Contains("ReadAnalysisSection") && a.Prompt.Contains(StepOutputReadGuidance.Marker));
        receipts.Should().OnlyContain(a => !ReceiptsOf(a.Input).Contains("SECRET-"), "the receipts carry no content (a retry's own guidance may quote the agent's earlier answer)");
        AgentSeen[] others = [.. run.Agents.Except(receipts)];
        others.Should().NotBeEmpty().And.OnlyContain(a => !a.Tools.Contains("ReadAnalysisSection") && !a.Prompt.Contains(StepOutputReadGuidance.Marker));
        run.Agents.Last(a => a.Type == AgentType.AuthorAgent).Input.Should().Contain(StepOutputReceipts.Marker, "the Author stage was reached on receipts");
    }
}
