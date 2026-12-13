#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services;
using ReelBolt.WorkflowEngine.Services.Messaging;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// A stored compile step reaches the REAL dispatch loop of <see cref="WorkflowExecutorService"/> with the executors registered as in
/// production (production has no compile executor). The loop converts it to its render plan step and hands it to the real planner:
/// it is never refused and never falls through to the Agent executor. Every real executor is wrapped only to record which one ran.
/// </summary>
public sealed class StoredCompileDispatchTests : IDisposable
{
    private readonly string _database = "stored-compile-" + Guid.NewGuid().ToString("N");
    private CompositionRootHarness? _root;

    public void Dispose() => _root?.Dispose();

    private sealed class Recording(IStepExecutor inner, List<(StepType Type, string Executor)> dispatched) : IStepExecutor
    {
        public StepType StepType => inner.StepType;

        public Task<StepExecutionResult> ExecuteAsync(StepExecutionContext context)
        {
            lock (dispatched) dispatched.Add((context.Step.StepType, inner.GetType().Name));
            return inner.ExecuteAsync(context);
        }
    }

    private sealed class QuietPublisher : IWorkflowEventPublisher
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

    private sealed record Rig(WorkflowExecutorService Service, IServiceProvider Provider, List<(StepType Type, string Executor)> Dispatched, Guid ExecutionId, Guid CompileStepId);

    private Rig Build()
    {
        List<(StepType Type, string Executor)> dispatched = [];
        _root = CompositionRootHarness.Build("stored-compile", (services, configuration) =>
        {
            services.AddWorkflowEngineServices(configuration);
            services.RemoveAll<DbContextOptions<WorkflowEngineDbContext>>();
            services.RemoveAll<IDbContextFactory<WorkflowEngineDbContext>>();
            services.RemoveAll<WorkflowEngineDbContext>();
            services.RemoveAll<IDbContextOptionsConfiguration<WorkflowEngineDbContext>>();
            services.AddDbContextFactory<WorkflowEngineDbContext>(o => o.UseInMemoryDatabase(_database)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
        });
        IServiceProvider provider = _root.Services;
        ExecutionLeaseService lease = provider.GetRequiredService<ExecutionLeaseService>();

        Guid agentId = Guid.NewGuid(), projectId = Guid.NewGuid(), workflowId = Guid.NewGuid(), executionId = Guid.NewGuid(), stepId = Guid.NewGuid();
        using (IServiceScope scope = provider.CreateScope())
        {
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            db.Projects.Add(new Project { Id = projectId });
            db.AgentDefinitions.Add(new AgentDefinition { Id = agentId, Name = "Render", AgentType = AgentType.VideoTransform, IsBuiltIn = true });
            db.WorkflowDefinitions.Add(new WorkflowDefinition { Id = workflowId, ProjectId = projectId, Name = "w", Kind = WorkflowDefinitionKind.Standard, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.WorkflowSteps.Add(new WorkflowStep
            {
                Id = stepId,
                AgentDefinitionId = agentId,
                WorkflowDefinitionId = workflowId,
                StepOrder = 1,
                StepType = StepType.VideoCompile,
                PlanConfigJson = JsonSerializer.Serialize(
                    new RunTimelineStepConfig(1, new ExtractInputRef(ExtractInputSource.Step, StepOrder: 1), 1),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })
            });
            db.WorkflowSteps.Add(new WorkflowStep
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflowId,
                StepOrder = 2,
                AgentDefinitionId = agentId,
                StepType = StepType.TimelineRender,
                TimelineRenderConfigJson = """{"useRunTimeline":true}"""
            });
            DateTime started = DateTime.UtcNow.AddMinutes(-5);
            db.WorkflowExecutions.Add(new WorkflowExecution
            {
                Id = executionId,
                WorkflowDefinitionId = workflowId,
                ProjectId = projectId,
                LeaseOwner = lease.InstanceId,
                FirstStartedAt = started,
                StartedAt = started,
                Status = ExecutionStatus.Queued
            });
            db.SaveChanges();
        }

        IStepExecutor[] real = [.. provider.GetServices<IStepExecutor>()];
        real.Should().NotContain(e => e.StepType == StepType.VideoCompile, "production registers no compile executor");
        WorkflowExecutorService service = new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new QuietPublisher(),
            NullLogger<WorkflowExecutorService>.Instance,
            [.. real.Select(e => new Recording(e, dispatched))],
            new RabbitMqHelper(new ConfigurationBuilder().Build()),
            Options.Create(new WorkflowHardeningOptions()),
            new ExecutionCancellationRegistry());
        return new Rig(service, provider, dispatched, executionId, stepId);
    }

    private static void AssertConvertedAndPlanned(Rig rig)
    {
        using IServiceScope scope = rig.Provider.CreateScope();
        WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
        WorkflowExecution run = db.WorkflowExecutions.AsNoTracking().Single(e => e.Id == rig.ExecutionId);
        string results = string.Join(";", db.WorkflowStepResults.AsNoTracking().Select(x => x.Status + ":" + x.ErrorDetails));
        string why = $"run {run.Status}: {run.ErrorMessage}; results {results}; dispatched {string.Join(",", rig.Dispatched)}";
        rig.Dispatched.Should().Contain(d => d.Executor == nameof(ResolveRunTimelineStepExecutor), "the stored compile is converted and handed to the real render plan step executor (" + why + ")");
        rig.Dispatched.Should().NotContain(d => d.Executor == nameof(AgentStepExecutor), "a stored compile never falls through to the Agent executor");
        rig.Dispatched.Should().NotContain(d => d.Type == StepType.VideoCompile, "no executor is ever asked to run a compile");
    }

    [Fact]
    public async Task A_stored_compile_in_a_normal_run_is_converted_at_dispatch_and_planned_never_refused_nor_sent_to_the_agent()
    {
        Rig rig = Build();

        try { await rig.Service.ExecuteAsync(rig.ExecutionId, "corr", CancellationToken.None); }
        catch (InvalidOperationException ex) { ex.Message.Should().NotContain("TimelineChangeSet"); }

        AssertConvertedAndPlanned(rig);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_compile_met_again_by_a_retry_or_a_resume_is_converted_again_and_handed_to_the_render_plan_step(bool resume)
    {
        Rig rig = Build();
        try { await rig.Service.ExecuteAsync(rig.ExecutionId, "corr", CancellationToken.None); } catch (InvalidOperationException) { }
        int first = rig.Dispatched.Count(d => d.Executor == nameof(ResolveRunTimelineStepExecutor));

        using (IServiceScope scope = rig.Provider.CreateScope())
        {
            WorkflowEngineDbContext db = scope.ServiceProvider.GetRequiredService<WorkflowEngineDbContext>();
            WorkflowExecution execution = await db.WorkflowExecutions.SingleAsync(e => e.Id == rig.ExecutionId);
            execution.Status = ExecutionStatus.Queued;
            execution.PendingResume = resume;
            await db.SaveChangesAsync();
        }

        try { await rig.Service.ExecuteAsync(rig.ExecutionId, "corr-again", CancellationToken.None); } catch (InvalidOperationException) { }

        first.Should().BeGreaterThan(0);
        rig.Dispatched.Count(d => d.Executor == nameof(ResolveRunTimelineStepExecutor)).Should().BeGreaterThan(first, "the stored compile is dispatched again after the retry or resume");
        AssertConvertedAndPlanned(rig);
    }
}
