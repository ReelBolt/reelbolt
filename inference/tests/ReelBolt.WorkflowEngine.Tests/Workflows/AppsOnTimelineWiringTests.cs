using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReelBolt.Inference.Api;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.PublicApi.Runs;
using ReelBolt.Inference.Api.Services.Styles;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Briefs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using Xunit;
using EditTimelineDocument = ReelBolt.Shared.Editing.EditTimeline;

namespace ReelBolt.WorkflowEngine.Tests.Workflows;

public sealed class AppsOnTimelineWiringTests
{
    private static readonly Guid UserId = Guid.Parse("10000000-0000-4000-8000-000000000001");

    private sealed class User : ICurrentUser
    {
        public Guid UserId { get; } = AppsOnTimelineWiringTests.UserId;
        public string Email => "t@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId { get; } = TestTenancy.OrgOf(AppsOnTimelineWiringTests.UserId);
        public OrganizationRole? OrgRole => OrganizationRole.Owner;
        public bool IsPlatformAdmin => false;
    }

    private sealed class Recorder
    {
        public List<RunChoices?> Choices { get; } = [];
    }

    private sealed class RecordingExecutionService(InferenceApiDbContext db, Recorder recorder) : IWorkflowExecutionService
    {
        public Task<WorkflowExecutionResponse> QueueAsync(
            Guid projectId, Guid workflowId, Guid initiatedByUserId, string? userRequest, ExecutionInitiator initiator, CancellationToken ct,
            bool regenerateVideoClips, RunChoices? runChoices, WorkflowDefinitionKind kind, Guid? executionId, Func<CancellationToken, Task>? beforePublish = null)
            => throw new NotSupportedException();

        public async Task<WorkflowExecutionResponse> ExecuteAsync(
            Guid projectId, Guid workflowId, Guid initiatedByUserId, string? userRequest, ExecutionInitiator initiator, CancellationToken ct,
            bool regenerateVideoClips = false, RunChoices? runChoices = null)
        {
            recorder.Choices.Add(runChoices);
            WorkflowExecution execution = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflowId,
                ProjectId = projectId,
                InitiatedByUserId = initiatedByUserId,
                Initiator = initiator,
                Status = ExecutionStatus.Queued,
                StartedAt = DateTime.UtcNow,
                UserRequest = userRequest
            };
            db.WorkflowExecutions.Add(execution);
            await db.SaveChangesAsync(ct);
            return new WorkflowExecutionResponse(
                execution.Id, workflowId, execution.Status.ToString(), execution.StartedAt, null, 0, null, execution.CorrelationId, null,
                new List<StepResultResponse>(), new List<ReviewScoreResponse>(), userRequest);
        }
    }

    private sealed class Rig(CompositionRootHarness root, Recorder recorder) : IDisposable
    {
        public Recorder Recorder { get; } = recorder;
        public IServiceScope Scope { get; } = root.Services.CreateScope();
        public IServiceProvider Services => Scope.ServiceProvider;
        public InferenceApiDbContext Db => Services.GetRequiredService<InferenceApiDbContext>();

        public void Dispose()
        {
            Scope.Dispose();
            root.Dispose();
        }
    }

    private static Rig Build(bool enabled)
    {
        Recorder recorder = new();
        string database = Guid.NewGuid().ToString();
        CompositionRootHarness root = CompositionRootHarness.Build(
            "apps-on-timeline-wiring",
            (services, configuration) =>
            {
                services.AddInferenceApiServices(configuration);
                services.RemoveAll<DbContextOptions<InferenceApiDbContext>>();
                foreach (ServiceDescriptor optionsConfiguration in services.Where(d => d.ServiceType.Name.StartsWith("IDbContextOptionsConfiguration", StringComparison.Ordinal)).ToList())
                    services.Remove(optionsConfiguration);
                services.AddDbContext<InferenceApiDbContext>(options => options.UseInMemoryDatabase(database));
                services.RemoveAll<ITenantContext>();
                services.AddSingleton<ITenantContext>(new TestTenancy.MutableTenant());
                services.RemoveAll<ICurrentUser>();
                services.AddScoped<ICurrentUser, User>();
                services.RemoveAll<IWorkflowExecutionService>();
                services.AddScoped<IWorkflowExecutionService>(sp => new RecordingExecutionService(sp.GetRequiredService<InferenceApiDbContext>(), recorder));
            },
            new Dictionary<string, string?> { ["AppsOnTimeline:Enabled"] = enabled ? "true" : "false" });
        return new Rig(root, recorder);
    }

    private static async Task<(Project Project, WorkflowDefinition Workflow, Guid Timeline)> SeedAsync(InferenceApiDbContext db)
    {
        Project project = new()
        {
            Id = Guid.NewGuid(),
            Name = "p",
            OwnerId = UserId,
            OrganizationId = TestTenancy.OrgOf(UserId),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        Guid timeline = Guid.NewGuid();
        EditTimelineDocument document = new(
            id: timeline, projectId: project.Id, name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "C", 0, 300, new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: Guid.NewGuid()))])],
            markers: []);
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timeline,
            ProjectId = project.Id,
            Name = "Cut",
            Revision = 3,
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options)
        });
        WorkflowDefinition workflow = new()
        {
            Id = Guid.NewGuid(),
            Name = "w",
            ProjectId = project.Id,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Steps =
            [
                new WorkflowStep
                {
                    Id = Guid.NewGuid(), StepOrder = 1, StepType = StepType.VideoAnalyze,
                    VideoAnalyzeConfigJson = "{\"source\":{\"kind\":\"TimelineRange\",\"timelineId\":\"" + timeline + "\",\"timelineInFrame\":0,\"timelineOutFrame\":120}}"
                }
            ]
        };
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(workflow);
        await db.SaveChangesAsync();
        return (project, workflow, timeline);
    }

    private static string CodeOf(IActionResult? result)
    {
        object value = result switch
        {
            ObjectResult o => o.Value!,
            _ => throw new InvalidOperationException($"{result?.GetType().Name} carries no body")
        };
        return JsonSerializer.Serialize(value);
    }

    [Fact]
    public async Task REST_execute_built_by_the_container_pins_the_timeline_range_when_the_switch_is_on()
    {
        using Rig rig = Build(enabled: true);
        (Project project, WorkflowDefinition workflow, Guid timeline) = await SeedAsync(rig.Db);
        WorkflowsController controller = ActivatorUtilities.CreateInstance<WorkflowsController>(rig.Services);

        ActionResult<WorkflowExecutionResponse> result = await controller.Execute(project.Id, workflow.Id, new ExecuteWorkflowRequest(), CancellationToken.None);

        rig.Recorder.Choices.Should().ContainSingle($"the run must start, got {result.Result?.GetType().Name}");
        rig.Recorder.Choices[0]!.Brief!.TimelinePins.Should().ContainSingle().Which.Should().Be(new TimelinePin(1, 0, timeline, 3, 0, 120));
    }

    [Fact]
    public async Task REST_execute_built_by_the_container_refuses_with_the_switch_off()
    {
        using Rig rig = Build(enabled: false);
        (Project project, WorkflowDefinition workflow, _) = await SeedAsync(rig.Db);
        WorkflowsController controller = ActivatorUtilities.CreateInstance<WorkflowsController>(rig.Services);

        ActionResult<WorkflowExecutionResponse> result = await controller.Execute(project.Id, workflow.Id, new ExecuteWorkflowRequest(), CancellationToken.None);

        CodeOf(result.Result).Should().Contain("TIMELINE_SOURCE_DISABLED");
        rig.Recorder.Choices.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "TIMELINE_CHANGED")]
    [InlineData(false, "TIMELINE_SOURCE_DISABLED")]
    public async Task Retry_and_resume_share_the_controllers_gate_which_reads_the_switch(bool enabled, string code)
    {
        using Rig rig = Build(enabled);
        (Project project, WorkflowDefinition workflow, _) = await SeedAsync(rig.Db);
        WorkflowsController controller = ActivatorUtilities.CreateInstance<WorkflowsController>(rig.Services);
        RunStartGate gate = (RunStartGate)typeof(WorkflowsController).GetProperty("RunStartGate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(controller)!;

        RunStartDecision decision = await gate.RefuseAsync(
            project, workflow.Id, null, RunStartPricing.AllOf([.. workflow.Steps]), null, CancellationToken.None,
            run: new RunStartRun(Guid.NewGuid(), null));

        CodeOf(decision.Refusal).Should().Contain(code);
    }

    [Fact]
    public async Task Assistant_controller_execute_built_by_the_container_pins_the_timeline_range()
    {
        using Rig rig = Build(enabled: true);
        (Project project, WorkflowDefinition workflow, Guid timeline) = await SeedAsync(rig.Db);
        WorkflowAssistantController controller = ActivatorUtilities.CreateInstance<WorkflowAssistantController>(rig.Services);

        ActionResult<WorkflowExecutionResponse> result = await controller.Execute(project.Id, workflow.Id, new ExecuteWorkflowRequest(), CancellationToken.None);

        rig.Recorder.Choices.Should().ContainSingle($"the run must start, got {result.Result?.GetType().Name}");
        rig.Recorder.Choices[0]!.Brief!.TimelinePins.Should().ContainSingle().Which.Should().Be(new TimelinePin(1, 0, timeline, 3, 0, 120));
    }

    [Fact]
    public async Task The_public_run_start_built_by_the_container_gets_past_the_switch()
    {
        using Rig rig = Build(enabled: true);
        (Project project, WorkflowDefinition workflow, _) = await SeedAsync(rig.Db);
        rig.Db.EditTimelines.RemoveRange(rig.Db.EditTimelines);
        await rig.Db.SaveChangesAsync();
        PublicRunStartService start = rig.Services.GetRequiredService<PublicRunStartService>();

        RunStartOutcome outcome = await start.StartAsync(project.Id, workflow.Id, new PublicStartRunRequest(UserRequest: "go"), Guid.NewGuid(), null, null, CancellationToken.None);

        CodeOf(outcome.Refusal).Should().Contain("TIMELINE_NOT_FOUND").And.NotContain("TIMELINE_SOURCE_DISABLED");
    }

    [Fact]
    public async Task The_assistant_tool_provider_built_by_the_factory_pins_the_timeline_range()
    {
        using Rig rig = Build(enabled: true);
        (Project project, WorkflowDefinition workflow, Guid timeline) = await SeedAsync(rig.Db);
        IServiceProvider sp = rig.Services;
        AssistantToolProvider provider = AssistantToolProviderFactory.Create(
            sp.GetRequiredService<InferenceApiDbContext>(),
            sp.GetRequiredService<IWorkflowEditDiffService>(),
            sp.GetRequiredService<IWorkflowExecutionService>(),
            sp.GetRequiredService<IAssistantExecutionGuard>(),
            sp.GetRequiredService<ICurrentUser>(),
            sp);

        AIFunction tool = provider.GetTools(new AssistantToolContext(UserId, project.Id)).Single(t => t.Name == "ExecuteWorkflow");
        object? raw = null;
        raw = await tool.InvokeAsync(new AIFunctionArguments { ["workflowId"] = workflow.Id, ["userRequest"] = "go", ["regenerateVideoClips"] = false });

        rig.Recorder.Choices.Should().ContainSingle($"the run must start, got {raw}");
        rig.Recorder.Choices[0]!.Brief!.TimelinePins.Should().ContainSingle().Which.Should().Be(new TimelinePin(1, 0, timeline, 3, 0, 120));
    }
}
