using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Inference.Api.Services.Compositions;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicRevisionsPostTextTests
{
    private static int Status(ActionResult r) => r switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => 200
    };

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string ErrorCode(ActionResult r) => Body(r).GetProperty("error").GetProperty("code").GetString()!;

    private sealed class Unverified(Guid org) : ICurrentUser
    {
        public Guid UserId { get; } = Guid.NewGuid();
        public string Email => "u@example.com";
        public bool IsAuthenticated => true;
        public Guid? OrganizationId => org;
        public OrganizationRole? OrgRole => OrganizationRole.Member;
        public bool IsPlatformAdmin => false;
        public bool EmailVerified => false;
    }

    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public ICurrentUser User { get; set; }
        public Mock<ICompositionRevisionService> Revisions { get; } = new();
        public Mock<IStepChangeRequestService> Changes { get; } = new();
        public Mock<IAssistantExecutionGuard> Guard { get; } = new();
        public RunRateDecision Decision { get; set; } = new(true, RunRateBucket.Paid, 1, 10, 3600, 0);

        public Rig()
        {
            User = new FakeUser(OrgId, OrganizationRole.Member);
            Guard.Setup(g => g.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<RunRateBucket>(), It.IsAny<string>(),
                    It.IsAny<Func<Task<Guid?>>>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, Guid, RunRateBucket, string, Func<Task<Guid?>>, CancellationToken>(async (_, _, _, _, cb, _) =>
                {
                    if (Decision.Allowed) await cb();
                    return Decision;
                });
        }

        public Project AddProject(Guid? org = null)
        {
            Project p = new() { Id = Guid.NewGuid(), Name = "P", OwnerId = User.UserId, OrganizationId = org ?? OrgId };
            Db.Projects.Add(p);
            Db.SaveChanges();
            return p;
        }

        public ProjectAccessService Access(Guid[]? restrictedTo = null) => new(Db, User, new FakeKeyContext(Guid.NewGuid(), restrictedTo));

        public PublicRunRevisionsController RevisionsController(Guid[]? restrictedTo = null) =>
            new(Access(restrictedTo), Revisions.Object, User, Guard.Object, TimeProvider.System)
            {
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };

        public PublicRunChangeRequestsController ChangesController(Guid[]? restrictedTo = null) =>
            new(Access(restrictedTo), Changes.Object, User, Guard.Object, TimeProvider.System)
            {
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };
    }

    [Theory]
    [InlineData(typeof(PublicRunRevisionsController), "List", "runs.read", "runs.revisions.list")]
    [InlineData(typeof(PublicRunRevisionsController), "Estimate", "runs.read", "runs.revisions.estimate")]
    [InlineData(typeof(PublicRunRevisionsController), "Create", "runs.execute", "runs.revisions.create")]
    [InlineData(typeof(PublicRunChangeRequestsController), "Capabilities", "runs.read", "runs.changeOptions")]
    [InlineData(typeof(PublicRunChangeRequestsController), "List", "runs.read", "runs.changeRequests.list")]
    [InlineData(typeof(PublicRunChangeRequestsController), "Estimate", "runs.read", "runs.changeRequests.estimate")]
    [InlineData(typeof(PublicRunChangeRequestsController), "Create", "runs.execute", "runs.changeRequests.create")]
    [InlineData(typeof(PublicPostTextController), "Estimate", "runs.read", "projects.postText.estimate")]
    [InlineData(typeof(PublicPostTextController), "Write", "runs.execute", "projects.postText.write")]
    public void Each_action_has_its_scope_and_operation_id(Type controller, string action, string scope, string operationId)
    {
        MethodInfo m = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        m.GetCustomAttributes<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Should().Equal(scope);
        m.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId.Should().Be(operationId);
    }

    [Fact]
    public async Task A_revision_starts_as_an_api_caller_and_keeps_the_services_refusal_code()
    {
        Rig r = new();
        Project p = r.AddProject();
        Guid run = Guid.NewGuid();
        r.Revisions.Setup(s => s.RequestAsync(It.IsAny<Project>(), run, r.User.UserId, r.OrgId, It.IsAny<CreateCompositionRevisionRequest>(),
                It.IsAny<CancellationToken>(), ExecutionInitiator.Api))
            .ReturnsAsync(CompositionRevisionRequestResult.Refuse(409, "RUN_NOT_FINISHED", "The run has not finished."));

        ActionResult result = await r.RevisionsController().Create(p.Id, run, new PublicRevisionRequest("Make it shorter"), CancellationToken.None);

        Status(result).Should().Be(409);
        ErrorCode(result).Should().Be("RUN_NOT_FINISHED");
        r.Revisions.Verify(s => s.RequestAsync(It.IsAny<Project>(), run, It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CreateCompositionRevisionRequest>(),
            It.IsAny<CancellationToken>(), ExecutionInitiator.Api), Times.Once);
        ExecutionInitiator.Api.IsAutomation().Should().BeTrue();
    }

    [Fact]
    public async Task A_revision_over_the_hourly_bucket_answers_429_and_starts_nothing()
    {
        Rig r = new();
        Project p = r.AddProject();
        r.Decision = new RunRateDecision(false, RunRateBucket.Paid, 10, 10, 3600, 600);

        ActionResult result = await r.RevisionsController().Create(p.Id, Guid.NewGuid(), new PublicRevisionRequest("Shorter"), CancellationToken.None);

        Status(result).Should().Be(429);
        ErrorCode(result).Should().Be("RUN_RATE_LIMITED");
        Body(result).GetProperty("error").GetProperty("bucket").GetString().Should().Be("paid");
        r.Revisions.Verify(s => s.RequestAsync(It.IsAny<Project>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<CreateCompositionRevisionRequest>(), It.IsAny<CancellationToken>(), It.IsAny<ExecutionInitiator>()), Times.Never);
    }

    [Fact]
    public async Task A_revision_needs_an_instruction_a_verified_email_and_an_editable_project()
    {
        Rig r = new();
        Project p = r.AddProject();
        Project foreign = r.AddProject(Guid.NewGuid());

        ActionResult blank = await r.RevisionsController().Create(p.Id, Guid.NewGuid(), new PublicRevisionRequest(" "), CancellationToken.None);
        Status(blank).Should().Be(400);
        Status(await r.RevisionsController().Create(foreign.Id, Guid.NewGuid(), new PublicRevisionRequest("x"), CancellationToken.None)).Should().Be(404);

        r.User = new Unverified(r.OrgId);
        ActionResult unverified = await r.RevisionsController().Create(p.Id, Guid.NewGuid(), new PublicRevisionRequest("x"), CancellationToken.None);
        Status(unverified).Should().Be(403);
        ErrorCode(unverified).Should().Be("EMAIL_NOT_VERIFIED");
    }

    [Fact]
    public async Task The_revision_estimate_refuses_an_unfinished_run_by_code()
    {
        Rig r = new();
        Project p = r.AddProject();
        Guid run = Guid.NewGuid();
        r.Revisions.Setup(s => s.GetHistoryAsync(It.IsAny<Project>(), run, r.OrgId, It.IsAny<CancellationToken>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new CompositionRevisionHistoryResponse(null, "available", false, "Still running.", null, [], [], [], null));

        ActionResult result = await r.RevisionsController().Estimate(p.Id, run, new PublicRevisionRequest("Shorter"), CancellationToken.None);
        Status(result).Should().Be(409);
        ErrorCode(result).Should().Be("RUN_NOT_FINISHED");
    }

    [Fact]
    public async Task A_change_request_runs_as_an_api_caller_and_keeps_every_refusal_code()
    {
        Rig r = new();
        Project p = r.AddProject();
        Guid run = Guid.NewGuid();
        foreach (string code in new[] { "STEP_NOT_COMPLETED", "USE_COMPOSITION_REVISION", "RUN_CLOSED", "RUN_NOT_FINISHED" })
        {
            r.Changes.Setup(s => s.RequestAsync(It.IsAny<Project>(), run, It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CreateStepChangeRequest>(),
                    It.IsAny<CancellationToken>(), ExecutionInitiator.Api))
                .ReturnsAsync(StepChangeRequestResult.Refuse(409, code, "no"));
            ActionResult result = await r.ChangesController().Create(p.Id, run, new CreateStepChangeRequest(1, null, "x", null, null), CancellationToken.None);
            Status(result).Should().Be(409);
            ErrorCode(result).Should().Be(code);
        }
    }

    [Fact]
    public async Task A_change_request_over_the_bucket_is_429_and_a_foreign_project_is_404()
    {
        Rig r = new();
        Project p = r.AddProject();
        Project foreign = r.AddProject(Guid.NewGuid());
        r.Decision = new RunRateDecision(false, RunRateBucket.Paid, 10, 10, 3600, 60);
        ActionResult limited = await r.ChangesController().Create(p.Id, Guid.NewGuid(), new CreateStepChangeRequest(1, null, "x", null, null), CancellationToken.None);
        Status(limited).Should().Be(429);
        ErrorCode(limited).Should().Be("RUN_RATE_LIMITED");
        Status(await r.ChangesController().Create(foreign.Id, Guid.NewGuid(), new CreateStepChangeRequest(1, null, "x", null, null), CancellationToken.None)).Should().Be(404);
        Status(await r.ChangesController().Capabilities(foreign.Id, Guid.NewGuid(), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task A_restricted_key_reaches_only_the_runs_of_its_listed_projects()
    {
        Rig r = new();
        Project allowed = r.AddProject();
        Project other = r.AddProject();
        Guid[] keyProjects = [allowed.Id];
        Guid run = Guid.NewGuid();
        r.Changes.Setup(s => s.GetCapabilitiesAsync(It.IsAny<Project>(), run, It.IsAny<CancellationToken>()))
            .ReturnsAsync((StepChangeCapabilitiesResponse?)null);

        Status(await r.ChangesController(keyProjects).Capabilities(other.Id, run, CancellationToken.None)).Should().Be(404);
        Status(await r.ChangesController(keyProjects).List(other.Id, run, CancellationToken.None)).Should().Be(404);
        Status(await r.ChangesController(keyProjects).Estimate(other.Id, run, new CreateStepChangeRequest(1, null, "x", null, null), CancellationToken.None)).Should().Be(404);
        Status(await r.ChangesController(keyProjects).Create(other.Id, run, new CreateStepChangeRequest(1, null, "x", null, null), CancellationToken.None)).Should().Be(404);
        Status(await r.RevisionsController(keyProjects).List(other.Id, run, CancellationToken.None)).Should().Be(404);
        Status(await r.RevisionsController(keyProjects).Estimate(other.Id, run, new PublicRevisionRequest("x"), CancellationToken.None)).Should().Be(404);
        Status(await r.RevisionsController(keyProjects).Create(other.Id, run, new PublicRevisionRequest("x"), CancellationToken.None)).Should().Be(404);
        r.Changes.Invocations.Should().BeEmpty();
        r.Revisions.Invocations.Should().BeEmpty();
        Status(await r.ChangesController(keyProjects).Capabilities(allowed.Id, run, CancellationToken.None)).Should().Be(404);
        await r.RevisionsController(keyProjects).List(allowed.Id, run, CancellationToken.None);
        r.Revisions.Invocations.Should().NotBeEmpty();
        r.Changes.Verify(s => s.GetCapabilitiesAsync(It.IsAny<Project>(), run, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Post_text_needs_an_output_id()
    {
        PublicPostTextController c = new(Mock.Of<IProjectAccessService>(), Mock.Of<IServiceProvider>());
        Status(await c.Write(Guid.NewGuid(), new PublicPostTextRequest(null, ["tiktok"]), CancellationToken.None)).Should().Be(400);
        Status(await c.Estimate(Guid.NewGuid(), null, CancellationToken.None)).Should().Be(400);
    }
}
