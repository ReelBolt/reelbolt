using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using MassTransit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>T-007: the public v1 timeline lifecycle an rbk_ key runs, on the same server methods as the editor.</summary>
public sealed class PublicEditTimelinesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public FakeUser User { get; }
        public FakeKeyContext Key { get; }
        public ProjectAccessService Access { get; }
        public Project Project { get; }
        public EditTimelineEntity Timeline { get; }
        public Mock<IFileStorageService> Storage { get; } = new();
        public Mock<IPublishEndpoint> Publish { get; } = new();
        public WorkflowExecutionService Executions { get; }
        public Mock<IOutputLinkService> Links { get; } = new();
        public DefaultHttpContext Http { get; } = new();

        public Rig(Guid[]? keyProjects = null, int revision = 1, string? seedWarning = null)
        {
            User = new FakeUser(OrgId, OrganizationRole.Member, UserId);
            Key = new FakeKeyContext(Guid.NewGuid(), keyProjects);
            Access = new ProjectAccessService(Db, User, Key);
            Executions = new WorkflowExecutionService(Db, Publish.Object, NullLogger<WorkflowExecutionService>.Instance);
            Publish.Setup(p => p.Publish(It.IsAny<WorkflowExecutionRequested>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            Db.AgentDefinitions.Add(new AgentDefinition
            {
                Id = Guid.NewGuid(),
                Name = "VideoTransform",
                AgentType = AgentType.VideoTransform,
                IsBuiltIn = true
            });

            Project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = UserId,
                OrganizationId = OrgId,
                Status = ProjectStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Guid timelineId = Guid.NewGuid();
            Timeline = new EditTimelineEntity
            {
                Id = timelineId,
                ProjectId = Project.Id,
                Name = "Seeded",
                DocumentJson = JsonSerializer.Serialize(
                    Blank(Project.Id, timelineId, "Seeded") with
                    {
                        Seed = seedWarning is null ? null : new EditTimelineSeed(Guid.NewGuid(), 1, seedWarning)
                    },
                    EditTimelineJson.Options),
                Revision = revision,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(Project);
            Db.EditTimelines.Add(Timeline);
            Db.SaveChanges();
        }

        public PublicEditTimelinesController Controller(
            TimeProvider? clock = null, PublishModeration? moderation = null)
        {
            return new PublicEditTimelinesController(
                Db, User, Access, Storage.Object, Executions, Links.Object,
                new ConfigurationBuilder().Build(),
                Options.Create(new EditingRetentionOptions()),
                Options.Create(new TimelinePreviewOptions()),
                publishModeration: moderation,
                clock: clock,
                keyContext: Key)
            {
                ControllerContext = new ControllerContext { HttpContext = Http }
            };
        }

        public WorkflowExecution AddRenderAsync(string outputKey, ExecutionStatus status = ExecutionStatus.Passed)
        {
            WorkflowDefinition workflow = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = Project.Id,
                Name = "Render",
                Kind = WorkflowDefinitionKind.TimelineRender,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            WorkflowStep step = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflow.Id,
                StepOrder = 1,
                StepType = StepType.TimelineRender,
                AgentDefinitionId = Db.AgentDefinitions.Select(a => a.Id).First(),
                TimelineRenderConfigJson = JsonSerializer.Serialize(
                    new TimelineRenderStepConfig(Timeline.Id, OutputFileName: "out.mp4"),
                    EditTimelinesController.RenderConfigJsonOptions)
            };
            WorkflowExecution execution = new()
            {
                Id = Guid.NewGuid(),
                WorkflowDefinitionId = workflow.Id,
                ProjectId = Project.Id,
                Status = status,
                QueuedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
                CompletedAt = status == ExecutionStatus.Passed ? DateTime.UtcNow : null
            };
            WorkflowStepResult result = new()
            {
                Id = Guid.NewGuid(),
                WorkflowExecutionId = execution.Id,
                WorkflowStepId = step.Id,
                Status = StepStatus.Completed,
                OutputStorageKey = outputKey,
                OutputJson = "{}",
                ExecutedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow
            };
            Db.WorkflowDefinitions.Add(workflow);
            Db.WorkflowSteps.Add(step);
            Db.WorkflowExecutions.Add(execution);
            Db.WorkflowStepResults.Add(result);
            Db.SaveChanges();
            return execution;
        }
    }

    private static EditTimeline Blank(Guid projectId, Guid timelineId, string name) => new(
        id: timelineId,
        projectId: projectId,
        name: name,
        settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        tracks:
        [
            new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, []),
            new Track(EditTimelineSeeder.TrackId("A1"), TrackKind.Audio, "Audio", null, 100, false, true, false, false, null, [])
        ],
        markers: []);

    private static int Status(ActionResult r) => r switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => 200
    };

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, Json);

    private static ClaimsPrincipal Key(params string[] scopes) => new(new ClaimsIdentity(
    [
        new Claim("sub", "u"),
        new Claim(AuthClaims.ApiKeyId, Guid.NewGuid().ToString()),
        new Claim(AuthClaims.Scope, string.Join(' ', scopes))
    ], "ApiKey"));

    [Theory]
    [InlineData(nameof(PublicEditTimelinesController.Create), "timelines.write")]
    [InlineData(nameof(PublicEditTimelinesController.Get), "timelines.read")]
    [InlineData(nameof(PublicEditTimelinesController.Patch), "timelines.write")]
    [InlineData(nameof(PublicEditTimelinesController.Render), "timelines.write")]
    [InlineData(nameof(PublicEditTimelinesController.GetRender), "timelines.read")]
    [InlineData(nameof(PublicEditTimelinesController.GetRenderOutputLink), "timelines.read")]
    public void Each_action_requires_exactly_the_planned_scope(string action, string scope)
    {
        MethodInfo method = typeof(PublicEditTimelinesController).GetMethod(action)!;
        object[] metadata = [.. method.GetCustomAttributes(true)];

        ApiScopes.IsKnown(scope).Should().BeTrue();
        PublicApiScopeCheck.Evaluate(Key(scope), metadata).Verdict.Should().Be(PublicApiScopeVerdict.Allowed);
        string[] others = ApiScopes.All.Except([scope]).ToArray();
        PublicApiScopeCheck.Evaluate(Key(others), metadata).Verdict.Should().Be(PublicApiScopeVerdict.Insufficient);
    }

    [Fact]
    public void The_controller_goes_through_the_shared_public_gate()
    {
        typeof(PublicApiControllerBase).IsAssignableFrom(typeof(PublicEditTimelinesController)).Should().BeTrue();
        typeof(PublicApiControllerBase).GetCustomAttributes(typeof(ServiceFilterAttribute), true)
            .Cast<ServiceFilterAttribute>().Select(a => a.ServiceType)
            .Should().Contain(typeof(PublicApiGuardFilter));
    }

    [Fact]
    public void Create_and_render_are_idempotent()
    {
        typeof(PublicEditTimelinesController).GetMethod(nameof(PublicEditTimelinesController.Create))!
            .GetCustomAttributes(typeof(IdempotentAttribute), true).Should().NotBeEmpty();
        typeof(PublicEditTimelinesController).GetMethod(nameof(PublicEditTimelinesController.Render))!
            .GetCustomAttributes(typeof(IdempotentAttribute), true).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Create_blank_returns_201_with_two_empty_tracks_and_revision_1()
    {
        Rig rig = new();

        ActionResult created = await rig.Controller()
            .Create(rig.Project.Id, new PublicCreateTimelineRequest("Agent film", null), CancellationToken.None);

        Status(created).Should().Be(201);
        EditTimelineResponse body = ((ObjectResult)created).Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.Revision.Should().Be(1);
        body.Document.Tracks.Should().HaveCount(2).And.OnlyContain(t => t.Items.Count == 0);
        (await rig.Db.EditTimelines.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Create_from_a_run_seeds_the_document_and_never_names_a_storage_key()
    {
        Rig rig = new();
        ProjectFile file = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            OriginalFileName = "shoot.mp4",
            StorageKey = $"projects/{rig.Project.Id}/userFiles/shoot.mp4",
            MimeType = "video/mp4",
            SizeBytes = 10,
            UploadedAt = DateTime.UtcNow
        };
        rig.Db.ProjectFiles.Add(file);
        WorkflowDefinition workflow = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            Name = "wf",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        WorkflowExecution execution = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflow.Id,
            ProjectId = rig.Project.Id
        };
        WorkflowStep step = new()
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = workflow.Id,
            StepOrder = 1,
            StepType = StepType.Agent,
            AgentDefinitionId = rig.Db.AgentDefinitions.Select(a => a.Id).First()
        };
        string manifestKey = $"projects/{rig.Project.Id}/outputFiles/manifest.json";
        WorkflowStepResult seed = new()
        {
            Id = Guid.NewGuid(),
            WorkflowExecutionId = execution.Id,
            WorkflowStepId = step.Id,
            TimelineStorageKey = manifestKey,
            ExecutedAt = DateTime.UtcNow
        };
        rig.Db.WorkflowDefinitions.Add(workflow);
        rig.Db.WorkflowExecutions.Add(execution);
        rig.Db.WorkflowSteps.Add(step);
        rig.Db.WorkflowStepResults.Add(seed);
        await rig.Db.SaveChangesAsync();

        TimelineManifest manifest = new(
            Version: 1,
            ProjectId: rig.Project.Id,
            ExecutionId: execution.Id,
            OutputVideo: new TimelineOutputVideo(1920, 1080, 30, 8, "renders/out.mp4"),
            Sources: [new TimelineSource(0, file.StorageKey, 10, 1920, 1080, 30, ProjectFileId: file.Id)],
            Tracks:
            [
                new TimelineTrack("track-video", "video", "Video", 0,
                [
                    new TimelineItem(Id: "cut-1", TimelineStartSec: 0, TimelineEndSec: 4, SourceIndex: 0,
                        SourceStartSec: 0, SourceEndSec: 4, Label: "Cut one")
                ])
            ]);
        rig.Storage.Setup(s => s.DownloadAsync(rig.Project.Id, manifestKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, Json))));

        ActionResult created = await rig.Controller()
            .Create(rig.Project.Id, new PublicCreateTimelineRequest("From run", seed.Id), CancellationToken.None);

        Status(created).Should().Be(201);
        EditTimelineResponse body = ((ObjectResult)created).Value.Should().BeOfType<EditTimelineResponse>().Subject;
        body.SeedStepResultId.Should().Be(seed.Id);
        body.Document.Tracks.Should().ContainSingle(t => t.Id == EditTimelineSeeder.TrackId("V1"));
        string wire = JsonSerializer.Serialize(body, Json);
        wire.Should().NotContain(file.StorageKey).And.NotContain("userFiles").And.NotContain("outputFiles");
    }

    [Fact]
    public async Task A_project_outside_the_keys_list_is_not_found_on_create_read_edit_and_render()
    {
        Rig rig = new(keyProjects: [Guid.NewGuid()]);

        ActionResult created = await rig.Controller()
            .Create(rig.Project.Id, new PublicCreateTimelineRequest("x", null), CancellationToken.None);
        ActionResult read = await rig.Controller().Get(rig.Project.Id, rig.Timeline.Id, CancellationToken.None);
        ActionResult patched = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, Blank(rig.Project.Id, rig.Timeline.Id, "x")),
            CancellationToken.None);
        ActionResult rendered = await rig.Controller().Render(
            rig.Project.Id, rig.Timeline.Id, new RenderEditTimelineRequest(), CancellationToken.None);

        foreach (ActionResult refused in new[] { created, read, patched, rendered })
            Status(refused).Should().Be(404);
    }

    [Fact]
    public async Task Get_returns_the_document_and_another_projects_timeline_is_not_found()
    {
        Rig rig = new();
        Project other = new()
        {
            Id = Guid.NewGuid(),
            Name = "Other",
            OwnerId = rig.UserId,
            OrganizationId = rig.OrgId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        rig.Db.Projects.Add(other);
        await rig.Db.SaveChangesAsync();

        ActionResult ok = await rig.Controller().Get(rig.Project.Id, rig.Timeline.Id, CancellationToken.None);
        ActionResult foreign = await rig.Controller().Get(other.Id, rig.Timeline.Id, CancellationToken.None);

        Status(ok).Should().Be(200);
        Body(ok).GetProperty("revision").GetInt32().Should().Be(1);
        Status(foreign).Should().Be(404);
    }

    [Fact]
    public async Task Patch_advances_the_revision_and_a_stale_base_is_409_with_the_current_revision()
    {
        Rig rig = new();
        EditTimeline document = Blank(rig.Project.Id, rig.Timeline.Id, "Edited");

        ActionResult ok = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, document), CancellationToken.None);
        ActionResult stale = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, document), CancellationToken.None);

        Status(ok).Should().Be(200);
        Body(ok).GetProperty("revision").GetInt32().Should().Be(2);
        Status(stale).Should().Be(409);
        Body(stale).GetProperty("error").GetProperty("currentRevision").GetInt32().Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NoTimeline")]
    [InlineData("TimelineGone")]
    public async Task Patch_cannot_clear_or_forge_the_server_owned_seed_warning(string? clientWarning)
    {
        Rig rig = new(seedWarning: "NotAvailable");
        EditTimeline submission = Blank(rig.Project.Id, rig.Timeline.Id, "Edited") with
        {
            Seed = new EditTimelineSeed(Guid.NewGuid(), 9, clientWarning)
        };

        ActionResult patched = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, submission), CancellationToken.None);

        Status(patched).Should().Be(200);
        EditTimeline stored = JsonSerializer.Deserialize<EditTimeline>(
            (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.Timeline.Id)).DocumentJson,
            EditTimelineJson.Options)!;
        stored.Seed!.Warning.Should().Be("NotAvailable");
    }

    [Fact]
    public async Task Patch_cannot_add_a_seed_warning_the_timeline_did_not_have()
    {
        Rig rig = new();
        EditTimeline submission = Blank(rig.Project.Id, rig.Timeline.Id, "Edited") with
        {
            Seed = new EditTimelineSeed(Guid.NewGuid(), 9, "TimelineGone")
        };

        await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, submission), CancellationToken.None);

        EditTimeline stored = JsonSerializer.Deserialize<EditTimeline>(
            (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.Timeline.Id)).DocumentJson,
            EditTimelineJson.Options)!;
        stored.Seed.Should().BeNull();
    }

    [Fact]
    public async Task Patch_omitting_the_seed_keeps_the_stored_seed_warning()
    {
        Rig rig = new(seedWarning: "NotAvailable");

        await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, Blank(rig.Project.Id, rig.Timeline.Id, "Edited")), CancellationToken.None);

        EditTimeline stored = JsonSerializer.Deserialize<EditTimeline>(
            (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.Timeline.Id)).DocumentJson,
            EditTimelineJson.Options)!;
        stored.Seed!.Warning.Should().Be("NotAvailable");
    }

    [Fact]
    public async Task Patch_refuses_a_document_the_validator_rejects_without_writing()
    {
        Rig rig = new();
        EditTimeline wrongHeader = Blank(rig.Project.Id, Guid.NewGuid(), "Wrong header");

        ActionResult refused = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, null, wrongHeader), CancellationToken.None);

        Status(refused).Should().Be(400);
        Body(refused).GetProperty("error").GetProperty("violations").EnumerateArray()
            .Select(v => v.GetProperty("path").GetString()).Should().Contain("id");
        (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.Timeline.Id))
            .Revision.Should().Be(1);
    }

    [Fact]
    public async Task Render_starts_the_shared_queue_and_attributes_the_execution_to_the_key()
    {
        Rig rig = new();

        ActionResult accepted = await rig.Controller()
            .Render(rig.Project.Id, rig.Timeline.Id, new RenderEditTimelineRequest(), CancellationToken.None);

        Status(accepted).Should().Be(202);
        RenderEditTimelineResponse body = ((ObjectResult)accepted).Value.Should().BeOfType<RenderEditTimelineResponse>().Subject;
        body.TimelineId.Should().Be(rig.Timeline.Id);
        JsonSerializer.Serialize(body, Json).Should().NotContain("outputFiles").And.NotContain("projects/");

        WorkflowExecution row = await rig.Db.WorkflowExecutions.AsNoTracking()
            .SingleAsync(e => e.WorkflowDefinitionId == body.WorkflowId);
        row.ApiKeyId.Should().Be(rig.Key.KeyId);
        row.Initiator.Should().Be(ExecutionInitiator.Api);
    }

    [Fact]
    public async Task Render_poll_and_output_link_read_the_shared_render_list_without_a_storage_key()
    {
        Rig rig = new();
        string key = $"projects/{rig.Project.Id}/outputFiles/render.mp4";
        WorkflowExecution execution = rig.AddRenderAsync(key);
        rig.Links.Setup(l => l.Create(It.IsAny<OutputLinkTarget>(), rig.UserId, null))
            .Returns(new OutputLink("https://files.example/output", DateTimeOffset.UtcNow.AddMinutes(5)));

        ActionResult polled = await rig.Controller()
            .GetRender(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);
        ActionResult link = await rig.Controller()
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(polled).Should().Be(200);
        JsonElement poll = Body(polled);
        poll.GetProperty("hasOutput").GetBoolean().Should().BeTrue();
        poll.GetProperty("stepResultId").GetGuid().Should().NotBeEmpty();
        JsonSerializer.Serialize(poll, Json).Should().NotContain(key).And.NotContain("outputFiles");

        Status(link).Should().Be(200);
        JsonElement minted = Body(link);
        minted.GetProperty("url").GetString().Should().Be("https://files.example/output");
        JsonSerializer.Serialize(minted, Json).Should().NotContain(key).And.NotContain("outputFiles");
    }

    [Fact]
    public async Task Render_poll_is_not_found_for_an_unknown_execution_or_another_projects_timeline()
    {
        Rig rig = new();
        string key = $"projects/{rig.Project.Id}/outputFiles/render.mp4";
        WorkflowExecution execution = rig.AddRenderAsync(key);
        Project other = new()
        {
            Id = Guid.NewGuid(),
            Name = "Other",
            OwnerId = rig.UserId,
            OrganizationId = rig.OrgId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        rig.Db.Projects.Add(other);
        await rig.Db.SaveChangesAsync();

        ActionResult unknown = await rig.Controller()
            .GetRender(rig.Project.Id, rig.Timeline.Id, Guid.NewGuid(), CancellationToken.None);
        ActionResult foreign = await rig.Controller()
            .GetRender(other.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(unknown).Should().Be(404);
        Status(foreign).Should().Be(404);
    }

    [Fact]
    public async Task A_started_render_marks_the_idempotent_write_committed()
    {
        Rig rig = new();

        ActionResult accepted = await rig.Controller()
            .Render(rig.Project.Id, rig.Timeline.Id, new RenderEditTimelineRequest(), CancellationToken.None);

        Status(accepted).Should().Be(202);
        rig.Http.Items[PublicIdempotency.CommittedItem].Should().Be(true,
            "the render's workflow and execution committed, so a later 5xx must not abandon the idempotency key");
    }

    [Theory]
    [InlineData(nameof(PublicEditTimelinesController.Create), "timelines.write", "POST")]
    [InlineData(nameof(PublicEditTimelinesController.Get), "timelines.read", "GET")]
    [InlineData(nameof(PublicEditTimelinesController.Patch), "timelines.write", "PATCH")]
    [InlineData(nameof(PublicEditTimelinesController.Render), "timelines.write", "POST")]
    [InlineData(nameof(PublicEditTimelinesController.GetRender), "timelines.read", "GET")]
    [InlineData(nameof(PublicEditTimelinesController.GetRenderOutputLink), "timelines.read", "POST")]
    public async Task Every_route_is_refused_429_by_the_shared_per_key_limit(string action, string scope, string method)
    {
        MethodInfo methodInfo = typeof(PublicEditTimelinesController).GetMethod(action)!;
        DefaultHttpContext http = new() { User = Key(scope) };
        http.Request.Method = method;
        http.Request.Path = "/api/public/v1/projects/x/timelines";
        http.Response.Body = new MemoryStream();

        PublicApiOptions options = new() { Enabled = true };
        ApiKeyRateLimiter limiter = new(new RefusingStore(),
            new Monitor<PublicApiOptions>(options), NullLogger<ApiKeyRateLimiter>.Instance);
        PublicApiGuardFilter filter = new(new Monitor<PublicApiOptions>(options),
            new GuardKeyContext(Guid.NewGuid(), Guid.NewGuid()), limiter, new NoopAudit());

        ControllerActionDescriptor descriptor = new()
        {
            MethodInfo = methodInfo,
            ControllerTypeInfo = typeof(PublicEditTimelinesController).GetTypeInfo()
        };
        ResourceExecutingContext context = new(
            new ActionContext(http, new RouteData(), descriptor), [], []);

        await filter.OnResourceExecutionAsync(context,
            () => Task.FromResult(new ResourceExecutedContext(context, [])));

        http.Response.StatusCode.Should().Be(429);
        http.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrEmpty();
        http.Response.Headers["RateLimit-Reset"].ToString().Should().NotBeNullOrEmpty();
        http.Response.Body.Position = 0;
        JsonNode error = JsonNode.Parse(await new StreamReader(http.Response.Body).ReadToEndAsync())!["error"]!;
        error["code"]!.GetValue<string>().Should().Be("rate_limited");
        error["resetsAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task The_output_link_refuses_an_output_held_by_the_project_marker()
    {
        Rig rig = new();
        WorkflowExecution execution = rig.AddRenderAsync($"projects/{rig.Project.Id}/outputFiles/render.mp4");
        rig.Db.WorkflowStepResults.Single(r => r.WorkflowExecutionId == execution.Id).ExecutedAt = DateTime.UtcNow.AddHours(-1);
        rig.Project.CsamOutputHoldAt = DateTime.UtcNow;
        await rig.Db.SaveChangesAsync();

        ActionResult link = await rig.Controller()
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(404);
    }

    [Fact]
    public async Task The_output_link_refuses_a_key_that_is_not_an_addressable_project_output()
    {
        Rig rig = new();
        WorkflowExecution execution = rig.AddRenderAsync("somewhere/else/render.mp4");

        ActionResult link = await rig.Controller()
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(403);
        rig.Links.Verify(l => l.Create(It.IsAny<OutputLinkTarget>(), It.IsAny<Guid>(), It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task The_output_link_refuses_an_output_whose_publish_verdict_is_not_yet_known()
    {
        Rig rig = new();
        WorkflowExecution execution = rig.AddRenderAsync($"projects/{rig.Project.Id}/outputFiles/render.mp4");
        rig.Storage
            .Setup(s => s.GetMetadataAsync(rig.Project.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoredObjectMetadata?)null);
        PublishModeration moderation = new(
            Mock.Of<IContentModerationGate>(), rig.Storage.Object, Mock.Of<IModerationMediaSampler>(),
            Mock.Of<IInferenceProviderResolver>(), Mock.Of<ITranscriptionClientFactory>(), rig.Db,
            Options.Create(new ContentModerationOptions { Enabled = true }),
            NullLogger<PublishModeration>.Instance);

        ActionResult link = await rig.Controller(moderation: moderation)
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(409);
        Body(link).GetProperty("error").GetProperty("code").GetString().Should().Be("CONTENT_MODERATION_UNAVAILABLE");
        rig.Links.Verify(l => l.Create(It.IsAny<OutputLinkTarget>(), It.IsAny<Guid>(), It.IsAny<TimeSpan?>()), Times.Never);
    }

    private static PublishModeration Moderation(Rig rig) => new(
        Mock.Of<IContentModerationGate>(), rig.Storage.Object, Mock.Of<IModerationMediaSampler>(),
        Mock.Of<IInferenceProviderResolver>(), Mock.Of<ITranscriptionClientFactory>(), rig.Db,
        Options.Create(new ContentModerationOptions { Enabled = true }),
        NullLogger<PublishModeration>.Instance);

    private static void Versioned(Rig rig) =>
        rig.Storage.Setup(s => s.GetMetadataAsync(rig.Project.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredObjectMetadata(1000, "video/mp4", "\"e1\""));

    private static void Verdict(Rig rig, string storageKey, string state, string? reason = null) =>
        rig.Db.OutputModerationVerdicts.Add(new ReelBolt.Inference.Api.Services.Moderation.OutputModerationVerdict
        {
            Id = Guid.NewGuid(),
            OrganizationId = rig.OrgId,
            ProjectId = rig.Project.Id,
            StorageKey = storageKey,
            SourceVersion = "e1:1000",
            State = state,
            ModelSnapshot = "m",
            ReasonMessage = reason
        });

    [Fact]
    public async Task The_output_link_answers_202_while_the_output_is_still_being_checked()
    {
        Rig rig = new();
        string key = $"projects/{rig.Project.Id}/outputFiles/render.mp4";
        WorkflowExecution execution = rig.AddRenderAsync(key);
        Versioned(rig);

        ActionResult link = await rig.Controller(moderation: Moderation(rig))
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(202);
        Body(link).GetProperty("error").GetProperty("code").GetString().Should().Be("CONTENT_MODERATION_PENDING");
        rig.Http.Response.Headers.RetryAfter.ToString().Should().NotBeNullOrEmpty();
        rig.Links.Verify(l => l.Create(It.IsAny<OutputLinkTarget>(), It.IsAny<Guid>(), It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task The_output_link_refuses_an_output_the_publish_verdict_blocked_with_422()
    {
        Rig rig = new();
        string key = $"projects/{rig.Project.Id}/outputFiles/render.mp4";
        WorkflowExecution execution = rig.AddRenderAsync(key);
        Versioned(rig);
        Verdict(rig, key, nameof(ModerationAction.Block), "This output may violate the content policy.");
        await rig.Db.SaveChangesAsync();

        ActionResult link = await rig.Controller(moderation: Moderation(rig))
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(422);
        Body(link).GetProperty("error").GetProperty("code").GetString().Should().Be("CONTENT_BLOCKED");
        rig.Links.Verify(l => l.Create(It.IsAny<OutputLinkTarget>(), It.IsAny<Guid>(), It.IsAny<TimeSpan?>()), Times.Never);
    }

    [Fact]
    public async Task The_output_link_is_minted_for_an_output_the_publish_verdict_allowed()
    {
        Rig rig = new();
        string key = $"projects/{rig.Project.Id}/outputFiles/render.mp4";
        WorkflowExecution execution = rig.AddRenderAsync(key);
        Versioned(rig);
        Verdict(rig, key, nameof(ModerationAction.Allow));
        await rig.Db.SaveChangesAsync();
        rig.Links.Setup(l => l.Create(It.IsAny<OutputLinkTarget>(), rig.UserId, null))
            .Returns(new OutputLink("https://files.example/output", DateTimeOffset.UtcNow.AddMinutes(5)));

        ActionResult link = await rig.Controller(moderation: Moderation(rig))
            .GetRenderOutputLink(rig.Project.Id, rig.Timeline.Id, execution.Id, CancellationToken.None);

        Status(link).Should().Be(200);
        Body(link).GetProperty("url").GetString().Should().Be("https://files.example/output");
        rig.Links.Verify(l => l.Create(It.Is<OutputLinkTarget>(t => t.Kind == OutputLinkKind.StepResult), rig.UserId, null), Times.Once);
    }

    [Fact]
    public async Task Patch_reconciles_an_attached_item_and_flags_an_anchor_cut_away()
    {
        Rig rig = new();
        ProjectFile file = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            OriginalFileName = "talk.mp4",
            StorageKey = $"projects/{rig.Project.Id}/userFiles/talk.mp4",
            MimeType = "video/mp4",
            SizeBytes = 10,
            UploadedAt = DateTime.UtcNow
        };
        rig.Db.ProjectFiles.Add(file);
        const string key = "0123456789abcdef";
        await rig.Db.SaveChangesAsync();
        await SeedShotsAsync(rig.Db, rig.Project, file, key, (2, 4));
        string anchorId = $"shot:{key}:s1";
        Guid attachedId = Guid.NewGuid();
        JsonElement emptyOps = JsonSerializer.SerializeToElement(Array.Empty<JsonObject>());

        rig.Timeline.DocumentJson = JsonSerializer.Serialize(
            AttachedVideo(rig.Timeline.Id, rig.Project.Id, file.Id, sourceIn: 0, Attached(attachedId, file.Id, anchorId, 60, 90)),
            EditTimelineJson.Options);
        await rig.Db.SaveChangesAsync();

        ActionResult movedResult = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id,
            new PatchEditTimelineRequest(1, emptyOps,
                AttachedVideo(rig.Timeline.Id, rig.Project.Id, file.Id, sourceIn: 30, Attached(attachedId, file.Id, anchorId, 60, 90))),
            CancellationToken.None);

        Status(movedResult).Should().Be(200);
        EditTimelineResponse moved = ((ObjectResult)movedResult).Value.Should().BeOfType<EditTimelineResponse>().Subject;
        Item followed = moved.Document.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attachedId);
        followed.Id.Should().Be(attachedId);
        followed.RecordIn.Should().Be(30);
        followed.RecordOut.Should().Be(60);
        followed.Intent!.AnchorId.Should().Be(anchorId);
        moved.UnplacedAnchors.Should().BeEmpty();

        ActionResult lostResult = await rig.Controller().Patch(
            rig.Project.Id, rig.Timeline.Id,
            new PatchEditTimelineRequest(2, emptyOps,
                AttachedVideo(rig.Timeline.Id, rig.Project.Id, file.Id, sourceIn: 450, Attached(attachedId, file.Id, anchorId, 30, 60))),
            CancellationToken.None);

        Status(lostResult).Should().Be(200);
        EditTimelineResponse lost = ((ObjectResult)lostResult).Value.Should().BeOfType<EditTimelineResponse>().Subject;
        Item stayed = lost.Document.Tracks.SelectMany(t => t.Items).Single(i => i.Id == attachedId);
        stayed.RecordIn.Should().Be(30);
        stayed.RecordOut.Should().Be(60);
        lost.UnplacedAnchors.Should().ContainSingle();
        lost.UnplacedAnchors![0].ItemId.Should().Be(attachedId);
        lost.UnplacedAnchors[0].AnchorId.Should().Be(anchorId);
        lost.UnplacedAnchors[0].Reason.Should().Be("anchor_cut_away");
    }

    private static MediaClip Attached(Guid id, Guid fileId, string anchorId, long recordIn, long recordOut) =>
        new(id, "title", recordIn, recordOut, new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: fileId), 0)
        {
            Intent = new ItemIntent("title", anchorId, null)
        };

    private static EditTimeline AttachedVideo(
        Guid timelineId, Guid projectId, Guid fileId, long sourceIn, Item attached) => new(
        timelineId, projectId, "Cut",
        new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
        [
            new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null,
            [
                new MediaClip(Guid.NewGuid(), "clip", 0, 900, new AssetRef(AssetRefKind.ProjectFile, ProjectFileId: fileId), sourceIn)
            ]),
            new Track(EditTimelineSeeder.TrackId("V2"), TrackKind.Video, "Graphics", null, 100, false, true, false, false, null, [attached])
        ],
        []);

    private static async Task SeedShotsAsync(
        InferenceApiDbContext db, Project project, ProjectFile file, string key, params (double Start, double End)[] shots)
    {
        Guid resultId = Guid.NewGuid();
        db.MediaAnalysisResults.Add(new MediaAnalysisResult
        {
            Id = resultId,
            OrganizationId = project.OrganizationId,
            Digest = key + "0000000000000000",
            Kind = MediaAnalysisKinds.Shots,
            Language = string.Empty,
            ResultJson = JsonSerializer.Serialize(
                new AnalysisShotsResult(shots.Select(s => new AnalysisRange(s.Start, s.End)).ToList(), false),
                MediaAnalysisJson.Options),
            SummaryJson = "{}",
            CreatedAt = DateTime.UtcNow
        });
        db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            ProjectId = project.Id,
            OrganizationId = project.OrganizationId,
            MediaRef = $"file:{file.Id}",
            Kind = MediaAnalysisKinds.Shots,
            Language = string.Empty,
            State = MediaAnalysisStates.Ready,
            ResultId = resultId,
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_document_that_only_crosses_the_limit_after_the_companion_is_413()
    {
        Rig rig = new();
        Guid sourceFile = Guid.NewGuid();
        string mediaPath = $"media/{rig.Project.Id}/shoot.mp4";
        rig.Db.ProjectFiles.Add(new ProjectFile { Id = sourceFile, ProjectId = rig.Project.Id, StorageKey = mediaPath, OriginalFileName = "shoot.mp4" });
        rig.Db.MediaDerivatives.Add(new MediaDerivative
        {
            Id = Guid.NewGuid(),
            ProjectId = rig.Project.Id,
            SourceProjectFileId = sourceFile,
            SourceStorageKey = mediaPath,
            Kind = MediaDerivativeKind.Proxy,
            StorageKey = "proxy.mp4",
            CacheKey = "k",
            SourceProbeJson = new MediaSourceProbe(1000, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson(),
        });
        await rig.Db.SaveChangesAsync();

        MediaClip clip = new(Guid.Parse("99999999-9999-4999-8999-999999999999"), "clip", 0, 30, new AssetRef(AssetRefKind.ProjectFile, sourceFile));
        Guid videoTrack = Guid.Parse("11111111-2222-4333-8444-555555555501");
        EditTimeline basis = new(
            rig.Timeline.Id, rig.Project.Id, "x",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [
                new Track(videoTrack, TrackKind.Video, "V1", null, 64, false, true, false, false, null, [clip]),
                new Track(Guid.NewGuid(), TrackKind.Audio, "A1", null, 64, false, true, false, false, null, []),
            ], []);
        int baseLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(basis, EditTimelineJson.Options));
        EditTimeline document = basis with { Name = new string('x', EditTimelinesController.MaxDocumentBytes - baseLength - 50) };
        rig.Timeline.DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options);
        await rig.Db.SaveChangesAsync();

        JsonElement ops = JsonSerializer.SerializeToElement(new[]
        {
            new { type = "insert", trackId = videoTrack.ToString(), index = 0, item = new { type = "mediaClip", id = clip.Id.ToString() } },
        });

        ActionResult result = await rig.Controller().Patch(rig.Project.Id, rig.Timeline.Id, new PatchEditTimelineRequest(1, ops, document), default);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class RefusingStore : IApiKeyRateCounterStore
    {
        public Task<(int Total, int Writes)> IncrementAsync(Guid apiKeyId, DateTime windowStart, bool isWrite, CancellationToken ct) =>
            Task.FromResult((100_000, 100_000));

        public Task<int> DeleteOlderThanAsync(DateTime windowStart, CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class NoopAudit : IApiKeyAuditWriter
    {
        public void TryWrite(ApiKeyAuditEntry entry) { }
    }

    private sealed class GuardKeyContext(Guid keyId, Guid organizationId) : IApiKeyContext
    {
        public bool IsApiKey => true;
        public Guid? KeyId => keyId;
        public Guid? OrganizationId => organizationId;
        public IReadOnlyList<Guid>? AllowedProjectIds => null;
        public IReadOnlyCollection<string> Scopes => [];
    }
}
