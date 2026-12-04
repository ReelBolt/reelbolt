#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// <see cref="StepResultArtifactsController.GetSourceTimeline"/>: the editor entry opens the timeline that made the
/// film, and only falls back to the censoring step when that timeline cannot be opened.
/// </summary>
public class SourceTimelineResolverTests
{
    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid UserId { get; } = userId;
        public string Email { get; } = "test@example.com";
        public bool IsAuthenticated { get; } = true;
        public bool IsPlatformAdmin { get; } = false;
        public Guid? OrganizationId => TestTenancy.OrgOf(UserId);
        public ReelBolt.Shared.Tenancy.OrganizationRole? OrgRole => ReelBolt.Shared.Tenancy.OrganizationRole.Member;
    }

    private sealed class World : IAsyncDisposable
    {
        public InferenceApiDbContext Db { get; } = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        public Guid UserId { get; } = Guid.NewGuid();
        public Project Project { get; }
        public WorkflowDefinition Definition { get; }
        public WorkflowExecution Execution { get; }

        public World()
        {
            Project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "Proj",
                OwnerId = UserId,
                OrganizationId = TestTenancy.OrgOf(UserId),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Definition = new WorkflowDefinition
            {
                Id = Guid.NewGuid(),
                ProjectId = Project.Id,
                Name = "wf",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Execution = new WorkflowExecution
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = Definition.Id,
                ProjectId = Project.Id
            };
            Db.Projects.Add(Project);
            Db.WorkflowDefinitions.Add(Definition);
            Db.WorkflowExecutions.Add(Execution);
        }

        public async Task<WorkflowStepResult> AddStepResultAsync(StepType type, int order, Guid? editTimelineId)
        {
            WorkflowStep step = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = Definition.Id,
                AgentDefinitionId = Guid.NewGuid(),
                StepOrder = order,
                StepType = type,
                TimelineRenderConfigJson = editTimelineId is { } id
                    ? JsonSerializer.Serialize(new TimelineRenderStepConfig(id))
                    : null
            };
            WorkflowStepResult result = new()
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = Execution.Id,
                WorkflowStepId = step.Id,
                ExecutedAt = DateTime.UtcNow
            };
            Db.WorkflowSteps.Add(step);
            Db.WorkflowStepResults.Add(result);
            await Db.SaveChangesAsync();
            return result;
        }

        public async Task<Guid> AddTimelineAsync(Guid? id = null, bool deleted = false)
        {
            Guid timelineId = id ?? Guid.NewGuid();
            Db.EditTimelines.Add(new EditTimelineEntity
            {
                Id = timelineId,
                ProjectId = Project.Id,
                Name = "Bozze",
                DocumentJson = "{}",
                Revision = 1,
                DeletedAt = deleted ? DateTime.UtcNow : null
            });
            await Db.SaveChangesAsync();
            return timelineId;
        }

        public StepResultArtifactsController Controller()
        {
            Mock<IAmazonS3> s3 = new();
            IConfiguration config = new ConfigurationBuilder()
                .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?> { ["MinIO:BucketName"] = "reelforge" })
                .Build();
            return new StepResultArtifactsController(
                Db, new FakeCurrentUser(UserId), TestTenancy.Access(Db, new FakeCurrentUser(UserId)), s3.Object, config)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    [Fact]
    public async Task TimelineRenderFilm_ResolvesItsEditTimeline()
    {
        await using World world = new();
        Guid timelineId = await world.AddTimelineAsync();
        WorkflowStepResult film = await world.AddStepResultAsync(StepType.TimelineRender, 4, timelineId);

        ActionResult<StepResultSourceTimelineResponse> response =
            await world.Controller().GetSourceTimeline(world.Project.Id, film.Id, CancellationToken.None);

        StepResultSourceTimelineResponse body = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<StepResultSourceTimelineResponse>().Subject;
        body.SourceTimelineId.Should().Be(timelineId);
        body.CensoringStepOrder.Should().BeNull();
        body.PreviousStepResultId.Should().BeNull();
    }

    [Fact]
    public async Task GoneTimeline_ReturnsNullAndTheCensoringStep()
    {
        await using World world = new();
        Guid timelineId = await world.AddTimelineAsync(deleted: true);
        WorkflowStepResult film = await world.AddStepResultAsync(StepType.TimelineRender, 4, timelineId);

        ActionResult<StepResultSourceTimelineResponse> response =
            await world.Controller().GetSourceTimeline(world.Project.Id, film.Id, CancellationToken.None);

        StepResultSourceTimelineResponse body = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<StepResultSourceTimelineResponse>().Subject;
        body.SourceTimelineId.Should().BeNull();
        body.CensoringStepOrder.Should().Be(4);
        body.PreviousStepResultId.Should().BeNull();
    }

    [Fact]
    public async Task CensoringStepWithAnEarlierStep_ReturnsThatStepsResultId()
    {
        await using World world = new();
        WorkflowStepResult before = await world.AddStepResultAsync(StepType.VideoCompile, 3, editTimelineId: null);
        Guid timelineId = await world.AddTimelineAsync(deleted: true);
        WorkflowStepResult film = await world.AddStepResultAsync(StepType.TimelineRender, 4, timelineId);

        ActionResult<StepResultSourceTimelineResponse> response =
            await world.Controller().GetSourceTimeline(world.Project.Id, film.Id, CancellationToken.None);

        StepResultSourceTimelineResponse body = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<StepResultSourceTimelineResponse>().Subject;
        body.SourceTimelineId.Should().BeNull();
        body.CensoringStepOrder.Should().Be(4);
        body.PreviousStepResultId.Should().Be(before.Id);
    }

    [Fact]
    public async Task CensoringStepWithNoEarlierStep_ReturnsNullPrevious()
    {
        await using World world = new();
        Guid timelineId = await world.AddTimelineAsync(deleted: true);
        WorkflowStepResult film = await world.AddStepResultAsync(StepType.TimelineRender, 1, timelineId);

        ActionResult<StepResultSourceTimelineResponse> response =
            await world.Controller().GetSourceTimeline(world.Project.Id, film.Id, CancellationToken.None);

        StepResultSourceTimelineResponse body = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<StepResultSourceTimelineResponse>().Subject;
        body.CensoringStepOrder.Should().Be(1);
        body.PreviousStepResultId.Should().BeNull();
    }

    [Fact]
    public async Task CompileFilm_ReturnsNullWithNoStep()
    {
        await using World world = new();
        WorkflowStepResult film = await world.AddStepResultAsync(StepType.VideoCompile, 5, editTimelineId: null);

        ActionResult<StepResultSourceTimelineResponse> response =
            await world.Controller().GetSourceTimeline(world.Project.Id, film.Id, CancellationToken.None);

        StepResultSourceTimelineResponse body = response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<StepResultSourceTimelineResponse>().Subject;
        body.SourceTimelineId.Should().BeNull();
        body.CensoringStepOrder.Should().BeNull();
        body.PreviousStepResultId.Should().BeNull();
    }
}
