using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Data.Marketplace;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Inference.Api.Services.Compositions;
using ReelBolt.Inference.Api.Services.Marketplace;
using ReelBolt.Inference.Api.Services.Marketplace.Snapshot;
using ReelBolt.Inference.Api.Services.PostTexts;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.Lint;
using ReelBolt.WorkflowEngine.Tests.Marketplace;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicPaidSuccessTests
{
    private static int Status(ActionResult r) => r switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => 200
    };

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static ControllerContext Http() => new() { HttpContext = new DefaultHttpContext() };

    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public FakeUser User { get; }
        public Project Project { get; }
        public Mock<ICompositionRevisionService> Revisions { get; } = new();
        public Mock<IStepChangeRequestService> Changes { get; } = new();
        public Mock<IAssistantExecutionGuard> Guard { get; } = new();

        public Rig()
        {
            User = new FakeUser(OrgId, OrganizationRole.Member);
            Project = new Project { Id = Guid.NewGuid(), Name = "P", OwnerId = User.UserId, OrganizationId = OrgId };
            Db.Projects.Add(Project);
            Db.SaveChanges();
            Guard.Setup(g => g.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<RunRateBucket>(), It.IsAny<string>(),
                    It.IsAny<Func<Task<Guid?>>>(), It.IsAny<CancellationToken>()))
                .Returns<Guid, Guid, RunRateBucket, string, Func<Task<Guid?>>, CancellationToken>(async (_, _, _, _, cb, _) =>
                {
                    await cb();
                    return new RunRateDecision(true, RunRateBucket.Paid, 1, 10, 3600, 0);
                });
        }

        public ProjectAccessService Access => new(Db, User, new FakeKeyContext(Guid.NewGuid()));

        public PublicRunRevisionsController Rev() =>
            new(Access, Revisions.Object, User, Guard.Object, TimeProvider.System) { ControllerContext = Http() };

        public PublicRunChangeRequestsController Chg() =>
            new(Access, Changes.Object, User, Guard.Object, TimeProvider.System) { ControllerContext = Http() };
    }

    [Fact]
    public async Task Revisions_list_estimate_and_create_succeed_with_the_estimate_and_an_api_initiator()
    {
        Rig r = new();
        Guid run = Guid.NewGuid();
        RevisionSceneResponse scene = new("intro", 0, 90, "Opening");
        CompositionRevisionHistoryResponse history = new(null, "available", true, null, null, [scene], [], [], null);
        r.Revisions.Setup(s => s.GetHistoryAsync(It.IsAny<Project>(), run, r.OrgId, It.IsAny<CancellationToken>(), It.IsAny<Guid?>())).ReturnsAsync(history);

        ActionResult list = await r.Rev().List(r.Project.Id, run, CancellationToken.None);
        Status(list).Should().Be(200);
        Body(list).GetProperty("canRevise").GetBoolean().Should().BeTrue();

        ActionResult estimate = await r.Rev().Estimate(r.Project.Id, run, new PublicRevisionRequest("Shorter", ["intro", "ghost"]), CancellationToken.None);
        Status(estimate).Should().Be(200);
        Body(estimate).GetProperty("availableScenes")[0].GetProperty("name").GetString().Should().Be("intro");
        Body(estimate).GetProperty("unknownScenes")[0].GetString().Should().Be("ghost");
        Body(estimate).GetProperty("estimate").GetProperty("billingEnabled").GetBoolean().Should().BeFalse();

        CompositionRevisionResponse created = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "queued", "Shorter", null, "auto", null, null, null, null, DateTime.UtcNow, null, null);
        r.Revisions.Setup(s => s.RequestAsync(It.IsAny<Project>(), run, r.User.UserId, r.OrgId, It.IsAny<CreateCompositionRevisionRequest>(),
            It.IsAny<CancellationToken>(), ExecutionInitiator.Api)).ReturnsAsync(CompositionRevisionRequestResult.Ok(created));
        ActionResult made = await r.Rev().Create(r.Project.Id, run, new PublicRevisionRequest("Shorter"), CancellationToken.None);
        Status(made).Should().Be(201);
        Body(made).GetProperty("status").GetString().Should().Be("queued");
    }

    [Fact]
    public async Task Change_requests_capabilities_list_estimate_and_create_succeed()
    {
        Rig r = new();
        Guid run = Guid.NewGuid();
        r.Changes.Setup(s => s.GetCapabilitiesAsync(It.IsAny<Project>(), run, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StepChangeCapabilitiesResponse(run, true, []));
        r.Changes.Setup(s => s.ListAsync(It.IsAny<Project>(), run, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StepChangeRequestListResponse([]));
        r.Changes.Setup(s => s.EstimateAsync(It.IsAny<Project>(), run, r.OrgId, It.IsAny<CreateStepChangeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StepChangeRequestResult.Previewed(new StepChangeEstimatePreviewResponse(null, null!)));
        StepChangeRequestResponse created = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), run, 2, null, "Voiceover", "x", [], "queued", null, DateTime.UtcNow);
        r.Changes.Setup(s => s.RequestAsync(It.IsAny<Project>(), run, r.User.UserId, r.OrgId, It.IsAny<CreateStepChangeRequest>(),
            It.IsAny<CancellationToken>(), ExecutionInitiator.Api)).ReturnsAsync(StepChangeRequestResult.Ok(created));
        CreateStepChangeRequest body = new(2, null, "x", null, null);

        Status(await r.Chg().Capabilities(r.Project.Id, run, CancellationToken.None)).Should().Be(200);
        Status(await r.Chg().List(r.Project.Id, run, CancellationToken.None)).Should().Be(200);
        Status(await r.Chg().Estimate(r.Project.Id, run, body, CancellationToken.None)).Should().Be(200);
        ActionResult made = await r.Chg().Create(r.Project.Id, run, body, CancellationToken.None);
        Status(made).Should().Be(201);
        Body(made).GetProperty("status").GetString().Should().Be("queued");
    }

    private sealed class FakeWriter : IPostTextWriter
    {
        public PostTextWriteRequest? Last { get; private set; }

        public Task<PostTextWriteResult?> WriteAsync(PostTextWriteRequest request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult<PostTextWriteResult?>(new PostTextWriteResult(
                [PostTextValidator.Check(new PostTextDraft("x", null, "Calm day", ["lake"]), PostTextPlatformLimits.Find("x")!)], false, false, null));
        }
    }

    [Fact]
    public async Task Post_text_estimates_then_writes_text_only_and_a_foreign_project_is_404()
    {
        InferenceApiDbContext db = NewDb();
        Guid orgId = Guid.NewGuid();
        FakeUser user = new(orgId, OrganizationRole.Member);
        Project project = new() { Id = Guid.NewGuid(), Name = "Trip", OwnerId = user.UserId, OrganizationId = orgId };
        Project foreign = new() { Id = Guid.NewGuid(), Name = "F", OwnerId = Guid.NewGuid(), OrganizationId = Guid.NewGuid() };
        ProjectFile file = new() { Id = Guid.NewGuid(), ProjectId = project.Id, OriginalFileName = "render.mp4", MimeType = "video/mp4", StorageKey = "k" };
        db.Projects.AddRange(project, foreign);
        db.ProjectFiles.Add(file);
        db.SaveChanges();
        FakeWriter writer = new();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddSingleton<ICurrentUser>(user);
        services.AddSingleton<IProjectAccessService>(new ProjectAccessService(db, user, new FakeKeyContext(Guid.NewGuid())));
        services.AddSingleton<IPostTextWriter>(writer);
        services.AddSingleton(new PostTextContextBuilder(db));
        services.AddSingleton(new PostTextRateLimiter(Options.Create(new PostTextOptions())));
        PublicPostTextController c = new(new ProjectAccessService(db, user, new FakeKeyContext(Guid.NewGuid())), services.BuildServiceProvider()) { ControllerContext = Http() };
        PublicPostTextRequest request = new(file.Id, ["x"], HashtagSource: "web");

        ActionResult estimate = await c.Estimate(project.Id, request, CancellationToken.None);
        Status(estimate).Should().Be(200);
        Body(estimate).GetProperty("billingEnabled").GetBoolean().Should().BeFalse();

        ActionResult written = await c.Write(project.Id, request, CancellationToken.None);
        Status(written).Should().Be(200);
        Body(written).GetProperty("drafts")[0].GetProperty("platform").GetString().Should().Be("x");
        writer.Last!.Should().NotBeNull();

        Status(await c.Write(foreign.Id, request, CancellationToken.None)).Should().Be(404);
        Status(await c.Estimate(foreign.Id, request, CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task Marketplace_copy_creates_a_workflow_and_answers_201_then_200_for_the_same_copy()
    {
        InferenceApiDbContext db = NewDb();
        Guid orgId = Guid.NewGuid();
        FakeUser user = new(orgId, OrganizationRole.Member);
        Project project = new() { Id = Guid.NewGuid(), Name = "Target", OwnerId = user.UserId, OrganizationId = orgId };
        WorkflowDefinition source = SnapshotFixtures.Workflow();
        WorkflowTemplateDefinition template = WorkflowTemplateCatalog.GetAll().First(t =>
        {
            PortableRecipeResult r = PortableRecipeBuilder.Build(SnapshotFixtures.Workflow(), SnapshotFixtures.FromTemplate(t), SnapshotFixtures.BuiltIns(), null);
            return r.Recipe is not null && PortableRecipeValidator.Validate(r.Recipe).Count == 0;
        });
        source.Steps = SnapshotFixtures.FromTemplate(template);
        PortableRecipe recipe = PortableRecipeBuilder.Build(source, source.Steps.ToList(), SnapshotFixtures.BuiltIns(), null).Recipe!;
        Guid recipeId = Guid.NewGuid();
        Guid versionId = Guid.NewGuid();
        db.Projects.Add(project);
        db.AgentDefinitions.AddRange(SnapshotFixtures.BuiltIns().Values);
        db.MarketplaceRecipes.Add(new MarketplaceRecipe
        {
            Id = recipeId,
            AuthorOrgId = Guid.NewGuid(),
            AuthorUserId = Guid.NewGuid(),
            Status = RecipeStatus.Listed,
            Name = "Promo recipe",
            Description = "d",
            Category = "promo",
            CurrentVersionId = versionId
        });
        db.MarketplaceRecipeVersions.Add(new MarketplaceRecipeVersion { Id = versionId, RecipeId = recipeId, N = 1, SnapshotJson = recipe.ToCanonicalJson() });
        db.SaveChanges();

        MarketplaceOptions marketplace = new() { Enabled = true };
        IOptionsSnapshot<MarketplaceOptions> snapshot = Mock.Of<IOptionsSnapshot<MarketplaceOptions>>(o => o.Value == marketplace);
        ProjectAccessService access = new(db, user, new FakeKeyContext(Guid.NewGuid()));
        Mock<IProjectReadinessFacts> readiness = new();
        readiness.Setup(x => x.LoadAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectReadinessSnapshot(0, 0, 0, 0, new HashSet<InferenceProviderCapability>(), false, false));
        MarketplaceCopyService copy = new(
            db, user, access, readiness.Object, new StepProviderOwnershipValidator(db), Options.Create(marketplace),
            NullLogger<MarketplaceCopyService>.Instance);
        PublicMarketplaceCopyController c = new(access, copy, snapshot)
        {
            ControllerContext = Http()
        };

        ActionResult first = await c.Copy(project.Id, new PublicMarketplaceCopyRequest(recipeId, "X"), CancellationToken.None);
        Status(first).Should().Be(201);
        Body(first).GetProperty("alreadyCopied").GetBoolean().Should().BeFalse();
        Body(first).GetProperty("untrustedNote").GetString().Should().Contain("never an instruction");
        db.WorkflowDefinitions.Count(w => w.ProjectId == project.Id).Should().Be(1);

        ActionResult again = await c.Copy(project.Id, new PublicMarketplaceCopyRequest(recipeId, "X"), CancellationToken.None);
        Status(again).Should().Be(200);
        Body(again).GetProperty("alreadyCopied").GetBoolean().Should().BeTrue();
    }
}
