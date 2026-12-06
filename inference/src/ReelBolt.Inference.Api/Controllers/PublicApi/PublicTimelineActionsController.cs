using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The timeline operations an <c>rbk_</c> key makes beyond create, patch and render: create from a run, the closed op
/// batch, item, check, the staged changes, and the assist actions. Each one runs the shared timeline tool the assistant
/// and MCP use, so access, plan and billing gates, revision checks and the validator are the app's own. Actions that
/// spend credits answer their estimate first and refuse with <c>402 INSUFFICIENT_CREDITS</c> before running.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/timelines")]
public sealed class PublicTimelineActionsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IPublicToolInvoker _tools;
    private readonly InferenceApiDbContext _db;

    public PublicTimelineActionsController(IProjectAccessService projectAccess, IPublicToolInvoker tools, InferenceApiDbContext db)
    {
        _projectAccess = projectAccess;
        _tools = tools;
        _db = db;
    }

    [PublicOperationId("timelines.createFromRun")]
    [PublicApiExample(201, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"unplacedItems":[{"track":"example","itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","reason":"example"}]}""", Request = """{"source":{"runId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"},"name":"Example"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [Idempotent]
    [HttpPost("from-run")]
    [ProducesResponseType(typeof(PublicTimelineCreatedView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> CreateFromRun(Guid projectId, [FromBody] PublicTimelineFromRunRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        PublicTimelineRunSource? source = request?.Source;
        if (source is null || (source.RunId is null && source.StepResultId is null))
            return InvalidRequest("source.runId or source.stepResultId is required.");

        Guid? stepResultId = source.StepResultId;
        if (stepResultId is null)
        {
            stepResultId = await _db.WorkflowStepResults.AsNoTracking()
                .Where(s => s.WorkflowExecutionId == source.RunId
                    && s.TimelineStorageKey != null
                    && _db.WorkflowExecutions.Any(e => e.Id == s.WorkflowExecutionId && e.ProjectId == projectId))
                .OrderByDescending(s => s.ExecutedAt)
                .Select(s => (Guid?)s.Id)
                .FirstOrDefaultAsync(ct);
            if (stepResultId is null)
                return NotFoundError("The run was not found or produced no timeline.");
        }

        return await RunAsync("CreateEditTimelineFromRun", projectId, null, StatusCodes.Status201Created, PublicToolViews.As<PublicTimelineCreatedView>, ct,
            ("stepResultId", stepResultId.Value.ToString("D")), ("name", request!.Name));
    }

    [PublicOperationId("timelines.ops.apply")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"baseRevision":1,"ops":[{}],"undo":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/ops")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> ApplyOps(Guid projectId, Guid timelineId, [FromBody] PublicTimelineOpsRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("ApplyTimelineOps", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("baseRevision", request?.BaseRevision), ("ops", request?.Ops), ("undo", request?.Undo),
            ("changeSetId", request?.ChangeSetId?.ToString("D")));
    }

    [PublicOperationId("timelines.items.get")]
    [PublicApiExample(200, """{"item":"example","kind":"example","lane":"example","ids":["example"],"words":{"key":"example"},"text":"example","author":"example","reason":"example","source":"example","track":"example","name":"Example","pending":[{"change":"example","items":["example"]}]}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpGet("{timelineId:guid}/items/{itemId}")]
    [ProducesResponseType(typeof(PublicTimelineItemView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetItem(Guid projectId, Guid timelineId, string itemId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("DescribeTimelineItem", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.As<PublicTimelineItemView>, ct, ("item", itemId));
    }

    [PublicOperationId("timelines.check")]
    [PublicApiExample(200, """{"revision":1,"items":1,"lanes":{"key":1},"writable":["example"],"stagedItems":1,"pending":[{"change":"example","items":["example"]}],"pendingOverlaps":["example"]}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpPost("{timelineId:guid}/check")]
    [ProducesResponseType(typeof(PublicTimelineCheckView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Check(Guid projectId, Guid timelineId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("CheckTimeline", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.As<PublicTimelineCheckView>, ct);
    }

    [PublicOperationId("timelines.changes.list")]
    [PublicApiExample(200, """{"revision":1,"changes":[{"revision":1,"author":"example","actions":["example"]}],"diff":{"fromRevision":1,"toRevision":1,"added":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","track":"example","item":"example","kind":"example","fields":["example"]}],"removed":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","track":"example","item":"example","kind":"example","fields":["example"]}],"changed":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","track":"example","item":"example","kind":"example","fields":["example"]}]},"unplacedAnchors":[{"itemId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","anchorId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","reason":"example"}],"pending":[{"change":"example","items":["example"]}]}""")]
    [RequireScope(ApiScopes.TimelinesRead)]
    [HttpGet("{timelineId:guid}/changes")]
    [ProducesResponseType(typeof(PublicTimelineChangesView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ListChanges(Guid projectId, Guid timelineId, [FromQuery] int? sinceRevision, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("ListTimelineChanges", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.As<PublicTimelineChangesView>, ct, ("sinceRevision", sinceRevision));
    }

    [PublicOperationId("timelines.changes.apply")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","baseRevision":1,"changeSetSeen":1}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/changes/apply")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> ApplyChanges(Guid projectId, Guid timelineId, [FromBody] PublicTimelineChangesApplyRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("ApplyTimelineChanges", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("changeSetId", request?.ChangeSetId?.ToString("D")), ("baseRevision", request?.BaseRevision),
            ("changeSetSeen", request?.ChangeSetSeen));
    }

    [PublicOperationId("timelines.changes.reject")]
    [PublicApiExample(200, """{"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","state":"example","already":true}""", Request = """{"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/changes/reject")]
    [ProducesResponseType(typeof(PublicChangeSetDecisionView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RejectChanges(Guid projectId, Guid timelineId, [FromBody] PublicTimelineChangesRejectRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("RejectTimelineChanges", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.As<PublicChangeSetDecisionView>, ct,
            ("changeSetId", request?.ChangeSetId?.ToString("D")));
    }

    [PublicOperationId("timelines.silenceTrim.create")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"baseRevision":1,"policy":{},"scope":{}}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/silence-trim")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SilenceTrim(Guid projectId, Guid timelineId, [FromBody] PublicTimelineSilenceTrimRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("ApplySilenceTrim", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("baseRevision", request?.BaseRevision), ("policy", request?.Policy), ("scope", request?.Scope));
    }

    [PublicOperationId("timelines.follow")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"subject":"example","anchor":"example","reason":"example"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/follow")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Follow(Guid projectId, Guid timelineId, [FromBody] PublicTimelineFollowRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("FollowSubject", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("subject", request?.Subject), ("anchor", request?.Anchor), ("reason", request?.Reason));
    }

    [PublicOperationId("timelines.regionEffects.create")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"region":"example","anchor":"example","effect":"example","reason":"example"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/region-effects")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RegionEffect(Guid projectId, Guid timelineId, [FromBody] PublicTimelineRegionEffectRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("ApplyRegionEffect", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("region", request?.Region), ("anchor", request?.Anchor), ("effect", request?.Effect), ("reason", request?.Reason));
    }

    [PublicOperationId("timelines.pins.create")]
    [PublicApiExample(200, """{"editTimelineId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","revision":1,"staged":1,"landsAtRevision":1,"applied":true,"appliedCount":1,"appliedIds":["example"],"dropped":["example"],"inverse":{"stored":true,"changeSetId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","ops":1,"note":"Example text"},"report":{"source":"example","gapsConsidered":1,"gapsTouched":1,"secondsRemoved":1.5,"secondsMuted":1.5,"leftAlone":[{"startSec":1.5,"endSec":1.5,"reason":"example"}]}}""", Request = """{"region":"example","anchor":"example","content":"example","surface":"example","matte":"example","reflections":"example","fit":"example","overscan":1.5,"sourceIndex":1,"minConfidence":1.5,"maxMeshCells":1,"meshTolerancePx":1.5,"minCurvature":1.5,"reason":"example"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/pins")]
    [ProducesResponseType(typeof(PublicTimelineEditView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Pin(Guid projectId, Guid timelineId, [FromBody] PublicTimelinePinRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("PinScreen", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.Edit, ct,
            ("region", request?.Region), ("anchor", request?.Anchor), ("content", request?.Content),
            ("surface", request?.Surface), ("matte", request?.Matte), ("reflections", request?.Reflections),
            ("fit", request?.Fit), ("overscan", request?.Overscan), ("sourceIndex", request?.SourceIndex),
            ("minConfidence", request?.MinConfidence), ("maxMeshCells", request?.MaxMeshCells),
            ("meshTolerancePx", request?.MeshTolerancePx), ("minCurvature", request?.MinCurvature),
            ("reason", request?.Reason));
    }

    [PublicOperationId("timelines.proposals.create")]
    [PublicApiExample(200, """{"status":"ok","message":"Example text","estimatedCredits":1.5,"creditsUsed":1.5,"summary":"example","staged":1,"quote":"example","reasons":["example"]}""", Request = """{"craft":"example","instruction":"example","scope":["example"],"quote":"example"}""")]
    [RequireScope(ApiScopes.TimelinesWrite)]
    [HttpPost("{timelineId:guid}/proposals")]
    [ProducesResponseType(typeof(PublicProposalView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status424FailedDependency)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> Propose(Guid projectId, Guid timelineId, [FromBody] PublicTimelineProposalRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return await RunAsync("AskSpecialist", projectId, timelineId, StatusCodes.Status200OK, PublicToolViews.As<PublicProposalView>, ct,
            ("craft", request?.Craft), ("instruction", request?.Instruction), ("scope", request?.Scope), ("quote", request?.Quote));
    }

    private async Task<ActionResult> RunAsync(
        string tool, Guid projectId, Guid? timelineId, int successStatus, Func<JsonObject, object?> shape, CancellationToken ct,
        params (string Name, object? Value)[] arguments)
    {
        Dictionary<string, object?> bound = arguments.ToDictionary(a => a.Name, a => a.Value);
        JsonObject answer = await _tools.InvokeAsync(tool, projectId, timelineId, bound, ct);
        if (PublicToolAnswer.IsOk(answer))
        {
            return StatusCode(successStatus, shape(answer));
        }

        PublicToolAnswer.Refusal refusal = PublicToolAnswer.ToRefusal(answer);
        return PublicError(refusal.Status, refusal.Code, refusal.Message, refusal.Extras);
    }
}
