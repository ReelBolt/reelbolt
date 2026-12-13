#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Data.Models;
using ReelBolt.WorkflowEngine.Agents;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.Decision;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Messaging;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public partial class VideoReviewPassHistoryTests
{
    private const string JoinedPlan =
        """{"status":"completed","segments":2,"outputDurationSec":8.0,"retainedRatio":0.4,"planOnly":true,"encoded":false,"speech":{"totalSentences":4,"droppedMeaningShare":0.5,"incompleteSentenceCount":2,"reorderedCount":0,"reorderPermitted":false,"joinedFragmentCount":1,"punctuationReliable":true,"fails":true}}""";

    /// <summary>S48: the real review loop puts the [SPEECH] block in the reviewer's input.</summary>
    [Fact]
    public async Task The_speech_block_reaches_the_reviewers_input_built_by_the_review_loop()
    {
        var options = new DbContextOptionsBuilder<WorkflowEngineDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new WorkflowEngineDbContext(options);
        Guid projectId = Guid.NewGuid(), workflowDefId = Guid.NewGuid(), executionId = Guid.NewGuid();

        AgentDefinition analyzeAgent = new() { Id = Guid.NewGuid(), Name = "Analyze", AgentType = AgentType.VideoTransform, IsBuiltIn = true, SystemPrompt = "" };
        AgentDefinition editorAgent = new() { Id = Guid.NewGuid(), Name = "Editor", AgentType = AgentType.VideoStoryEditor, SystemPrompt = "" };
        AgentDefinition compileAgent = new() { Id = Guid.NewGuid(), Name = "Compile", AgentType = AgentType.VideoTransform, IsBuiltIn = true, SystemPrompt = "" };
        AgentDefinition reviewAgent = new() { Id = Guid.NewGuid(), Name = "Review", AgentType = AgentType.VideoReviewAgent, SystemPrompt = "" };
        WorkflowStep step1 = new() { Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze, AgentDefinitionId = analyzeAgent.Id, AgentDefinition = analyzeAgent };
        WorkflowStep step2 = new() { Id = Guid.NewGuid(), StepOrder = 2, StepType = StepType.Agent, AgentDefinitionId = editorAgent.Id, AgentDefinition = editorAgent, AgentInputContextMode = AgentInputContextMode.PreviousStepOnly };
        WorkflowStep step3 = new() { Id = Guid.NewGuid(), StepOrder = 3, StepType = StepType.VideoCompile, AgentDefinitionId = compileAgent.Id, AgentDefinition = compileAgent };
        WorkflowStep step4 = new() { Id = Guid.NewGuid(), StepOrder = 4, StepType = StepType.ReviewLoop, AgentDefinitionId = reviewAgent.Id, AgentDefinition = reviewAgent, LoopTargetStepOrder = 2, MaxIterations = 1, MinScore = 8, AgentInputContextMode = AgentInputContextMode.FullWorkflow };
        WorkflowDefinition definition = new() { Id = workflowDefId, Name = "test", ProjectId = projectId, Steps = new List<WorkflowStep> { step1, step2, step3, step4 } };
        WorkflowExecution execution = new() { Id = executionId, WorkflowDefinitionId = workflowDefId, ProjectId = projectId, Status = ExecutionStatus.Queued, WorkflowDefinition = definition };
        db.AgentDefinitions.AddRange(analyzeAgent, editorAgent, compileAgent, reviewAgent);
        db.WorkflowDefinitions.Add(definition);
        db.WorkflowExecutions.Add(execution);
        await db.SaveChangesAsync();

        var received = new List<string>();
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetByType(It.IsAny<AgentType>(), It.IsAny<Guid?>())).Returns(RecordingReviewer(received, [9]));
        IStepExecutor[] executors =
        {
            new FixedOutputExecutor(StepType.VideoAnalyze, """{"view":{"shots":[{"id":"s1"}]}}"""),
            new FixedOutputExecutor(StepType.Agent, """{"keep":[{"fromId":"s1","toId":"s1"}]}"""),
            new ShrinkingPlanCompileExecutor(JoinedPlan),
            new ReviewLoopStepExecutor(registry.Object, ContextAccessor().Object, new Mock<IDecisionGate>().Object, NullLogger<ReviewLoopStepExecutor>.Instance)
        };
        var service = new WorkflowExecutorService(
            scopeFactory: new FakeScopeFactory(db),
            eventPublisher: new NoOpEventPublisher(),
            logger: NullLogger<WorkflowExecutorService>.Instance,
            executors: [.. executors, .. ConvertedFilmStubs.ForTheStepsTheEngineAddsAroundAFilmStep(executors)],
            rabbitHelper: new RabbitMqHelper(new ConfigurationBuilder().Build()),
            hardeningOptions: Options.Create(new WorkflowHardeningOptions()),
            cancellationRegistry: new ExecutionCancellationRegistry());

        await service.ExecuteAsync(executionId, "corr-1", System.Threading.CancellationToken.None);

        received.Should().NotBeEmpty();
        received[0].Should().Contain("[SPEECH]").And.Contain("joinedFragments 1").And.Contain("capped at 6");
    }
}
