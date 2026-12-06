using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>T-004: the public routes run the real shared timeline tools, as an API caller, against the in-memory host.</summary>
public sealed class PublicTimelineRealPathTests
{
    private sealed class FakeAccess(Guid project) : IProjectAccessService
    {
        public Task<ProjectAccessResult> GetAsync(Guid projectId, ProjectPermission permission, CancellationToken ct) =>
            Task.FromResult(projectId == project
                ? new ProjectAccessResult(ProjectAccessOutcome.Found, new Project { Id = projectId, OrganizationId = Guid.Empty })
                : new ProjectAccessResult(ProjectAccessOutcome.NotFound, null));

        public ProjectAccessResult Get(Guid projectId, ProjectPermission permission) => GetAsync(projectId, permission, default).Result;

        public ProjectAccessOutcome AuthorizeOrganization(ProjectPermission permission) => ProjectAccessOutcome.Found;
    }

    private static async Task<(PublicTimelineActionsController Controller, Guid Project, Guid Timeline, InferenceApiDbContext Db)> RigAsync()
    {
        InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        Guid project = Guid.NewGuid(), timelineId = Guid.NewGuid(), user = Guid.NewGuid();
        db.Projects.Add(new Project { Id = project, Name = "P", OrganizationId = Guid.Empty });
        EditTimeline document = new(
            id: timelineId, projectId: project, name: "Cut",
            settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, [])],
            markers: Array.Empty<Marker>());
        db.EditTimelines.Add(new EditTimelineEntity
        {
            Id = timelineId,
            ProjectId = project,
            Name = "Cut",
            Revision = 1,
            DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options)
        });
        await db.SaveChangesAsync();

        FakeAccess access = new(project);
        McpTimelineToolFactory factory = new(
            db, access, new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);
        PublicToolInvoker invoker = new(
            db, Mock.Of<IWorkflowEditDiffService>(), Mock.Of<IWorkflowExecutionService>(), Mock.Of<IAssistantExecutionGuard>(),
            new FakeUser(Guid.Empty, OrganizationRole.Member, user), new ServiceCollection().BuildServiceProvider(), factory);
        PublicTimelineActionsController controller = new(access, invoker, db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        return (controller, project, timelineId, db);
    }

    private static int Status(ActionResult r) => ((ObjectResult)r).StatusCode ?? 200;

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static JsonElement Marker() => JsonSerializer.SerializeToElement(new
    {
        type = "addMarker",
        marker = new { id = Guid.NewGuid(), frame = 15, name = "m", color = (string?)null, note = (string?)null, durationFrames = (int?)null }
    });

    [Fact]
    public async Task Ops_check_and_changes_run_the_real_tools_as_an_api_caller()
    {
        (PublicTimelineActionsController c, Guid project, Guid timeline, InferenceApiDbContext db) = await RigAsync();

        ActionResult check = await c.Check(project, timeline, CancellationToken.None);
        Status(check).Should().Be(200);
        Body(check).GetProperty("items").GetInt32().Should().Be(0);

        ActionResult ops = await c.ApplyOps(project, timeline, new PublicTimelineOpsRequest(1, [Marker()]), CancellationToken.None);
        Status(ops).Should().Be(200, Body(ops).ToString());
        Body(ops).GetProperty("changeSetId").GetString().Should().NotBeNullOrEmpty();
        Body(ops).GetProperty("staged").GetInt32().Should().Be(1);

        ActionResult stale = await c.ApplyOps(project, timeline, new PublicTimelineOpsRequest(9, [Marker()]), CancellationToken.None);
        Status(stale).Should().Be(409);
        Body(stale).GetProperty("error").GetProperty("code").GetString().Should().Be("STALE_REVISION");

        ActionResult unknown = await c.ApplyOps(project, timeline,
            new PublicTimelineOpsRequest(1, [JsonDocument.Parse("""{"type":"explode"}""").RootElement]), CancellationToken.None);
        Status(unknown).Should().Be(400);
        Body(unknown).GetProperty("error").GetProperty("code").GetString().Should().Be("UNKNOWN_OP");

        ActionResult changes = await c.ListChanges(project, timeline, null, CancellationToken.None);
        Status(changes).Should().Be(200, Body(changes).ToString());

        ActionResult applied = await c.ApplyChanges(project, timeline, new PublicTimelineChangesApplyRequest(null, 1, null), CancellationToken.None);
        Status(applied).Should().Be(200, Body(applied).ToString());
        Body(applied).GetProperty("revision").GetInt32().Should().Be(2);
        (await db.EditTimelines.AsNoTracking().SingleAsync()).Revision.Should().Be(2);
    }

    [Fact]
    public async Task A_timeline_of_another_project_is_404_through_the_real_tools()
    {
        (PublicTimelineActionsController c, Guid project, _, _) = await RigAsync();

        Status(await c.Check(project, Guid.NewGuid(), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task A_proposal_without_a_configured_specialist_is_a_named_503()
    {
        (PublicTimelineActionsController c, Guid project, Guid timeline, _) = await RigAsync();

        ActionResult r = await c.Propose(project, timeline, new PublicTimelineProposalRequest("colour", "warmer"), CancellationToken.None);

        Status(r).Should().Be(503);
        Body(r).GetProperty("error").GetProperty("code").GetString().Should().Be("UNAVAILABLE");
    }
}
