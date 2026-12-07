using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Moq;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.DesignSystems;
using ReelBolt.Inference.Api.Services.Graphics;
using ReelBolt.Inference.Api.Agents.Tools;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicPicturesTests
{
    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public ProjectAccessService Access { get; }
        public Mock<IImageDocumentCommands> Commands { get; } = new();
        public Mock<IDesignSystemService> Design { get; } = new();
        public Mock<IPublicPictureToolRunner> Runner { get; } = new();
        public Mock<IGraphicDesignService> Graphics { get; } = new();

        public PublicPictureManagementController Management() => new(Access, Commands.Object, Runner.Object, Db);

        public PublicPictureOperationsController Operations() =>
            new(Access, Runner.Object, Commands.Object, Graphics.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };

        public void RunnerAnswers(string tool, string json) =>
            Runner.Setup(r => r.InvokeAsync(tool, It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((JsonObject)JsonNode.Parse(json)!);

        public Rig(Guid[]? allowedProjects = null)
        {
            Access = new ProjectAccessService(Db, new FakeUser(OrgId, OrganizationRole.Member, UserId), new FakeKeyContext(Guid.NewGuid(), allowedProjects));
        }

        public FakeUser CurrentUser => new(OrgId, OrganizationRole.Member, UserId);

        public Project AddProject(Guid? org = null, Guid? id = null)
        {
            Project p = new()
            {
                Id = id ?? Guid.NewGuid(),
                Name = "P",
                OwnerId = UserId,
                OrganizationId = org ?? OrgId,
                Status = ProjectStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(p);
            Db.SaveChanges();
            return p;
        }

        public PublicPictureDocumentsController Pictures() => new(Access, Commands.Object);

        public PublicDesignSystemController DesignSystem() =>
            new(Access, Design.Object, new FakeUser(OrgId, OrganizationRole.Member, UserId), Runner.Object);
    }

    private static T Value<T>(ActionResult r) => r.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<T>().Subject;

    private static int Status(ActionResult r) => r is ObjectResult o ? o.StatusCode ?? 200 : 200;

    private static string ErrorCode(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("error").GetProperty("code").GetString()!;

    [Theory]
    [InlineData(typeof(PublicPictureDocumentsController), "Create", "projects.write", "pictureDocuments.create")]
    [InlineData(typeof(PublicPictureDocumentsController), "Get", "projects.read", "pictureDocuments.get")]
    [InlineData(typeof(PublicPictureDocumentsController), "UpdateCanvas", "projects.write", "pictureDocuments.canvas.update")]
    [InlineData(typeof(PublicPictureDocumentsController), "AddTextLayer", "projects.write", "pictureDocuments.layers.addText")]
    [InlineData(typeof(PublicPictureDocumentsController), "EditLayer", "projects.write", "pictureDocuments.layers.edit")]
    [InlineData(typeof(PublicPictureDocumentsController), "DeleteLayer", "projects.write", "pictureDocuments.layers.delete")]
    [InlineData(typeof(PublicStylesController), "List", "projects.read", "styles.list")]
    [InlineData(typeof(PublicStylesController), "Save", "projects.write", "styles.save")]
    [InlineData(typeof(PublicDesignSystemController), "Get", "projects.read", "projects.designSystem.get")]
    [InlineData(typeof(PublicDesignSystemController), "ListChanges", "projects.read", "projects.designSystem.changes.list")]
    [InlineData(typeof(PublicDesignSystemController), "Decide", "projects.write", "projects.designSystem.changes.decide")]
    [InlineData(typeof(PublicDesignSystemController), "Save", "projects.write", "projects.designSystem.save")]
    [InlineData(typeof(PublicPictureOperationsController), "Tools", "projects.read", "pictureDocuments.tools")]
    [InlineData(typeof(PublicPictureOperationsController), "EstimateOperation", "runs.execute", "pictureDocuments.operations.quote")]
    [InlineData(typeof(PublicPictureOperationsController), "RunOperation", "runs.execute", "pictureDocuments.operations.run")]
    [InlineData(typeof(PublicPictureOperationsController), "EstimateGraphic", "runs.execute", "pictureDocuments.graphics.quote")]
    [InlineData(typeof(PublicPictureOperationsController), "CreateGraphic", "runs.execute", "pictureDocuments.graphics.create")]
    [InlineData(typeof(PublicPictureOperationsController), "GetGraphic", "projects.read", "pictureDocuments.graphics.get")]
    [InlineData(typeof(PublicPictureOperationsController), "Look", "runs.execute", "pictureDocuments.look")]
    [InlineData(typeof(PublicPictureOperationsController), "DeleteLayers", "projects.write", "pictureDocuments.layers.deleteMany")]
    [InlineData(typeof(PublicPictureOperationsController), "EstimateCutOut", "runs.execute", "pictureDocuments.subjects.quote")]
    [InlineData(typeof(PublicPictureOperationsController), "CutOutSubjects", "runs.execute", "pictureDocuments.subjects.cutOut")]
    [InlineData(typeof(PublicPictureManagementController), "List", "projects.read", "pictureDocuments.list")]
    [InlineData(typeof(PublicPictureManagementController), "Duplicate", "projects.write", "pictureDocuments.duplicate")]
    [InlineData(typeof(PublicPictureManagementController), "Delete", "projects.write", "pictureDocuments.delete")]
    [InlineData(typeof(PublicPictureManagementController), "AddLayerFromFile", "projects.write", "pictureDocuments.layers.addFromFile")]
    [InlineData(typeof(PublicPictureManagementController), "SetMatte", "projects.write", "pictureDocuments.layers.matte.set")]
    [InlineData(typeof(PublicPictureManagementController), "DeleteMatte", "projects.write", "pictureDocuments.layers.matte.delete")]
    [InlineData(typeof(PublicPictureManagementController), "CreateExport", "projects.write", "pictureDocuments.exports.create")]
    [InlineData(typeof(PublicPictureManagementController), "ListExports", "projects.read", "pictureDocuments.exports.list")]
    [InlineData(typeof(PublicPictureManagementController), "PictureUsage", "projects.read", "files.pictureUsage")]
    [InlineData(typeof(PublicPictureOperationsController), "ApplyOps", "projects.write", "pictureDocuments.ops.apply")]
    [InlineData(typeof(PublicPictureOperationsController), "Check", "projects.read", "pictureDocuments.check")]
    public void Each_route_has_its_scope_operation_id_and_example(Type controller, string action, string scope, string operationId)
    {
        MethodInfo m = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        m.GetCustomAttributes<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Should().Equal(scope);
        m.GetCustomAttribute<PublicOperationIdAttribute>()!.OperationId.Should().Be(operationId);
        if (m.Name != "LayerImage")
            m.GetCustomAttribute<PublicApiExampleAttribute>().Should().NotBeNull();
    }

    [Fact]
    public async Task Create_opens_a_blank_picture_and_a_foreign_project_is_404_without_calling_the_editor()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Guid docId = Guid.NewGuid();
        EditImageDocumentDto dto = new(docId, p.Id, "T", null, 1, DateTime.UtcNow, DateTime.UtcNow, [], 1280, 720, "#000000");
        rig.Commands.Setup(c => c.CreateDocumentAsync(p.Id, It.IsAny<CreateEditImageDocumentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImageCommandOutcome(200, JsonSerializer.SerializeToElement(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web))));

        ActionResult ok = await rig.Pictures().Create(p.Id, new PublicCreatePictureDocumentRequest(null, "T", 1280, 720, "#000000"), CancellationToken.None);
        Status(ok).Should().Be(201);

        Project foreign = rig.AddProject(Guid.NewGuid());
        ActionResult denied = await rig.Pictures().Create(foreign.Id, new PublicCreatePictureDocumentRequest(null, "T", 1, 1, null), CancellationToken.None);
        Status(denied).Should().Be(404);
        rig.Commands.Verify(c => c.CreateDocumentAsync(foreign.Id, It.IsAny<CreateEditImageDocumentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_editor_refusal_keeps_its_status_and_code()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.Commands.Setup(c => c.DeleteLayerAsync(p.Id, It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImageCommandOutcome(409, JsonSerializer.SerializeToElement(new { code = "LAYER_LOCKED", message = "locked" })));

        ActionResult r = await rig.Pictures().DeleteLayer(p.Id, Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);
        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be("LAYER_LOCKED");
    }

    [Fact]
    public async Task Approving_a_design_change_over_the_api_is_refused_by_name_and_never_reaches_the_service()
    {
        Rig rig = new();
        Project p = rig.AddProject();

        ActionResult r = await rig.DesignSystem().Decide(p.Id, Guid.NewGuid(), new PublicDecideDesignChangeRequest("approve", null), CancellationToken.None);

        Status(r).Should().Be(403);
        ErrorCode(r).Should().Be(PublicDesignSystemController.HumanApprovalRequiredCode);
        rig.Design.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Rejecting_a_design_change_goes_through_the_service_and_a_foreign_project_is_404()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.Design.Setup(d => d.RejectProposalAsync(p.Id, It.IsAny<Guid>(), rig.UserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesignSystemProposalResult(DesignSystemProposalDecisionStatus.NotPending));

        ActionResult r = await rig.DesignSystem().Decide(p.Id, Guid.NewGuid(), new PublicDecideDesignChangeRequest("reject", null), CancellationToken.None);
        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be(PublicDesignSystemController.ChangeNotPendingCode);

        Project foreign = rig.AddProject(Guid.NewGuid());
        Status(await rig.DesignSystem().Decide(foreign.Id, Guid.NewGuid(), new PublicDecideDesignChangeRequest("reject", null), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task A_restricted_key_reaches_only_its_listed_project_on_picture_and_design_routes()
    {
        Guid listedId = Guid.NewGuid();
        Rig rig = new([listedId]);
        Project listed = rig.AddProject(id: listedId);
        Project other = rig.AddProject();
        rig.Design.Setup(d => d.GetSummaryAsync(listed.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesignSystemsSummaryResponse(null, null));
        rig.Design.Setup(d => d.ListProposalsAsync(listed.Id, It.IsAny<string>(), It.IsAny<ReelBolt.Shared.DesignSystems.DesignProposalStatus?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        rig.Commands.Setup(c => c.GetDocumentAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImageCommandOutcome(404, null));

        Status(await rig.DesignSystem().Get(listed.Id, null, CancellationToken.None)).Should().Be(200);
        Status(await rig.DesignSystem().Get(other.Id, null, CancellationToken.None)).Should().Be(404);
        Status(await rig.DesignSystem().ListChanges(listed.Id, null, CancellationToken.None)).Should().Be(200);
        Status(await rig.DesignSystem().ListChanges(other.Id, null, CancellationToken.None)).Should().Be(404);
        Status(await rig.DesignSystem().Decide(other.Id, Guid.NewGuid(), new PublicDecideDesignChangeRequest("reject", null), CancellationToken.None)).Should().Be(404);
        Status(await rig.Pictures().Get(other.Id, Guid.NewGuid(), CancellationToken.None)).Should().Be(404);
        Status(await rig.Pictures().AddTextLayer(other.Id, Guid.NewGuid(), new PublicAddTextLayerRequest(new PublicPictureText("x"), null, null, null), CancellationToken.None)).Should().Be(404);
        Status(await rig.Pictures().EditLayer(other.Id, Guid.NewGuid(), Guid.NewGuid(), new PublicEditPictureLayerRequest(null, null, 0.5, null, null, null, null, null, null, null, null), CancellationToken.None)).Should().Be(404);
        Status(await rig.Pictures().DeleteLayer(other.Id, Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None)).Should().Be(404);
        rig.Commands.Verify(c => c.DeleteLayerAsync(other.Id, It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_restricted_key_lists_and_updates_only_styles_of_its_listed_projects()
    {
        Guid listedId = Guid.NewGuid();
        Rig rig = new([listedId]);
        Project listed = rig.AddProject(id: listedId);
        Project other = rig.AddProject();
        EditingStyle Add(string name, Guid? project)
        {
            EditingStyle style = new()
            {
                Id = Guid.NewGuid(),
                OwnerId = rig.UserId,
                ProjectId = project,
                Name = name,
                ConfigJson = "{}",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            rig.Db.EditingStyles.Add(style);
            rig.Db.SaveChanges();
            return style;
        }

        EditingStyle open = Add("open", null);
        EditingStyle inListed = Add("listed", listed.Id);
        EditingStyle inOther = Add("other", other.Id);
        PublicStylesController styles = new(rig.Db, rig.CurrentUser, rig.Access, new FakeKeyContext(Guid.NewGuid(), [listedId]));

        ActionResult list = await styles.List(null, CancellationToken.None);
        PublicStylesListView view = (PublicStylesListView)((OkObjectResult)list).Value!;
        view.Styles.Select(s => s.Id).Should().BeEquivalentTo([open.Id.ToString("D"), inListed.Id.ToString("D")]);

        ActionResult foreign = await styles.Save(new PublicSaveStyleRequest(inOther.Id.ToString("D"), "renamed", null, listed.Id.ToString("D"), new ReelBolt.Shared.Styles.StyleConfig(Notes: "x")), CancellationToken.None);
        Status(foreign).Should().Be(404);
        rig.Db.EditingStyles.Single(s => s.Id == inOther.Id).Name.Should().Be("other");

        Status(await styles.Save(new PublicSaveStyleRequest(open.Id.ToString("D"), "renamed", null, listed.Id.ToString("D"), new ReelBolt.Shared.Styles.StyleConfig(Notes: "x")), CancellationToken.None)).Should().Be(404);
        rig.Db.EditingStyles.Single(s => s.Id == open.Id).Name.Should().Be("open");

        PublicStylesController unrestricted = new(rig.Db, rig.CurrentUser, rig.Access, new FakeKeyContext(Guid.NewGuid()));
        Status(await unrestricted.Save(new PublicSaveStyleRequest(open.Id.ToString("D"), "renamed", null, null, new ReelBolt.Shared.Styles.StyleConfig(Notes: "x")), CancellationToken.None)).Should().Be(200);

        Status(await styles.Save(new PublicSaveStyleRequest(inListed.Id.ToString("D"), "renamed", null, listed.Id.ToString("D"), new ReelBolt.Shared.Styles.StyleConfig(Notes: "x")), CancellationToken.None)).Should().Be(200);
    }

    [Fact]
    public void Every_built_picture_style_and_design_operation_has_its_map_name_as_operation_id()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !System.IO.Directory.Exists(System.IO.Path.Combine(dir, "docs")))
            dir = System.IO.Path.GetDirectoryName(dir);
        System.Text.Json.Nodes.JsonNode doc = System.Text.Json.Nodes.JsonNode.Parse(
            System.IO.File.ReadAllText(System.IO.Path.Combine(dir!, "docs", "public-api", "openapi-v1.json")))!;

        var rows = PublicApiToolMap.All
            .Where(m => m.Route is not null && (m.Entity is "pictureDocuments" or "styles" || m.Operation!.StartsWith("designSystem", StringComparison.Ordinal)))
            .ToList();
        rows.Should().NotBeEmpty();
        foreach (PublicApiToolMapping row in rows)
        {
            string[] parts = row.Route!.Split(' ', 2);
            string path = parts[1];
            string? id = doc["paths"]![path]?[parts[0].ToLowerInvariant()]?["operationId"]?.GetValue<string>();
            id.Should().Be($"{row.Entity}.{row.Operation}", row.Tool);
        }
    }

    private static readonly Guid Doc = Guid.NewGuid();

    private static PublicPictureOperationRequest Op(string? token) =>
        new("erase", null, null, new PublicPictureArea(0.1, 0.1, 0.4, 0.4), null, null, null, null, null, null, null, null, null, null, token);

    [Fact]
    public async Task A_run_without_an_estimate_token_is_refused_and_never_reaches_the_tool()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ActionResult r = await rig.Operations().RunOperation(p.Id, Doc, Op(null), CancellationToken.None);
        Status(r).Should().Be(400);
        ErrorCode(r).Should().Be(PublicPictureOperationsController.EstimateRequiredCode);
        rig.Runner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_cut_out_without_an_estimate_token_is_refused_and_never_reaches_the_tool()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        PublicCutOutRequest request = new("the car", null, [new PublicCutOutPoint(4, 5, 1)], null, null, null, null);

        ActionResult r = await rig.Operations().CutOutSubjects(p.Id, Doc, request, CancellationToken.None);

        Status(r).Should().Be(400);
        ErrorCode(r).Should().Be(PublicPictureOperationsController.EstimateRequiredCode);
        rig.Runner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_cut_out_quote_and_run_carry_the_prompts_and_the_token_to_the_tool()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposeCutOutPictureSubject", """{"summary":"Cut a subject out","confirmationToken":"tok","paid":true,"estimatedCost":{"credits":0.3,"note":"About 0.3 credits"}}""");
        rig.RunnerAnswers("ApplyCutOutPictureSubject", """{"applied":true,"summary":"cut 1 subject layer out of \"Photo\"","layers":[{"name":"car","layerId":"c1"}]}""");
        PublicCutOutRequest quote = new("the car", null, [new PublicCutOutPoint(4, 5, 1)], [new PublicCutOutBox(1, 1, 9, 9)], null, null, null);

        PublicOperationEstimateView estimate = (PublicOperationEstimateView)((OkObjectResult)await rig.Operations().EstimateCutOut(p.Id, Doc, quote, CancellationToken.None)).Value!;
        estimate.EstimateToken.Should().Be("tok");

        PublicOperationResultView run = (PublicOperationResultView)((OkObjectResult)await rig.Operations().CutOutSubjects(p.Id, Doc, quote with { EstimateToken = "tok" }, CancellationToken.None)).Value!;
        run.LayerIds.Should().Equal("c1");
        rig.Runner.Verify(r => r.InvokeAsync("ApplyCutOutPictureSubject", p.Id, Doc,
            It.Is<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(a => (string?)a["confirmationToken"] == "tok" && (string?)a["prompt"] == "the car"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_matte_with_a_bad_file_id_is_400_and_a_foreign_project_is_404_on_every_write_route()
    {
        Rig rig = new();
        Project mine = rig.AddProject();
        Project foreign = rig.AddProject(org: Guid.NewGuid());

        Status(await rig.Management().SetMatte(mine.Id, Doc, Guid.NewGuid(), new PublicSetMatteRequest("not-a-guid"), CancellationToken.None)).Should().Be(400);
        Status(await rig.Management().SetMatte(foreign.Id, Doc, Guid.NewGuid(), new PublicSetMatteRequest(Guid.NewGuid().ToString()), CancellationToken.None)).Should().Be(404);
        Status(await rig.Management().Duplicate(foreign.Id, Doc, CancellationToken.None)).Should().Be(404);
        Status(await rig.Management().Delete(foreign.Id, Doc, CancellationToken.None)).Should().Be(404);
        rig.Runner.VerifyNoOtherCalls();
        rig.Commands.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_picture_list_pages_by_limit_and_cursor_without_dropping_or_repeating()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        DateTime now = DateTime.UtcNow;
        rig.Commands.Setup(c => c.ListDocumentsAsync(p.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(200,
            JsonSerializer.SerializeToElement(Enumerable.Range(0, 5).Select(i => new EditImageDocumentSummaryDto(Guid.NewGuid(), $"P{i}", null, 1, 2, now, now.AddMinutes(-i))).ToList(), new JsonSerializerOptions(JsonSerializerDefaults.Web))));

        PublicApiPage<PublicPictureSummaryView> first = (PublicApiPage<PublicPictureSummaryView>)((OkObjectResult)await rig.Management().List(p.Id, 2, null, CancellationToken.None)).Value!;
        PublicApiPage<PublicPictureSummaryView> second = (PublicApiPage<PublicPictureSummaryView>)((OkObjectResult)await rig.Management().List(p.Id, 2, first.NextCursor, CancellationToken.None)).Value!;
        PublicApiPage<PublicPictureSummaryView> third = (PublicApiPage<PublicPictureSummaryView>)((OkObjectResult)await rig.Management().List(p.Id, 2, second.NextCursor, CancellationToken.None)).Value!;

        first.Data.Select(d => d.Name).Should().Equal("P0", "P1");
        second.Data.Select(d => d.Name).Should().Equal("P2", "P3");
        third.Data.Select(d => d.Name).Should().Equal("P4");
        third.NextCursor.Should().BeNull();
        Status(await rig.Management().List(p.Id, 2, "garbage", CancellationToken.None)).Should().Be(400);
    }

    [Fact]
    public async Task The_export_list_pages_and_leaves_out_the_id_of_a_quarantined_export_file()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        ProjectFile ok = new() { Id = Guid.NewGuid(), ProjectId = p.Id, OriginalFileName = "a.png", StorageKey = "k1", MimeType = "image/png", CsamStatus = CsamScanStatus.Clean };
        ProjectFile bad = new() { Id = Guid.NewGuid(), ProjectId = p.Id, OriginalFileName = "b.png", StorageKey = "k2", MimeType = "image/png", CsamStatus = CsamScanStatus.Quarantined };
        rig.Db.ProjectFiles.AddRange(ok, bad);
        rig.Db.SaveChanges();
        DateTime now = DateTime.UtcNow;
        rig.Commands.Setup(c => c.ListExportsAsync(p.Id, Doc, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(200,
            JsonSerializer.SerializeToElement(new[]
            {
                new EditImageExportDto(Guid.NewGuid(), Doc, ok.Id, null, 10, 10, 1, now),
                new EditImageExportDto(Guid.NewGuid(), Doc, bad.Id, null, 10, 10, 1, now.AddMinutes(-1)),
                new EditImageExportDto(Guid.NewGuid(), Doc, null, null, 10, 10, 1, now.AddMinutes(-2))
            }.ToList(), new JsonSerializerOptions(JsonSerializerDefaults.Web))));

        PublicApiPage<PublicPictureExportView> page = (PublicApiPage<PublicPictureExportView>)((OkObjectResult)await rig.Management().ListExports(p.Id, Doc, 2, null, CancellationToken.None)).Value!;

        page.Data.Select(e => e.FileId).Should().Equal(ok.Id.ToString("D"), null);
        page.NextCursor.Should().NotBeNull();
    }

    [Fact]
    public async Task An_export_runs_the_propose_and_apply_pair_and_answers_with_the_recorded_file()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposeExportPicture", """{"summary":"Record it","confirmationToken":"tok"}""");
        rig.RunnerAnswers("ApplyExportPicture", """{"applied":true,"summary":"recorded an export of \"Thumb\"","file":"thumb.png","fileId":"f1","width":20,"height":10}""");

        ActionResult r = await rig.Management().CreateExport(p.Id, Doc, new PublicCreateExportRequest(Guid.NewGuid().ToString(), "thumb.png"), CancellationToken.None);

        Status(r).Should().Be(201);
        PublicCreatedExportView view = (PublicCreatedExportView)((ObjectResult)r).Value!;
        view.File.Should().Be("thumb.png");
        view.Width.Should().Be(20);
    }

    [Theory]
    [InlineData("""{"error":"not enough credits","code":"INSUFFICIENT_CREDITS"}""", 402, "INSUFFICIENT_CREDITS")]
    [InlineData("""{"error":"x","code":"media_egress_not_allowed"}""", 403, "MEDIA_EGRESS_NOT_ALLOWED")]
    [InlineData("""{"error":"This project has not allowed sending the pictures of its avatars and objects to the AI picture service yet.","code":"media_egress_not_allowed"}""", 403, "MEDIA_EGRESS_NOT_ALLOWED")]
    [InlineData("""{"error":"stale confirmationToken, re-propose and try again"}""", 409, "ESTIMATE_STALE")]
    [InlineData("""{"error":"picture not found"}""", 404, "not_found")]
    [InlineData("""{"error":"gate down","code":"GATE_UNAVAILABLE"}""", 503, "GATE_UNAVAILABLE")]
    public async Task A_paid_operation_refusal_keeps_its_status_and_named_code(string toolAnswer, int status, string code)
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ApplyRunPictureTool", toolAnswer);
        ActionResult r = await rig.Operations().RunOperation(p.Id, Doc, Op("token"), CancellationToken.None);
        Status(r).Should().Be(status);
        ErrorCode(r).Should().Be(code);
    }

    [Fact]
    public async Task The_estimate_states_the_credits_and_a_run_sends_the_token_as_the_confirmation()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposeRunPictureTool", """{"summary":"Run erase","confirmationToken":"tok","paid":true,"estimatedCost":{"credits":0.5,"note":"About 0.5 credits"}}""");
        rig.RunnerAnswers("ApplyRunPictureTool", """{"applied":true,"summary":"ran erase","layerIds":["a"]}""");

        PublicOperationEstimateView estimate = (PublicOperationEstimateView)((OkObjectResult)await rig.Operations().EstimateOperation(p.Id, Doc, Op(null), CancellationToken.None)).Value!;
        estimate.EstimatedCost.Credits.Should().Be(0.5);
        estimate.EstimateToken.Should().Be("tok");

        Status(await rig.Operations().RunOperation(p.Id, Doc, Op("tok"), CancellationToken.None)).Should().Be(200);
        rig.Runner.Verify(r => r.InvokeAsync("ApplyRunPictureTool", p.Id, Doc,
            It.Is<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(a => (string?)a["confirmationToken"] == "tok"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("""{"error":"slow down","code":"GRAPHIC_RATE_LIMITED","details":{"retryAfterSeconds":30}}""", 429, "GRAPHIC_RATE_LIMITED")]
    [InlineData("""{"error":"not revisable","code":"GRAPHIC_NOT_REVISABLE"}""", 409, "GRAPHIC_NOT_REVISABLE")]
    [InlineData("""{"error":"no credits","code":"INSUFFICIENT_CREDITS"}""", 402, "INSUFFICIENT_CREDITS")]
    public async Task A_graphic_request_keeps_the_apps_refusal_codes(string toolAnswer, int status, string code)
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ApplyDesignGraphic", toolAnswer);
        ActionResult r = await rig.Operations().CreateGraphic(p.Id, Doc, new PublicGraphicRequest("SALE", null, null, null, null, "tok"), CancellationToken.None);
        Status(r).Should().Be(status);
        ErrorCode(r).Should().Be(code);
    }

    private static PublicApplyPictureOpsRequest OpsRequest(int? baseRevision = 3) =>
        new(baseRevision, [new PictureOp("editLayer", Layer: "Title", Opacity: 0.5)]);

    [Fact]
    public async Task A_batch_without_a_base_revision_or_steps_is_400_and_never_reaches_the_tool()
    {
        Rig rig = new();
        Project p = rig.AddProject();

        ActionResult noRevision = await rig.Operations().ApplyOps(p.Id, Doc, OpsRequest(null), CancellationToken.None);
        ActionResult noSteps = await rig.Operations().ApplyOps(p.Id, Doc, new PublicApplyPictureOpsRequest(3, []), CancellationToken.None);
        ActionResult noBody = await rig.Operations().ApplyOps(p.Id, Doc, null, CancellationToken.None);

        new[] { noRevision, noSteps, noBody }.Select(Status).Should().OnlyContain(s => s == 400);
        rig.Runner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_batch_on_a_foreign_project_or_a_missing_picture_is_404()
    {
        Rig rig = new();
        Project foreign = rig.AddProject(org: Guid.NewGuid());
        Status(await rig.Operations().ApplyOps(foreign.Id, Doc, OpsRequest(), CancellationToken.None)).Should().Be(404);
        Status(await rig.Operations().Check(foreign.Id, Doc, CancellationToken.None)).Should().Be(404);
        rig.Runner.VerifyNoOtherCalls();

        Project own = rig.AddProject();
        rig.RunnerAnswers("ProposePictureOps", """{"error":"picture not found"}""");
        ActionResult missing = await rig.Operations().ApplyOps(own.Id, Doc, OpsRequest(), CancellationToken.None);
        Status(missing).Should().Be(404);
        ErrorCode(missing).Should().Be("not_found");
    }

    [Fact]
    public async Task A_stale_revision_is_409_with_its_named_code_and_a_refused_step_is_400()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposePictureOps", """{"error":"This picture is at revision 5, not 3.","code":"REVISION_CONFLICT","revision":5}""");
        ActionResult stale = await rig.Operations().ApplyOps(p.Id, Doc, OpsRequest(), CancellationToken.None);
        Status(stale).Should().Be(409);
        ErrorCode(stale).Should().Be("REVISION_CONFLICT");

        Rig refused = new();
        Project q = refused.AddProject();
        refused.RunnerAnswers("ProposePictureOps", """{"error":"Step 2 (editLayer): no layer is named \"Nope\". Nothing was changed."}""");
        ActionResult bad = await refused.Operations().ApplyOps(q.Id, Doc, OpsRequest(), CancellationToken.None);
        Status(bad).Should().Be(400);
        ErrorCode(bad).Should().Be("invalid_request");
    }

    [Fact]
    public async Task A_batch_runs_propose_then_apply_with_the_token_and_maps_the_receipt()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposePictureOps", """{"confirmationToken":"tok","summary":"apply 1 edit"}""");
        rig.RunnerAnswers("ApplyPictureOps", """{"applied":true,"summary":"applied 1 edit","revision":4,"previousRevision":3,"steps":[{"step":1,"op":"editLayer","layer":"Title","did":"changed opacity"}],"inverse":[{"op":"editLayer","layer":"Title","opacity":1}],"irreversible":["Logo"]}""");

        PublicApplyPictureOpsView view = (PublicApplyPictureOpsView)((OkObjectResult)await rig.Operations().ApplyOps(p.Id, Doc, OpsRequest(), CancellationToken.None)).Value!;

        view.Revision.Should().Be(4);
        view.PreviousRevision.Should().Be(3);
        view.Steps.Should().ContainSingle().Which.Should().Be(new PublicPictureOpStep(1, "editLayer", "Title", "changed opacity"));
        view.Inverse.Should().ContainSingle().Which.Opacity.Should().Be(1);
        view.Irreversible.Should().Equal("Logo");
        rig.Runner.Verify(r => r.InvokeAsync("ApplyPictureOps", p.Id, Doc,
            It.Is<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(a => (string?)a["confirmationToken"] == "tok" && (int?)a["baseRevision"] == 3), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_check_maps_the_findings_and_the_canvas()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("CheckPicture", """{"revision":4,"canvas":{"width":1280,"height":720,"background":"#101820"},"layerCount":3,"visibleLayerCount":2,"clean":false,"findings":[{"layer":"Title","issue":"tinyText","detail":"small"}],"findingsNotShown":0}""");

        PublicPictureCheckView view = (PublicPictureCheckView)((OkObjectResult)await rig.Operations().Check(p.Id, Doc, CancellationToken.None)).Value!;

        view.Revision.Should().Be(4);
        view.Canvas.Should().Be(new PublicPictureCheckCanvas(1280, 720, "#101820"));
        (view.LayerCount, view.VisibleLayerCount, view.Clean).Should().Be((3, 2, false));
        view.Findings.Should().ContainSingle().Which.Should().Be(new PublicPictureFinding("Title", "tinyText", "small"));
    }

    [Fact]
    public async Task A_look_that_cannot_be_paid_for_is_402_and_a_look_answers_with_the_text()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("LookAtPicture", """{"error":"out of credits","code":"INSUFFICIENT_CREDITS"}""");
        Status(await rig.Operations().Look(p.Id, Doc, new PublicLookRequest(null, "what?", null), CancellationToken.None)).Should().Be(402);

        Rig ok = new();
        Project q = ok.AddProject();
        ok.RunnerAnswers("LookAtPicture", """{"layerId":"l","layer":"Photo","model":"v","answer":"a desk","truncated":false}""");
        Status(await ok.Operations().Look(q.Id, Doc, new PublicLookRequest(null, "what?", null), CancellationToken.None)).Should().Be(200);
    }

    [Fact]
    public async Task Design_save_runs_propose_then_apply_and_a_tool_refusal_is_named()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("ProposeSaveDesignSystem", """{"summary":"s","confirmationToken":"t"}""");
        rig.RunnerAnswers("ApplySaveDesignSystem", """{"ok":true,"saved":true,"summary":"s","versionNumber":3,"state":"Draft"}""");
        ActionResult ok = await rig.DesignSystem().Save(p.Id, new PublicSaveDesignSystemRequest("#fff", null, null, null, null, null, null, null, null, null, null, null, null, null, null), CancellationToken.None);
        Status(ok).Should().Be(201);

        Rig stale = new();
        Project q = stale.AddProject();
        stale.RunnerAnswers("ProposeSaveDesignSystem", """{"error":"this project has no design system yet","code":"NO_DESIGN_SYSTEM"}""");
        ActionResult refused = await stale.DesignSystem().Save(q.Id, new PublicSaveDesignSystemRequest("#fff", null, null, null, null, null, null, null, null, null, null, null, null, null, null), CancellationToken.None);
        ErrorCode(refused).Should().Be("NO_DESIGN_SYSTEM");
    }

    [Fact]
    public async Task A_restricted_key_gets_404_on_every_new_picture_and_design_route_of_another_project()
    {
        Guid listedId = Guid.NewGuid();
        Rig rig = new([listedId]);
        rig.AddProject(id: listedId);
        Project other = rig.AddProject();
        PublicPictureOperationsController ops = rig.Operations();
        Guid layer = Guid.NewGuid();

        Status(await ops.Tools(other.Id, Doc, CancellationToken.None)).Should().Be(404);
        Status(await ops.EstimateOperation(other.Id, Doc, Op(null), CancellationToken.None)).Should().Be(404);
        Status(await ops.RunOperation(other.Id, Doc, Op("t"), CancellationToken.None)).Should().Be(404);
        Status(await ops.EstimateGraphic(other.Id, Doc, new PublicGraphicRequest("x", null, null, null, null, null), CancellationToken.None)).Should().Be(404);
        Status(await ops.CreateGraphic(other.Id, Doc, new PublicGraphicRequest("x", null, null, null, null, "t"), CancellationToken.None)).Should().Be(404);
        Status(await ops.GetGraphic(other.Id, Doc, Guid.NewGuid(), CancellationToken.None)).Should().Be(404);
        Status(await ops.Look(other.Id, Doc, new PublicLookRequest(null, null, null), CancellationToken.None)).Should().Be(404);
        Status(await ops.DeleteLayers(other.Id, Doc, new PublicDeletePictureLayersRequest([layer.ToString("D")]), CancellationToken.None)).Should().Be(404);
        Status((ActionResult)await ops.LayerImage(other.Id, Doc, layer, CancellationToken.None)).Should().Be(404);
        Status(await rig.DesignSystem().Save(other.Id, new PublicSaveDesignSystemRequest("#fff", null, null, null, null, null, null, null, null, null, null, null, null, null, null), CancellationToken.None)).Should().Be(404);
        rig.Runner.VerifyNoOtherCalls();
        rig.Graphics.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_public_tool_context_is_the_api_initiator_and_a_media_egress_grant_is_never_given()
    {
        AssistantToolContext context = PublicPictureToolRunner.ContextFor(Guid.NewGuid(), Guid.NewGuid(), Doc);
        context.Initiator.Should().Be(ExecutionInitiator.Api);
        context.Initiator.IsAutomation().Should().BeTrue();

        Rig rig = new();
        MediaEgressCall call = MediaEgressCall.FromTool(MediaEgressSurface.PictureOperation, context, context.ProjectId!.Value);
        (await new MediaEgressCallPermission(rig.Db).GrantorAsync(call, CancellationToken.None)).Should().BeNull();
        (await new MediaEgressCallPermission(rig.Db).GrantorAsync(
            MediaEgressCall.FromTool(MediaEgressSurface.PictureLook, context, context.ProjectId.Value), CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"error":"This project has avatars or objects and its media consent is not recorded, so I did not send the picture.","code":"media_egress_not_allowed"}""", 403, "MEDIA_EGRESS_NOT_ALLOWED")]
    [InlineData("""{"error":"gate down","code":"GATE_UNAVAILABLE"}""", 503, "GATE_UNAVAILABLE")]
    public async Task A_look_refusal_is_named_and_never_advises_a_connected_tool(string toolAnswer, int status, string code)
    {
        Rig rig = new();
        Project p = rig.AddProject();
        rig.RunnerAnswers("LookAtPicture", toolAnswer);
        ActionResult r = await rig.Operations().Look(p.Id, Doc, new PublicLookRequest(null, "what?", null), CancellationToken.None);
        Status(r).Should().Be(status);
        ErrorCode(r).Should().Be(code);
        JsonSerializer.Serialize(((ObjectResult)r).Value).Should().NotContain("connected tool").And.NotContain("MCP");
    }

    [Fact]
    public void A_layer_image_streams_with_the_safe_content_headers_and_range_support()
    {
        Microsoft.AspNetCore.Http.DefaultHttpContext http = new();
        FileStreamResult editor = new(new System.IO.MemoryStream([1, 2, 3]), "image/png");

        FileStreamResult shaped = (FileStreamResult)PublicPictureOperationsController.ShapeLayerImage(editor, http.Response);

        shaped.EnableRangeProcessing.Should().BeTrue();
        shaped.ContentType.Should().Be("image/png");
        http.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        http.Response.Headers["Content-Security-Policy"].ToString().Should().Contain("sandbox");
        http.Response.Headers["Cross-Origin-Resource-Policy"].ToString().Should().Be("same-origin");

        NotFoundResult missing = new();
        PublicPictureOperationsController.ShapeLayerImage(missing, http.Response).Should().BeSameAs(missing);
    }

    private static System.Text.Json.JsonElement Json(object value) =>
        JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task Every_picture_route_has_a_working_success_path()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Guid layerId = Guid.NewGuid();
        EditImageDocumentDto doc = new(Doc, p.Id, "T", null, 1, DateTime.UtcNow, DateTime.UtcNow,
            [new EditImageLayerDto(layerId, 1, "background", "Source", "Photo", null, "/x", null, "image/png", 10, 10, 1, new EditImageLayerTransformDto(), null, null, DateTime.UtcNow)], 100, 100, "#000000");
        ImageCommandOutcome docOutcome = new(200, Json(doc));
        ImageCommandOutcome layerOutcome = new(200, Json(doc.Layers[0]));
        rig.Commands.Setup(c => c.GetDocumentAsync(p.Id, Doc, It.IsAny<CancellationToken>())).ReturnsAsync(docOutcome);
        rig.Commands.Setup(c => c.UpdateDocumentAsync(p.Id, Doc, It.IsAny<UpdateEditImageDocumentRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(docOutcome);
        rig.Commands.Setup(c => c.CreateTextLayerAsync(p.Id, Doc, It.IsAny<CreateTextLayerRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(layerOutcome);
        rig.Commands.Setup(c => c.UpdateLayerAsync(p.Id, Doc, layerId, It.IsAny<UpdateEditImageLayerRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(layerOutcome);
        rig.Commands.Setup(c => c.DeleteLayerAsync(p.Id, Doc, layerId, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(204, null));
        rig.Commands.Setup(c => c.GetLayerImageAsync(p.Id, Doc, layerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FileStreamResult(new System.IO.MemoryStream([1, 2, 3]), "image/png"));
        rig.RunnerAnswers("ListPictureTools", """{"tools":[{"tool":"erase","what":"w","needs":"n","available":true,"estimatedCost":{"credits":0.5,"note":"n"}}],"note":"x"}""");
        rig.RunnerAnswers("ProposeDesignGraphic", """{"summary":"s","confirmationToken":"t","paid":true,"estimatedCost":{"credits":2}}""");
        rig.RunnerAnswers("ApplyDesignGraphic", """{"applied":true,"summary":"s","graphicId":"3e8a1f40-2b5c-4d77-8a10-9c4f2b6d7e01","status":"Queued"}""");
        Guid graphicId = Guid.NewGuid();
        rig.Graphics.Setup(g => g.GetAsync(It.IsAny<Project>(), Doc, graphicId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ImageGraphicJobDto(graphicId, Doc, Guid.NewGuid(), Guid.NewGuid(), "Completed", "SALE", 10, 10, "top", new ImageGraphicRegionDto(0, 0, 1, 1), null, null, null, null, null, DateTime.UtcNow, null));
        PublicPictureDocumentsController pictures = rig.Pictures();
        PublicPictureOperationsController ops = rig.Operations();

        ActionResult got = await pictures.Get(p.Id, Doc, CancellationToken.None);
        Status(got).Should().Be(200);
        PublicPictureDocumentView gotView = Value<PublicPictureDocumentView>(got);
        gotView.Id.Should().Be(Doc.ToString("D"));
        gotView.Layers.Select(l => l.Id).Should().Equal(layerId.ToString("D"));
        Status(await pictures.UpdateCanvas(p.Id, Doc, new PublicChangePictureCanvasRequest(null, 100, 100, null, null), CancellationToken.None)).Should().Be(200);
        Status(await pictures.AddTextLayer(p.Id, Doc, new PublicAddTextLayerRequest(new PublicPictureText("hi"), null, null, null), CancellationToken.None)).Should().Be(201);
        Status(await pictures.EditLayer(p.Id, Doc, layerId, new PublicEditPictureLayerRequest(null, null, 0.5, null, null, null, null, null, null, null, null), CancellationToken.None)).Should().Be(200);
        ActionResult deleted = await pictures.DeleteLayer(p.Id, Doc, layerId, CancellationToken.None);
        Status(deleted).Should().Be(200);
        Value<PublicDeletedPictureLayerView>(deleted).Should().Be(new PublicDeletedPictureLayerView(layerId.ToString("D"), true));
        ActionResult tools = await ops.Tools(p.Id, Doc, CancellationToken.None);
        Status(tools).Should().Be(200);
        Value<PublicPictureToolsView>(tools).Tools.Select(t => t.Tool).Should().Equal("erase");
        Status(await ops.EstimateGraphic(p.Id, Doc, new PublicGraphicRequest("SALE", null, null, null, null, null), CancellationToken.None)).Should().Be(200);
        Status(await ops.CreateGraphic(p.Id, Doc, new PublicGraphicRequest("SALE", null, null, null, null, "t"), CancellationToken.None)).Should().Be(202);
        ActionResult graphic = await ops.GetGraphic(p.Id, Doc, graphicId, CancellationToken.None);
        Status(graphic).Should().Be(200);
        PublicGraphicJobView job = Value<PublicGraphicJobView>(graphic);
        job.Id.Should().Be(graphicId.ToString("D"));
        job.Description.Should().Be("SALE");
        ActionResult deletedMany = await ops.DeleteLayers(p.Id, Doc, new PublicDeletePictureLayersRequest([layerId.ToString("D")]), CancellationToken.None);
        Status(deletedMany).Should().Be(200);
        Value<PublicDeletePictureLayersView>(deletedMany).Deleted.Should().Equal(layerId.ToString("D"));
        IActionResult image = await ops.LayerImage(p.Id, Doc, layerId, CancellationToken.None);
        image.Should().BeOfType<FileStreamResult>().Which.EnableRangeProcessing.Should().BeTrue();
        ops.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");

        Guid change = Guid.NewGuid();
        rig.Design.Setup(d => d.RejectProposalAsync(p.Id, change, rig.UserId, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DesignSystemProposalResult(DesignSystemProposalDecisionStatus.Ok,
                new ProposalResponse(change, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "import", 0.1, new JsonObject(), "Rejected", "d", rig.UserId, DateTime.UtcNow, null, DateTime.UtcNow)));
        Status(await rig.DesignSystem().Decide(p.Id, change, new PublicDecideDesignChangeRequest("reject", null), CancellationToken.None)).Should().Be(200);
    }

    [Fact]
    public async Task A_restricted_key_creates_styles_only_inside_its_listed_projects_and_cannot_unpin()
    {
        Guid listedId = Guid.NewGuid();
        Rig rig = new([listedId]);
        Project listed = rig.AddProject(id: listedId);
        Project other = rig.AddProject();
        ReelBolt.Shared.Styles.StyleConfig config = new(Notes: "x");
        PublicStylesController styles = new(rig.Db, rig.CurrentUser, rig.Access, new FakeKeyContext(Guid.NewGuid(), [listedId]));

        Status(await styles.Save(new PublicSaveStyleRequest(null, "unpinned", null, null, config), CancellationToken.None)).Should().Be(400);
        Status(await styles.Save(new PublicSaveStyleRequest(null, "elsewhere", null, other.Id.ToString("D"), config), CancellationToken.None)).Should().Be(404);
        rig.Db.EditingStyles.Should().BeEmpty();

        ActionResult created = await styles.Save(new PublicSaveStyleRequest(null, "inside", null, listed.Id.ToString("D"), config), CancellationToken.None);
        Status(created).Should().BeInRange(200, 201);
        EditingStyle saved = rig.Db.EditingStyles.Single();
        saved.ProjectId.Should().Be(listed.Id);

        Status(await styles.Save(new PublicSaveStyleRequest(saved.Id.ToString("D"), "inside", null, null, config), CancellationToken.None)).Should().Be(400);
        rig.Db.EditingStyles.Single().ProjectId.Should().Be(listed.Id);
    }

    [Fact]
    public async Task A_canvas_change_returns_the_new_size_and_passes_width_and_height_in_order()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        EditImageDocumentDto doc = new(Doc, p.Id, "T", null, 2, DateTime.UtcNow, DateTime.UtcNow, [], 640, 480, "#112233");
        UpdateEditImageDocumentRequest? sent = null;
        rig.Commands.Setup(c => c.UpdateDocumentAsync(p.Id, Doc, It.IsAny<UpdateEditImageDocumentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, UpdateEditImageDocumentRequest, CancellationToken>((_, _, r, _) => sent = r)
            .ReturnsAsync(new ImageCommandOutcome(200, Json(doc)));

        ActionResult result = await rig.Pictures().UpdateCanvas(p.Id, Doc, new PublicChangePictureCanvasRequest("T", 640, 480, "#112233", 1), CancellationToken.None);

        sent.Should().NotBeNull();
        sent!.CanvasWidth.Should().Be(640);
        sent.CanvasHeight.Should().Be(480);
        sent.BackgroundColor.Should().Be("#112233");
        sent.BaseRevision.Should().Be(1);
        PublicPictureDocumentView view = (PublicPictureDocumentView)((OkObjectResult)result).Value!;
        view.CanvasWidth.Should().Be(640);
        view.CanvasHeight.Should().Be(480);
        view.Revision.Should().Be(2);
        view.ProjectId.Should().Be(p.Id.ToString("D"));
    }

    [Fact]
    public async Task A_text_layer_and_a_layer_edit_pass_their_arguments_on_and_return_the_layer()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Guid layerId = Guid.NewGuid();
        EditImageLayerDto layer = new(layerId, 1, "title", "Headline", "Text", null, "/x", null, "image/png", 10, 10, 0.5, new EditImageLayerTransformDto(), null, null, DateTime.UtcNow);
        CreateTextLayerRequest? created = null;
        UpdateEditImageLayerRequest? edited = null;
        rig.Commands.Setup(c => c.CreateTextLayerAsync(p.Id, Doc, It.IsAny<CreateTextLayerRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, CreateTextLayerRequest, CancellationToken>((_, _, r, _) => created = r)
            .ReturnsAsync(new ImageCommandOutcome(200, Json(layer)));
        rig.Commands.Setup(c => c.UpdateLayerAsync(p.Id, Doc, layerId, It.IsAny<UpdateEditImageLayerRequest>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid, Guid, UpdateEditImageLayerRequest, CancellationToken>((_, _, _, r, _) => edited = r)
            .ReturnsAsync(new ImageCommandOutcome(200, Json(layer)));
        PublicPictureDocumentsController pictures = rig.Pictures();

        ActionResult add = await pictures.AddTextLayer(p.Id, Doc, new PublicAddTextLayerRequest(new PublicPictureText("hi"), null, "title", "Headline"), CancellationToken.None);
        ActionResult edit = await pictures.EditLayer(p.Id, Doc, layerId, new PublicEditPictureLayerRequest(null, null, 0.5, null, null, null, null, null, null, null, null), CancellationToken.None);

        created.Should().NotBeNull();
        created!.Role.Should().Be("title");
        created.Label.Should().Be("Headline");
        edited.Should().NotBeNull();
        edited!.Opacity.Should().Be(0.5);
        ((PublicPictureLayerView)((ObjectResult)add).Value!).Id.Should().Be(layerId.ToString("D"));
        ((PublicPictureLayerView)((ObjectResult)edit).Value!).Opacity.Should().Be(0.5);
    }

    [Fact]
    public async Task A_batch_delete_that_fails_midway_names_the_layers_already_deleted()
    {
        Rig rig = new();
        Project p = rig.AddProject();
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        EditImageDocumentDto doc = new(Doc, p.Id, "T", null, 1, DateTime.UtcNow, DateTime.UtcNow,
            new[] { first, second }.Select(id => new EditImageLayerDto(id, 1, "overlay", "Text", "L", null, "/x", null, "image/png", 1, 1, 1, new EditImageLayerTransformDto(), null, null, DateTime.UtcNow)).ToList(), null, null, null);
        rig.Commands.Setup(c => c.GetDocumentAsync(p.Id, Doc, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(200, Json(doc)));
        rig.Commands.Setup(c => c.DeleteLayerAsync(p.Id, Doc, first, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(204, null));
        rig.Commands.Setup(c => c.DeleteLayerAsync(p.Id, Doc, second, It.IsAny<CancellationToken>())).ReturnsAsync(new ImageCommandOutcome(409, Json(new { code = "LAYER_LOCKED", message = "locked" })));

        ActionResult r = await rig.Operations().DeleteLayers(p.Id, Doc, new PublicDeletePictureLayersRequest([first.ToString("D"), second.ToString("D")]), CancellationToken.None);

        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be("LAYER_LOCKED");
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value).GetProperty("error").GetProperty("deleted")[0].GetString().Should().Be(first.ToString("D"));
    }
}
