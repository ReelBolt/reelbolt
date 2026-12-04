#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class RunEditorCopyControllerTests
{
    private sealed class Fixture
    {
        public required InferenceApiDbContext Db { get; init; }
        public required Project Project { get; init; }
        public required WorkflowExecution Execution { get; init; }
        public required WorkflowStepResult Step { get; init; }
        public required Mock<IRunTimelineStore> Store { get; init; }
    }

    private static async Task<Fixture> ArrangeAsync(Func<Guid, EditTimeline>? document = null, DateTime? quarantineMarker = null)
    {
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid owner = Guid.NewGuid();
        Project project = new()
        {
            Id = Guid.NewGuid(),
            Name = "P",
            OwnerId = owner,
            OrganizationId = TestTenancy.OrgOf(owner),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            ContentQuarantinedAt = quarantineMarker
        };
        WorkflowDefinition def = new() { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "wf", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        WorkflowExecution exec = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = def.Id,
            ProjectId = project.Id,
            FirstStartedAt = DateTime.UtcNow.AddHours(-1)
        };
        WorkflowStep step = new() { Id = Guid.NewGuid(), WorkflowDefinitionId = def.Id, AgentDefinitionId = Guid.NewGuid(), StepOrder = 1, StepType = StepType.Agent };
        WorkflowStepResult result = new()
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = exec.Id,
            WorkflowStepId = step.Id,
            OutputStorageKey = $"projects/{project.Id}/outputFiles/out.mp4",
            ExecutedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        };
        db.Projects.Add(project);
        db.WorkflowDefinitions.Add(def);
        db.WorkflowExecutions.Add(exec);
        db.WorkflowSteps.Add(step);
        db.WorkflowStepResults.Add(result);
        await db.SaveChangesAsync();

        EditTimeline doc = (document ?? Blank)(project.Id);
        Mock<IRunTimelineStore> store = new();
        store.Setup(s => s.GetHeadAsync(exec.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunTimelineHead(exec.Id, project.Id, 3, 1, JsonSerializer.Serialize(doc, EditTimelineJson.Options)));
        return new Fixture { Db = db, Project = project, Execution = exec, Step = result, Store = store };
    }

    private static EditTimeline Blank(Guid projectId) => new(
        1, Guid.NewGuid(), projectId, "Run",
        new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), default, 0),
        [], []);

    private static EditTimeline WithClip(Guid projectId, Guid fileId) => Blank(projectId) with
    {
        Tracks =
        [
            new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 1, false, true, false, false, null,
                [new MediaClip(Guid.NewGuid(), "Clip", 0, 30, new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: fileId))])
        ]
    };

    private static RunEditorCopyController Controller(Fixture f, bool flag = true, Guid? user = null, bool withStore = true)
    {
        Guid userId = user ?? f.Project.OwnerId;
        Mock<ICurrentUser> cu = new();
        cu.SetupGet(u => u.UserId).Returns(userId);
        cu.SetupGet(u => u.IsAuthenticated).Returns(true);
        cu.SetupGet(u => u.OrganizationId).Returns(TestTenancy.OrgOf(userId));
        cu.SetupGet(u => u.OrgRole).Returns(ReelBolt.Shared.Tenancy.OrganizationRole.Member);
        Mock<IOptionsMonitor<OpenRunInEditorOptions>> options = new();
        options.SetupGet(o => o.CurrentValue).Returns(new OpenRunInEditorOptions { OpenRunInEditor = flag });
        return new RunEditorCopyController(f.Db, cu.Object, TestTenancy.Access(f.Db, cu.Object), options.Object, withStore ? f.Store.Object : null);
    }

    [Fact]
    public async Task Open_CopiesTheFinalDocumentIntoANewTimelineSeededFromTheRun()
    {
        Fixture f = await ArrangeAsync();
        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        ObjectResult created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(201);
        EditTimelineResponse body = created.Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.SeedStepResultId.Should().Be(f.Step.Id);
        body.Name.Should().Be("Mine");
        body.SourceVersion.Should().Be("latest");
        body.SourceRevision.Should().Be(3);
        (await f.Db.EditTimelines.CountAsync()).Should().Be(1);
        (await f.Db.EditTimelineSnapshots.CountAsync()).Should().Be(1);
    }

    private static async Task AddRenderResultAsync(Fixture f, int revision, bool forThisRun = true)
    {
        WorkflowStep renderStep = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = f.Execution.WorkflowDefinitionId,
            AgentDefinitionId = Guid.NewGuid(),
            StepOrder = 2,
            StepType = StepType.TimelineRender
        };
        f.Db.WorkflowSteps.Add(renderStep);
        f.Db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = f.Execution.Id,
            WorkflowStepId = renderStep.Id,
            OutputJson = $"{{\"timelineId\":\"{(forThisRun ? f.Execution.Id : Guid.NewGuid())}\",\"revision\":{revision}}}",
            Status = StepStatus.Completed,
            ExecutedAt = DateTime.UtcNow,
            CompletedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();
    }

    [Fact]
    public async Task Open_RenderPinnedTheRevision_CopiesThatRevisionAndSaysSo()
    {
        Fixture f = await ArrangeAsync();
        await AddRenderResultAsync(f, revision: 2);
        EditTimeline rendered = Blank(f.Project.Id) with { Name = "Rendered" };
        f.Store.Setup(s => s.GetSnapshotAsync(f.Execution.Id, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunTimelineHead(f.Execution.Id, f.Project.Id, 2, 1, JsonSerializer.Serialize(rendered, EditTimelineJson.Options)));

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        EditTimelineResponse body = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.SourceVersion.Should().Be("rendered");
        body.SourceRevision.Should().Be(2);
    }

    [Fact]
    public async Task Open_RenderPinnedARevisionWithNoSnapshot_FallsBackToLatest()
    {
        Fixture f = await ArrangeAsync();
        await AddRenderResultAsync(f, revision: 9);

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        EditTimelineResponse body = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.SourceVersion.Should().Be("latest");
        body.SourceRevision.Should().Be(3);
    }

    [Fact]
    public async Task Open_RenderForAnotherTimeline_IsNotUsedAsThePin()
    {
        Fixture f = await ArrangeAsync();
        await AddRenderResultAsync(f, revision: 2, forThisRun: false);

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>().Which.SourceVersion.Should().Be("latest");
    }

    [Fact]
    public async Task Open_RunUnderTheOutputHold_IsRefused()
    {
        Fixture f = await ArrangeAsync();
        f.Project.CsamOutputHoldAt = DateTime.UtcNow;
        await f.Db.SaveChangesAsync();

        ObjectResult refused = (await Controller(f).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None)).Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(404);
        (await f.Db.EditTimelines.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Open_NameAlreadyTaken_AppendsANumber()
    {
        Fixture f = await ArrangeAsync();
        f.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = Guid.NewGuid(),
            ProjectId = f.Project.Id,
            Name = "Mine",
            DocumentJson = "{}",
            Revision = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        EditTimelineResponse body = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.Name.Should().Be("Mine (2)");
        (await f.Db.EditTimelines.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Open_NameDiffersOnlyInCaseFromAnExistingTimeline_GetsANumber()
    {
        Fixture f = await ArrangeAsync();
        f.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = Guid.NewGuid(),
            ProjectId = f.Project.Id,
            Name = "film",
            DocumentJson = "{}",
            Revision = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Film"), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>()
            .Which.Name.Should().Be("Film (2)");
    }

    [Fact]
    public async Task Open_NameAndNumberBothTaken_AppendsTheNextNumber()
    {
        Fixture f = await ArrangeAsync();
        foreach (string name in new[] { "Mine", "Mine (2)" })
        {
            f.Db.EditTimelines.Add(new EditTimelineEntity
            {
                Id = Guid.NewGuid(),
                ProjectId = f.Project.Id,
                Name = name,
                DocumentJson = "{}",
                Revision = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, new OpenRunInEditorRequest("Mine"), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<EditTimelineResponse>()
            .Which.Name.Should().Be("Mine (3)");
    }

    [Fact]
    public async Task Open_ExistingTimelineOfAnotherName_IsLeftUntouched()
    {
        Fixture f = await ArrangeAsync();
        Guid existingId = Guid.NewGuid();
        f.Db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = existingId,
            ProjectId = f.Project.Id,
            Name = "Existing",
            DocumentJson = "{}",
            Revision = 4,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
        EditTimelineEntity existing = await f.Db.EditTimelines.SingleAsync(t => t.Id == existingId);
        existing.Name.Should().Be("Existing");
        existing.Revision.Should().Be(4);
        (await f.Db.EditTimelines.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Open_FlagOff_Is404AndWritesNothing()
    {
        Fixture f = await ArrangeAsync();
        RunEditorCopyController c = Controller(f, flag: false);
        (await c.Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
        (await c.Available(f.Project.Id, f.Execution.Id, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
        (await f.Db.EditTimelines.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Open_AnotherTenant_Is404()
    {
        Fixture f = await ArrangeAsync();
        ActionResult<EditTimelineResponse> result = await Controller(f, user: Guid.NewGuid()).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None);
        result.Result.Should().BeOfType<NotFoundResult>();
        (await f.Db.EditTimelines.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Open_RunFromAnotherProject_Is404()
    {
        Fixture f = await ArrangeAsync();
        Fixture other = await ArrangeAsync();
        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, other.Execution.Id, null, CancellationToken.None);
        result.Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Open_RunStartedBeforeTheQuarantineMarker_IsRefused()
    {
        Fixture f = await ArrangeAsync(quarantineMarker: DateTime.UtcNow);
        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None);
        ObjectResult refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(409);
        (await f.Db.EditTimelines.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Open_AssetOutsideTheProjectPrefix_IsRefused()
    {
        Guid fileId = Guid.NewGuid();
        Fixture f = await ArrangeAsync(pid => WithClip(pid, fileId));
        f.Db.ProjectFiles.Add(new ProjectFile
        {
            Id = fileId,
            ProjectId = f.Project.Id,
            OriginalFileName = "a.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{Guid.NewGuid()}/userFiles/a.mp4",
            UploadedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None);
        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(422);
        (await f.Db.EditTimelines.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Open_AssetUnderTheProjectPrefix_IsCopied()
    {
        Guid fileId = Guid.NewGuid();
        Fixture f = await ArrangeAsync(pid => WithClip(pid, fileId));
        f.Db.ProjectFiles.Add(new ProjectFile
        {
            Id = fileId,
            ProjectId = f.Project.Id,
            OriginalFileName = "a.mp4",
            MimeType = "video/mp4",
            StorageKey = $"projects/{f.Project.Id}/userFiles/a.mp4",
            UploadedAt = DateTime.UtcNow
        });
        await f.Db.SaveChangesAsync();

        ActionResult<EditTimelineResponse> result = await Controller(f).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None);
        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(201);
    }

    [Fact]
    public async Task Open_WithoutARunTimelineStore_Is404()
    {
        Fixture f = await ArrangeAsync();
        (await Controller(f, withStore: false).Open(f.Project.Id, f.Execution.Id, null, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
    }
}
