using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

/// <summary>T-004: the timeline action routes answer through the shared tools with the app's refusals as named codes.</summary>
public class PublicTimelineActionsTests
{
    private sealed class Rig
    {
        public InferenceApiDbContext Db { get; } = NewDb();
        public Guid OrgId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public Mock<IPublicToolInvoker> Tools { get; } = new();
        public PublicTimelineActionsController Controller { get; }
        public string? LastTool { get; private set; }
        public Dictionary<string, object?>? LastArgs { get; private set; }

        public Rig(JsonObject answer)
        {
            FakeUser user = new(OrgId, OrganizationRole.Member, UserId);
            ProjectAccessService access = new(Db, user, new FakeKeyContext(Guid.NewGuid()));
            Tools.Setup(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
                    It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()))
                .Callback<string, Guid, Guid?, IReadOnlyDictionary<string, object?>, CancellationToken>((tool, _, _, args, _) =>
                {
                    LastTool = tool;
                    LastArgs = args.ToDictionary(a => a.Key, a => a.Value);
                })
                .ReturnsAsync(answer);
            Controller = new PublicTimelineActionsController(access, Tools.Object, Db)
            {
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };
        }

        public Project AddProject()
        {
            Project p = new()
            {
                Id = Guid.NewGuid(),
                Name = "P",
                OwnerId = UserId,
                OrganizationId = OrgId,
                Status = ProjectStatus.Draft,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            Db.Projects.Add(p);
            Db.SaveChanges();
            return p;
        }
    }

    private static int Status(ActionResult r) => r switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        _ => 200
    };

    private static JsonElement Body(ActionResult r) =>
        JsonSerializer.SerializeToElement(((ObjectResult)r).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static string ErrorCode(ActionResult r) => Body(r).GetProperty("error").GetProperty("code").GetString()!;

    [Theory]
    [InlineData("CreateFromRun", "timelines.write")]
    [InlineData("ApplyOps", "timelines.write")]
    [InlineData("GetItem", "timelines.read")]
    [InlineData("Check", "timelines.read")]
    [InlineData("ListChanges", "timelines.read")]
    [InlineData("ApplyChanges", "timelines.write")]
    [InlineData("RejectChanges", "timelines.write")]
    [InlineData("SilenceTrim", "timelines.write")]
    [InlineData("Follow", "timelines.write")]
    [InlineData("RegionEffect", "timelines.write")]
    [InlineData("Pin", "timelines.write")]
    [InlineData("Propose", "timelines.write")]
    public void Each_timeline_action_requires_the_planned_scope(string action, string scope)
    {
        MethodInfo m = typeof(PublicTimelineActionsController).GetMethod(action)!;
        m.GetCustomAttributes<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Should().Equal(scope);
    }

    [Theory]
    [InlineData("GetBeats", "files.read")]
    [InlineData("ListVideoEvents", "files.read")]
    [InlineData("DescribeVideoWindow", "files.read")]
    [InlineData("GetAnalysis", "files.read")]
    [InlineData("GetTranscript", "files.read")]
    public void Each_media_action_requires_the_planned_scope(string action, string scope)
    {
        MethodInfo m = typeof(PublicMediaController).GetMethod(action)!;
        m.GetCustomAttributes<RequireScopeAttribute>().SelectMany(a => a.AnyOf).Should().Equal(scope);
    }

    [Fact]
    public async Task Ops_batch_goes_to_the_shared_ops_tool_with_the_revision_and_the_ops()
    {
        Rig rig = new(new JsonObject { ["ok"] = true, ["revision"] = 4 });
        Project p = rig.AddProject();
        JsonElement ops = JsonDocument.Parse("""[{"type":"blade","at":10}]""").RootElement;

        ActionResult r = await rig.Controller.ApplyOps(p.Id, Guid.NewGuid(),
            new PublicTimelineOpsRequest(3, ops.EnumerateArray().Select(e => e.Clone()).ToList()), CancellationToken.None);

        Status(r).Should().Be(200);
        Body(r).GetProperty("revision").GetInt32().Should().Be(4);
        rig.LastTool.Should().Be("ApplyTimelineOps");
        rig.LastArgs!["baseRevision"].Should().Be(3);
    }

    [Fact]
    public async Task A_stale_revision_is_409_with_its_named_code()
    {
        Rig rig = new(new JsonObject
        {
            ["ok"] = false,
            ["error"] = "conflict",
            ["status"] = 409,
            ["code"] = "STALE_REVISION",
            ["currentRevision"] = 7
        });
        Project p = rig.AddProject();

        ActionResult r = await rig.Controller.ApplyOps(p.Id, Guid.NewGuid(), new PublicTimelineOpsRequest(3, []), CancellationToken.None);

        Status(r).Should().Be(409);
        ErrorCode(r).Should().Be("STALE_REVISION");
        Body(r).GetProperty("error").GetProperty("currentRevision").GetInt32().Should().Be(7);
    }

    [Theory]
    [InlineData(402, "INSUFFICIENT_CREDITS")]
    [InlineData(424, "PROVIDER_UNAVAILABLE")]
    [InlineData(429, "PROPOSAL_RATE_LIMITED")]
    public async Task Proposal_refusals_keep_the_apps_status_and_code(int status, string code)
    {
        Rig rig = new(new JsonObject { ["ok"] = false, ["status"] = "refused", ["httpStatus"] = status, ["code"] = code, ["message"] = "no" });
        Project p = rig.AddProject();

        ActionResult r = await rig.Controller.Propose(
            p.Id, Guid.NewGuid(), new PublicTimelineProposalRequest("colour", "warmer"), CancellationToken.None);

        Status(r).Should().Be(status);
        ErrorCode(r).Should().Be(code);
    }

    [Fact]
    public async Task A_proposal_without_a_quote_answers_its_credit_estimate_and_quote()
    {
        Rig rig = new(new JsonObject { ["ok"] = true, ["status"] = "estimate", ["estimatedCredits"] = 12, ["quote"] = "q1" });
        Project p = rig.AddProject();

        ActionResult r = await rig.Controller.Propose(
            p.Id, Guid.NewGuid(), new PublicTimelineProposalRequest("colour", "warmer"), CancellationToken.None);

        Status(r).Should().Be(200);
        Body(r).GetProperty("estimatedCredits").GetInt32().Should().Be(12);
        Body(r).GetProperty("quote").GetString().Should().Be("q1");
    }

    [Fact]
    public async Task A_foreign_project_is_404_and_the_tool_never_runs()
    {
        Rig rig = new(new JsonObject { ["ok"] = true });

        ActionResult r = await rig.Controller.Check(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None);

        Status(r).Should().Be(404);
        rig.Tools.Verify(t => t.InvokeAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(),
            It.IsAny<IReadOnlyDictionary<string, object?>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_from_a_run_needs_a_source_and_a_run_without_a_timeline_is_404()
    {
        Rig rig = new(new JsonObject { ["ok"] = true });
        Project p = rig.AddProject();

        Status(await rig.Controller.CreateFromRun(p.Id, new PublicTimelineFromRunRequest(null, null), CancellationToken.None)).Should().Be(400);
        Status(await rig.Controller.CreateFromRun(p.Id,
            new PublicTimelineFromRunRequest(new PublicTimelineRunSource(Guid.NewGuid(), null), "x"), CancellationToken.None)).Should().Be(404);
    }

    [Fact]
    public async Task Create_from_a_step_result_is_201_through_the_shared_creator()
    {
        Rig rig = new(new JsonObject { ["ok"] = true, ["editTimelineId"] = "t", ["revision"] = 1 });
        Project p = rig.AddProject();
        Guid step = Guid.NewGuid();

        ActionResult r = await rig.Controller.CreateFromRun(p.Id,
            new PublicTimelineFromRunRequest(new PublicTimelineRunSource(null, step), "Cut"), CancellationToken.None);

        Status(r).Should().Be(201);
        rig.LastTool.Should().Be("CreateEditTimelineFromRun");
        rig.LastArgs!["stepResultId"].Should().Be(step.ToString("D"));
    }

    [Fact]
    public void Tool_words_map_to_one_status_each()
    {
        PublicToolAnswer.ToRefusal(new JsonObject { ["ok"] = false, ["error"] = "not_found" }).Status.Should().Be(404);
        PublicToolAnswer.ToRefusal(new JsonObject { ["ok"] = false, ["error"] = "rate_limited" }).Status.Should().Be(429);
        PublicToolAnswer.ToRefusal(new JsonObject { ["ok"] = false, ["error"] = "not_applicable", ["code"] = "OP_REFUSED" })
            .Should().Match<PublicToolAnswer.Refusal>(x => x.Status == 422 && x.Code == "OP_REFUSED");
        PublicToolAnswer.ToRefusal(new JsonObject { ["ok"] = false, ["error"] = "invalid_argument", ["code"] = "UNKNOWN_OP" }).Status.Should().Be(400);
    }
}
