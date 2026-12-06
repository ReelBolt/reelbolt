using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Compositions;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.PublicApi.Runs;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// Changing a finished animated video over the public API: what can be changed and what it would cost, then the change
/// itself. The change is a new paid run, so it takes the same email check, trial grant, plan and credit preflight as the
/// dashboard, and counts toward the same hourly <c>revision</c> run-rate bucket as the assistant. The caller runs as
/// <see cref="ExecutionInitiator.Api"/>: the run is started by automation, which never grants media-egress consent.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicRunRevisionsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly ICompositionRevisionService _revisions;
    private readonly ICurrentUser _currentUser;
    private readonly IAssistantExecutionGuard _guard;
    private readonly TimeProvider _clock;
    private readonly ICreditAccountProvisioner? _trialCredits;
    private readonly IWorkflowCostEstimator? _costEstimator;

    public PublicRunRevisionsController(
        IProjectAccessService projectAccess,
        ICompositionRevisionService revisions,
        ICurrentUser currentUser,
        IAssistantExecutionGuard guard,
        TimeProvider clock,
        ICreditAccountProvisioner? trialCredits = null,
        IWorkflowCostEstimator? costEstimator = null)
    {
        _projectAccess = projectAccess;
        _revisions = revisions;
        _currentUser = currentUser;
        _guard = guard;
        _clock = clock;
        _trialCredits = trialCredits;
        _costEstimator = costEstimator;
    }

    public const string RunNotFinishedCode = "RUN_NOT_FINISHED";
    public const string WorkspaceUnavailableCode = "WORKSPACE_UNAVAILABLE";

    [PublicOperationId("runs.revisions.list")]
    [PublicApiExample(200, """{"workspaceId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","availability":"example","canRevise":true,"unavailableReason":"example","currentVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","scenes":[{"name":"Example","fromFrame":1,"durationInFrames":1,"description":"Example text"}],"versions":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","versionNumber":1,"parentVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","parentVersionNumber":1,"createdAt":"2026-12-06T10:00:00Z","instruction":"example","source":"example","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","renderStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","hasRender":true,"compositionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","durationInFrames":1,"fps":1.5,"width":1,"height":1,"sceneCount":1,"deliverables":[{"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepOrder":1,"label":"example","isPrimary":true}],"runStatus":"example","finalVideoExpected":true,"cutPolicy":"example","cutKept":true}],"revisions":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","status":"ok","instruction":"example","targets":{"scenes":["example"],"frameRanges":[{"fromFrame":null,"toFrame":null,"compositionId":null}],"region":{"fromSeconds":1.5,"toSeconds":1.5}},"mode":"example","baseVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","baseVersionNumber":1,"resultVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","resultVersionNumber":1,"createdAt":"2026-12-06T10:00:00Z","completedAt":"2026-12-06T10:00:00Z","errorMessage":"Example text","cutPolicy":"example"}],"estimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true},"replay":{"available":true,"reason":"example","hasEditDecisions":true,"steps":[{"stepOrder":1,"label":"example","stepType":"example","keepCut":"example","reEdit":"example"}],"keepCutEstimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true},"reEditEstimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true}},"headVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","headVersionNumber":1}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpGet("runs/{runId:guid}/revisions")]
    [ProducesResponseType(typeof(CompositionRevisionHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, Guid runId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        CompositionRevisionHistoryResponse? history = await _revisions.GetHistoryAsync(access.Project!, runId, _currentUser.OrganizationId, ct);
        return history is null ? NotFoundError("The run was not found.") : Ok(history);
    }

    [PublicOperationId("runs.revisions.estimate")]
    [PublicApiExample(200, """{"availableScenes":[{"name":"Example","fromFrame":1,"durationInFrames":1,"description":"Example text"}],"unknownScenes":["example"],"cutPolicy":"example","estimate":{"billingEnabled":true,"estimateUnavailable":true,"low":1.5,"high":1.5,"required":1.5,"balance":1.5,"affordable":true}}""", Request = """{"instruction":"example","scenes":["example"],"frameRanges":[{"fromFrame":1,"toFrame":1}],"fromVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","cutPolicy":"example"}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpPost("runs/{runId:guid}/revisions/estimate")]
    [ProducesResponseType(typeof(PublicRevisionEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Estimate(Guid projectId, Guid runId, [FromBody] PublicRevisionRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!Build(request, out CreateCompositionRevisionRequest? body, out ObjectResult? invalid)) return invalid!;

        if (_trialCredits is not null)
            await _trialCredits.EnsureTrialGrantAsync(_currentUser.UserId, _currentUser.OrganizationId, ct);
        CompositionRevisionHistoryResponse? history = await _revisions.GetHistoryAsync(
            access.Project!, runId, _currentUser.OrganizationId, ct, body!.FromVersionId);
        if (history is null) return NotFoundError("The run was not found.");
        if (!history.CanRevise)
        {
            return PublicError(StatusCodes.Status409Conflict,
                history.Availability == CompositionRevisionService.AvailabilityUnavailable ? WorkspaceUnavailableCode : RunNotFinishedCode,
                history.UnavailableReason ?? "This video cannot be changed.");
        }

        HashSet<string> known = [.. history.Scenes.Select(s => s.Name)];
        RevisionCostEstimateResponse? estimate = AssistantRevisionTools.PickEstimate(history, body.CutPolicy!);
        return Ok(new PublicRevisionEstimateView(
            history.Scenes, [.. (body.Targets?.Scenes ?? []).Where(s => !known.Contains(s)).Distinct(StringComparer.Ordinal)],
            body.CutPolicy!, EstimateView(estimate)));
    }

    [PublicOperationId("runs.revisions.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","status":"ok","instruction":"example","targets":{"scenes":["example"],"frameRanges":[{"fromFrame":1,"toFrame":1,"compositionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"region":{"fromSeconds":1.5,"toSeconds":1.5}},"mode":"example","baseVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","baseVersionNumber":1,"resultVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","resultVersionNumber":1,"createdAt":"2026-12-06T10:00:00Z","completedAt":"2026-12-06T10:00:00Z","errorMessage":"Example text","cutPolicy":"example"}""", Request = """{"instruction":"example","scenes":["example"],"frameRanges":[{"fromFrame":1,"toFrame":1}],"fromVersionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","cutPolicy":"example"}""")]
    [RequireScope(ApiScopes.RunsExecute)]
    [Idempotent]
    [HttpPost("runs/{runId:guid}/revisions")]
    [ProducesResponseType(typeof(CompositionRevisionResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Create(Guid projectId, Guid runId, [FromBody] PublicRevisionRequest? request, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(_currentUser) is { } unverified) return PublicRefusal(unverified);
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!Build(request, out CreateCompositionRevisionRequest? body, out ObjectResult? invalid)) return invalid!;

        if (_trialCredits is not null)
            await _trialCredits.EnsureTrialGrantAsync(_currentUser.UserId, _currentUser.OrganizationId, ct);

        CompositionRevisionRequestResult? refused = null;
        PlanGateViolation? planRefusal = null;
        CompositionRevisionResponse? created = null;
        RunRateDecision decision = await _guard.TryAcquireAsync(
            _currentUser.UserId, projectId, RunRateBucket.Paid, RunRateEvent.RevisionSource, async () =>
            {
                try
                {
                    CompositionRevisionRequestResult result = await _revisions.RequestAsync(
                        access.Project!, runId, _currentUser.UserId, _currentUser.OrganizationId, body!, CancellationToken.None, ExecutionInitiator.Api);
                    if (result.Created is null)
                    {
                        refused = result;
                        return null;
                    }

                    created = result.Created;
                    return created.ExecutionId;
                }
                catch (PlanLimitException limit)
                {
                    planRefusal = limit.Violation;
                    return null;
                }
            }, CancellationToken.None);

        if (planRefusal is not null) return PublicRefusal(planRefusal.ToResult());
        if (!decision.Allowed) return PublicRefusal(PublicRunStartService.Busy(decision, _clock.GetUtcNow().AddSeconds(Math.Max(1, decision.RetryAfterSeconds))));
        if (refused is not null) return PublicRefusal(Refusal(refused));
        return created is null
            ? PublicError(StatusCodes.Status409Conflict, "REVISION_REFUSED", "The revision could not be started.")
            : StatusCode(StatusCodes.Status201Created, created);
    }

    private bool Build(PublicRevisionRequest? request, out CreateCompositionRevisionRequest? body, out ObjectResult? invalid)
    {
        invalid = null;
        if (!AssistantRevisionTools.TryBuildRequest(
                request?.Instruction, request?.Scenes?.ToArray(),
                request?.FrameRanges?.Select(r => new RevisionFrameRangeArg(r.FromFrame, r.ToFrame)).ToArray(),
                request?.FromVersionId, request?.CutPolicy, out body, out string? error))
        {
            invalid = InvalidRequest(error!);
            return false;
        }

        return true;
    }

    private PublicCreditEstimateView EstimateView(RevisionCostEstimateResponse? estimate) =>
        estimate is null && _costEstimator is { BillingEnabled: true }
            ? new(true, true, null, null, null, null, null)
            : new(estimate?.BillingEnabled ?? false, false, estimate?.LowCredits ?? 0, estimate?.HighCredits ?? 0,
                estimate?.RequiredCredits ?? 0, estimate?.BalanceCredits, estimate?.Affordable ?? true);

    internal static ObjectResult Refusal(CompositionRevisionRequestResult result)
    {
        Dictionary<string, object?> body = new() { ["message"] = result.Message };
        if (result.Code is not null) body["code"] = result.Code;
        foreach ((string key, object? value) in result.Extra ?? new Dictionary<string, object?>())
            body.TryAdd(key, value);
        return new ObjectResult(body) { StatusCode = result.StatusCode };
    }
}
