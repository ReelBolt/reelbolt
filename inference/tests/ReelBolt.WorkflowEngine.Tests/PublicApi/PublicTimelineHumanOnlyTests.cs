using System.Text.Json.Nodes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Tenancy;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Tests.Billing;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>
/// The timeline and media routes of the public API: an API caller is never a person (human-only refusals hold and
/// provenance names the API), and every route taking an entity id loads it through the project the key may see.
/// </summary>
public sealed class PublicTimelineHumanOnlyTests
{
    public delegate Task<ActionResult> TimelineRoute(PublicTimelineActionsController c, Guid project, Guid timeline);

    private static readonly JsonElement MarkerOp = JsonSerializer.SerializeToElement(new
    {
        type = "addMarker",
        marker = new { id = Guid.NewGuid(), frame = 15, name = "m", color = (string?)null, note = (string?)null, durationFrames = (int?)null }
    });

    public static IEnumerable<object[]> TimelineRoutes() =>
    [
        Route("ApplyOps", (c, p, t) => c.ApplyOps(p, t, new PublicTimelineOpsRequest(1, [MarkerOp]), default)),
        Route("GetItem", (c, p, t) => c.GetItem(p, t, "i1", default)),
        Route("Check", (c, p, t) => c.Check(p, t, default)),
        Route("ListChanges", (c, p, t) => c.ListChanges(p, t, null, default)),
        Route("ApplyChanges", (c, p, t) => c.ApplyChanges(p, t, new PublicTimelineChangesApplyRequest(null, 1, null), default)),
        Route("RejectChanges", (c, p, t) => c.RejectChanges(p, t, new PublicTimelineChangesRejectRequest(Guid.NewGuid()), default)),
        Route("SilenceTrim", (c, p, t) => c.SilenceTrim(p, t, new PublicTimelineSilenceTrimRequest(1), default)),
        Route("Follow", (c, p, t) => c.Follow(p, t, new PublicTimelineFollowRequest("the host", "i1"), default)),
        Route("RegionEffect", (c, p, t) => c.RegionEffect(p, t, new PublicTimelineRegionEffectRequest("the screen", "i1", "blur"), default)),
        Route("Pin", (c, p, t) => c.Pin(p, t, new PublicTimelinePinRequest("the screen", "i1", "x1"), default)),
        Route("Propose", (c, p, t) => c.Propose(p, t, new PublicTimelineProposalRequest("colour", "warmer"), default))
    ];

    private static object[] Route(string name, TimelineRoute route) => [name, route];

    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectA { get; } = Guid.NewGuid();
        public Guid ProjectB { get; } = Guid.NewGuid();
        public Guid TimelineA { get; } = Guid.NewGuid();
        public Guid TimelineB { get; } = Guid.NewGuid();
        public Mock<IPublicToolInvoker> Mocked { get; } = new();
        public PublicTimelineActionsController Real { get; private set; } = null!;
        public PublicTimelineActionsController Guarded { get; private set; } = null!;

        public static async Task<Rig> CreateAsync(params Guid[] keyProjects)
        {
            Rig rig = new();
            await rig.SeedAsync();
            FakeUser user = new(rig.OrgId, OrganizationRole.Member, rig.UserId);
            ProjectAccessService access = new(rig.Db, user, new FakeKeyContext(Guid.NewGuid(), keyProjects.Length == 0 ? null : keyProjects));
            McpTimelineToolFactory factory = new(
                rig.Db, access, new McpTimelineSessions(), NullLogger<McpTimelineToolFactory>.Instance, new Mock<IFileStorageService>().Object);
            PublicToolInvoker invoker = new(
                rig.Db, Mock.Of<IWorkflowEditDiffService>(), Mock.Of<IWorkflowExecutionService>(), Mock.Of<IAssistantExecutionGuard>(),
                user, new ServiceCollection().BuildServiceProvider(), factory);
            rig.Real = new PublicTimelineActionsController(access, invoker, rig.Db) { ControllerContext = Context() };
            rig.Mocked.Setup(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
                    It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new JsonObject { ["ok"] = true, ["timelineId"] = Guid.NewGuid().ToString("D") });
            rig.Guarded = new PublicTimelineActionsController(access, rig.Mocked.Object, rig.Db) { ControllerContext = Context() };
            return rig;
        }

        private static ControllerContext Context() => new() { HttpContext = new DefaultHttpContext() };

        private async Task SeedAsync()
        {
            foreach ((Guid project, Guid timeline) in new[] { (ProjectA, TimelineA), (ProjectB, TimelineB) })
            {
                Db.Projects.Add(new Project
                {
                    Id = project,
                    Name = "P",
                    OwnerId = UserId,
                    OrganizationId = OrgId,
                    Status = ProjectStatus.Draft,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                EditTimeline document = new(
                    id: timeline, projectId: project, name: "Cut",
                    settings: new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
                    tracks: [new Track(EditTimelineSeeder.TrackId("V1"), TrackKind.Video, "Video", null, 100, false, true, false, false, null, [])],
                    markers: Array.Empty<Marker>());
                Db.EditTimelines.Add(new EditTimelineEntity
                {
                    Id = timeline,
                    ProjectId = project,
                    Name = "Cut",
                    Revision = 1,
                    DocumentJson = JsonSerializer.Serialize(document, EditTimelineJson.Options)
                });
            }

            await Db.SaveChangesAsync();
        }
    }

    private static int Status(ActionResult r) => ((ObjectResult)r).StatusCode ?? 200;

    [Theory]
    [MemberData(nameof(TimelineRoutes))]
    public async Task A_restricted_key_cannot_reach_a_timeline_of_a_project_outside_its_list(string name, TimelineRoute route)
    {
        Rig rig = await Rig.CreateAsync(Guid.NewGuid());

        ActionResult real = await route(rig.Real, rig.ProjectB, rig.TimelineB);
        ActionResult guarded = await route(rig.Guarded, rig.ProjectB, rig.TimelineB);

        Status(real).Should().Be(404, name);
        Status(guarded).Should().Be(404, name);
        rig.Mocked.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);
        (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.TimelineB)).Revision.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(TimelineRoutes))]
    public async Task A_timeline_of_another_project_is_not_found_even_for_a_key_that_sees_both(string name, TimelineRoute route)
    {
        Rig rig = await Rig.CreateAsync();

        ActionResult real = await route(rig.Real, rig.ProjectA, rig.TimelineB);

        Status(real).Should().Be(404, name);
        (await rig.Db.EditTimelines.AsNoTracking().SingleAsync(t => t.Id == rig.TimelineB)).Revision.Should().Be(1);
    }

    [Fact]
    public async Task Create_from_a_real_run_of_a_hidden_or_another_project_is_not_found()
    {
        Rig rig = await Rig.CreateAsync(Guid.NewGuid());
        Guid run = Guid.NewGuid(), step = Guid.NewGuid();
        rig.Db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = run,
            ProjectId = rig.ProjectB,
            WorkflowDefinitionId = Guid.NewGuid(),
            OrganizationId = rig.OrgId,
            Status = ExecutionStatus.Passed
        });
        rig.Db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = step,
            WorkflowExecutionId = run,
            WorkflowStepId = Guid.NewGuid(),
            TimelineStorageKey = $"projects/{rig.ProjectB}/timelines/t.json",
            ExecutedAt = DateTime.UtcNow
        });
        await rig.Db.SaveChangesAsync();
        PublicTimelineFromRunRequest request = new(new PublicTimelineRunSource(run, null), "x");
        PublicTimelineFromRunRequest byStep = new(new PublicTimelineRunSource(null, step), "x");

        Status(await rig.Guarded.CreateFromRun(rig.ProjectB, request, CancellationToken.None)).Should().Be(404);
        Status(await rig.Guarded.CreateFromRun(rig.ProjectB, byStep, CancellationToken.None)).Should().Be(404);
        rig.Mocked.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);

        Rig both = await Rig.CreateAsync();
        both.Db.WorkflowExecutions.Add(new WorkflowExecution
        {
            Id = run,
            ProjectId = both.ProjectB,
            WorkflowDefinitionId = Guid.NewGuid(),
            OrganizationId = both.OrgId,
            Status = ExecutionStatus.Passed
        });
        both.Db.WorkflowStepResults.Add(new WorkflowStepResult
        {
            Id = step,
            WorkflowExecutionId = run,
            WorkflowStepId = Guid.NewGuid(),
            TimelineStorageKey = $"projects/{both.ProjectB}/timelines/t.json",
            ExecutedAt = DateTime.UtcNow
        });
        await both.Db.SaveChangesAsync();

        Status(await both.Guarded.CreateFromRun(both.ProjectA, request, CancellationToken.None)).Should().Be(404);
        both.Mocked.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static PublicMediaController MediaController(IProjectAccessService access, IPublicToolInvoker tools) =>
        new(access, null!, null!, tools) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    [Fact]
    public async Task A_restricted_key_cannot_read_media_of_a_project_outside_its_list()
    {
        Rig rig = await Rig.CreateAsync();
        FakeUser user = new(rig.OrgId, OrganizationRole.Member, rig.UserId);
        ProjectAccessService access = new(rig.Db, user, new FakeKeyContext(Guid.NewGuid(), [Guid.NewGuid()]));
        PublicMediaController media = MediaController(access, rig.Mocked.Object);
        string file = Guid.NewGuid().ToString("D");

        ActionResult[] answers =
        [
            await media.GetAnalysis(rig.ProjectB, file, "speech", null, null, null, null, default),
            await media.GetTranscript(rig.ProjectB, file, 0, 5, null, null, default),
            await media.GetBeats(rig.ProjectB, file, default),
            await media.ListVideoEvents(rig.ProjectB, null, null, null, null, null, default),
            await media.DescribeVideoWindow(rig.ProjectB, new PublicVideoEventsWindowRequest("e1", "e2"), default)
        ];

        answers.Select(Status).Should().AllBeEquivalentTo(404);
        rig.Mocked.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_public_invoker_runs_every_tool_as_an_api_caller()
    {
        Rig rig = await Rig.CreateAsync();
        ActionResult proposal = await rig.Real.Propose(rig.ProjectA, rig.TimelineA, new PublicTimelineProposalRequest("colour", "warmer"), default);

        Status(proposal).Should().Be(503);
        PublicToolInvoker.ClientLabel.Should().Be("ReelBolt API");
        new AssistantToolContext(rig.UserId, rig.ProjectA, null, null, ExecutionInitiator.Api).Initiator.IsAutomation().Should().BeTrue();
    }

    [Theory]
    [InlineData(ExecutionInitiator.Api, MediaEgressVia.PublicApi)]
    [InlineData(ExecutionInitiator.Mcp, MediaEgressVia.Mcp)]
    [InlineData(ExecutionInitiator.Assistant, MediaEgressVia.AssistantChat)]
    [InlineData(ExecutionInitiator.Human, MediaEgressVia.AssistantChat)]
    public void A_tool_call_records_how_it_came_in_and_an_api_caller_is_never_labelled_mcp_or_assistant(ExecutionInitiator initiator, MediaEgressVia expected)
    {
        AssistantToolContext context = new(Guid.NewGuid(), Guid.NewGuid(), null, null, initiator);

        MediaEgressCall.FromTool(MediaEgressSurface.SpecialistTurn, context, context.ProjectId!.Value).Via.Should().Be(expected);
    }

    [Fact]
    public async Task An_api_call_never_gets_the_users_mcp_media_switch_as_its_grantor()
    {
        Rig rig = await Rig.CreateAsync();
        rig.Db.ApplicationUsers.Add(new ApplicationUser
        {
            Id = rig.UserId,
            Email = "a@example.com",
            DisplayName = "A",
            EmailVerifiedAt = DateTime.UtcNow,
            McpMediaEgressEnabled = true
        });
        await rig.Db.SaveChangesAsync();
        MediaEgressCallPermission permission = new(rig.Db);

        (await permission.GrantorAsync(new MediaEgressCall(MediaEgressSurface.SpecialistTurn, MediaEgressVia.Mcp, rig.UserId, rig.ProjectA), default))
            .Should().NotBeNull();
        (await permission.GrantorAsync(new MediaEgressCall(MediaEgressSurface.SpecialistTurn, MediaEgressVia.PublicApi, rig.UserId, rig.ProjectA), default))
            .Should().BeNull();
        (await permission.GrantorAsync(new MediaEgressCall(MediaEgressSurface.PictureOperation, MediaEgressVia.PublicApi, rig.UserId, rig.ProjectA), default))
            .Should().BeNull();
    }

    private sealed class RecordingHost : ISpecialistHost
    {
        public bool? MediaAllowed { get; private set; }

        public Task<SpecialistTarget?> ResolveAsync(Guid projectId, Guid timelineId, string agent, IReadOnlyList<string> scopeIds, bool mediaAllowed, CancellationToken ct)
        {
            MediaAllowed = mediaAllowed;
            return Task.FromResult<SpecialistTarget?>(new SpecialistTarget("view", Guid.NewGuid(), null, 1));
        }

        public Task<bool> PaidToolsAllowedAsync(Guid userId, CancellationToken ct) => Task.FromResult(true);
        public Task<int> RunsTodayAsync(Guid userId, Guid projectId, CancellationToken ct) => Task.FromResult(0);
        public Task<(bool Full, int RetryAfterSeconds)> PeekAttemptWindowAsync(Guid userId, Guid projectId, CancellationToken ct) => Task.FromResult((false, 0));
        public Task<(bool Acquired, int RetryAfterSeconds)> TryCountAttemptAsync(Guid userId, Guid projectId, Guid timelineId, string agent, CancellationToken ct) =>
            Task.FromResult((true, 0));
    }

    [Theory]
    [InlineData(MediaEgressVia.PublicApi, false)]
    [InlineData(MediaEgressVia.Mcp, true)]
    public async Task The_specialist_turn_sends_media_for_an_api_caller_never_and_for_mcp_only_under_the_users_switch(MediaEgressVia via, bool allowed)
    {
        Rig rig = await Rig.CreateAsync();
        rig.Db.ApplicationUsers.Add(new ApplicationUser
        {
            Id = rig.UserId,
            Email = "a@example.com",
            DisplayName = "A",
            EmailVerifiedAt = DateTime.UtcNow,
            McpMediaEgressEnabled = true
        });
        await rig.Db.SaveChangesAsync();
        RecordingHost host = new();
        SpecialistAskService service = new(
            host, Mock.Of<IEditorAgentLoop>(), Mock.Of<IOptionsMonitor<EditorAgentsOptions>>(m => m.CurrentValue == new EditorAgentsOptions()),
            new FakeNonWorkflowCharges(), new MediaEgressCallPermission(rig.Db), null, new SpecialistQuotes());

        await service.AskAsync(rig.ProjectA, rig.TimelineA, rig.UserId, "colour", "warmer", ["i1"], null, CancellationToken.None, via);

        host.MediaAllowed.Should().Be(allowed);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task An_api_caller_bypasses_the_mcp_paid_tools_switch_and_an_mcp_caller_does_not(bool viaApiKey, bool expected)
    {
        Rig rig = await Rig.CreateAsync();
        rig.Db.ApplicationUsers.Add(new ApplicationUser
        {
            Id = rig.UserId,
            Email = "a@example.com",
            DisplayName = "A",
            EmailVerifiedAt = DateTime.UtcNow,
            McpPaidToolsEnabled = false
        });
        await rig.Db.SaveChangesAsync();
        McpTimelineToolFactory.SpecialistHost host = new(rig.Db, null, "view", null, null, null!, null!, viaApiKey);

        (await host.PaidToolsAllowedAsync(rig.UserId, default)).Should().Be(expected);
    }

    [Fact]
    public void Every_timeline_and_media_route_names_its_operation_after_the_tool_map_row()
    {
        Type[] controllers = [typeof(PublicTimelineActionsController), typeof(PublicMediaController), typeof(PublicEditTimelinesController)];
        MethodInfo[] routes = controllers
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Any())
            .ToArray();

        routes.Should().NotBeEmpty();
        routes.Where(m => m.GetCustomAttribute<PublicOperationIdAttribute>() is null).Select(m => m.Name).Should().BeEmpty();

        HashSet<string> mapped = PublicApiToolMap.All.Where(r => r.Route is not null).Select(r => $"{r.Entity}.{r.Operation}").ToHashSet();
        routes.Select(m => m.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId)
            .Where(id => id is not "timelines.update" and not "timelines.renders.outputLink.create")
            .Should().OnlyContain(id => mapped.Contains(id));
        routes.Select(m => m.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId).Should().OnlyHaveUniqueItems();
    }
}
