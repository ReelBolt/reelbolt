using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.ChangeRequests;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.PublicApi.Runs;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// Redoing one step of a finished run with a change, over the public API: what each step accepts, the price and
/// replay of a request, then the request itself. The service is the dashboard's, so every refusal
/// (<c>RUN_NOT_FINISHED</c>, <c>STEP_NOT_COMPLETED</c>, <c>USE_COMPOSITION_REVISION</c>, <c>RUN_CLOSED</c>, the input
/// codes) keeps its code. The change is a new paid run on the shared hourly <c>revision</c> bucket, started as
/// <see cref="ExecutionInitiator.Api"/>; changing the media-egress consent through <c>inputs</c> is always refused.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicRunChangeRequestsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IStepChangeRequestService _changes;
    private readonly ICurrentUser _currentUser;
    private readonly IAssistantExecutionGuard _guard;
    private readonly TimeProvider _clock;
    private readonly ICreditAccountProvisioner? _trialCredits;

    public PublicRunChangeRequestsController(
        IProjectAccessService projectAccess,
        IStepChangeRequestService changes,
        ICurrentUser currentUser,
        IAssistantExecutionGuard guard,
        TimeProvider clock,
        ICreditAccountProvisioner? trialCredits = null)
    {
        _projectAccess = projectAccess;
        _changes = changes;
        _currentUser = currentUser;
        _guard = guard;
        _clock = clock;
        _trialCredits = trialCredits;
    }

    [PublicOperationId("runs.changeOptions")]
    [PublicApiExample(200, """{"executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","runFinished":true,"steps":[{"stepOrder":1,"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepType":"example","label":"example","supported":true,"notSupportedReason":"example","route":"example","itemKind":"example","items":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","status":"ok","durationSec":1.5,"text":"example"}],"overrides":[{"key":"example","type":"example","min":1.5,"max":1.5,"maxLength":1,"maxEntries":1,"values":[],"multiLine":true}],"costNote":"example","allowsInstructionOnly":true,"combinable":true}],"maxTargets":1,"appInputs":{"workflowId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","fields":[{"inputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","type":"example","value":{},"valueText":"example","supported":true,"notSupportedReason":"example","reasonCode":"example","usedBy":["example"],"decidesBranch":true,"branchChangingValues":[{}],"input":{"kind":"example","field":"example","role":"example","label":"example","default":{},"choices":[],"min":1.5,"max":1.5,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","help":"example","example":"example","required":true,"maxLength":1,"step":1.5,"unit":"example","options":[],"more":true,"showWhen":{"input":null,"equals":null},"capability":"example","job":"example","allowed":[],"recommended":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","agent":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","onLabel":"example","offLabel":"example","labelKey":"example","helpKey":"example","exampleKey":"example","permission":"example"}}],"briefFields":[{"key":"example","kind":"example","field":"example","role":"example","label":"example","value":{},"valueText":"example","supported":true,"notSupportedReason":"example","reasonCode":"example","usedBy":["example"],"input":{"kind":"example","field":"example","role":"example","label":"example","default":{},"choices":[],"min":1.5,"max":1.5,"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","type":"example","help":"example","example":"example","required":true,"maxLength":1,"step":1.5,"unit":"example","options":[],"more":true,"showWhen":{"input":null,"equals":null},"capability":"example","job":"example","allowed":[],"recommended":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","agent":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","onLabel":"example","offLabel":"example","labelKey":"example","helpKey":"example","exampleKey":"example","permission":"example"}}]}}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpGet("runs/{runId:guid}/change-capabilities")]
    [ProducesResponseType(typeof(StepChangeCapabilitiesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Capabilities(Guid projectId, Guid runId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        StepChangeCapabilitiesResponse? capabilities = await _changes.GetCapabilitiesAsync(access.Project!, runId, ct);
        return capabilities is null ? NotFoundError("The run was not found.") : Ok(capabilities);
    }

    [PublicOperationId("runs.changeRequests.list")]
    [PublicApiExample(200, """{"requests":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceExecutionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","targetStepOrder":1,"targetStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepType":"example","instruction":"example","itemIds":["example"],"status":"ok","costCredits":1.5,"createdAt":"2026-12-06T10:00:00Z","estimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true,"targetExactCredits":1.5,"targetExactNote":"example"},"replay":{"steps":[{"stepOrder":null,"label":null,"disposition":null,"reason":null}]},"plan":{"redone":1,"reused":1,"skipped":1},"sourceWorkflowDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","targets":[{"stepOrder":1,"stepLabel":"example","stepType":"example","itemIds":[],"instruction":"example","kind":"example"}],"filmBase":{"versionNumber":1,"runVersionNumber":1,"newerThanRun":true,"label":"example"},"inputChanges":[{"inputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","type":"example","before":"example","after":"example","value":{}}]}]}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpGet("runs/{runId:guid}/change-requests")]
    [ProducesResponseType(typeof(StepChangeRequestListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, Guid runId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        StepChangeRequestListResponse? list = await _changes.ListAsync(access.Project!, runId, ct);
        return list is null ? NotFoundError("The run was not found.") : Ok(list);
    }

    [PublicOperationId("runs.changeRequests.estimate")]
    [PublicApiExample(200, """{"estimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true,"targetExactCredits":1.5,"targetExactNote":"example"},"replay":{"steps":[{"stepOrder":1,"label":"example","disposition":"example","reason":"example"}]},"targets":[{"stepOrder":1,"stepLabel":"example","stepType":"example","itemIds":["example"],"instruction":"example","kind":"example"}],"filmBase":{"versionNumber":1,"runVersionNumber":1,"newerThanRun":true,"label":"example"},"inputChanges":[{"inputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","type":"example","before":"example","after":"example","value":{}}]}""", Request = """{"stepOrder":1,"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","instruction":"example","itemIds":["example"],"overrides":{"key":{}},"targets":[{"stepOrder":1,"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","instruction":"example","itemIds":["example"],"overrides":{"key":{}}}],"inputs":{},"brief":{"language":"example","sourceLanguage":"example","lengthSec":1,"format":"mp4","resolution":"example","stylePreset":"example","styleId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","style":{"pacing":"Slow","storytelling":"Chronological","editing":"JumpCuts","tone":"Calm","captions":"Clean","color":"Natural","music":"Low","graphics":"None","notes":"example","language":"example","dynamics":"Calm"},"tone":"Calm","designSystem":"example","voice":{"mode":"None","projectVoiceId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","libraryVoiceId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"},"sourceFiles":[{"role":"Video","fileIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"]}],"notes":"example","overlayCardAudio":"example","avatar":{"avatarId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"},"inputs":{},"pace":"example"}}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpPost("runs/{runId:guid}/change-requests/estimate")]
    [ProducesResponseType(typeof(StepChangeEstimatePreviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Estimate(Guid projectId, Guid runId, [FromBody] CreateStepChangeRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        StepChangeRequestResult result = await _changes.EstimateAsync(access.Project!, runId, _currentUser.OrganizationId, request, ct);
        return result.Preview is { } preview ? Ok(preview) : PublicRefusal(Refusal(result));
    }

    [PublicOperationId("runs.changeRequests.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","executionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","workflowDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","sourceExecutionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","targetStepOrder":1,"targetStepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","stepType":"example","instruction":"example","itemIds":["example"],"status":"ok","costCredits":1.5,"createdAt":"2026-12-06T10:00:00Z","estimate":{"billingEnabled":true,"lowCredits":1.5,"highCredits":1.5,"requiredCredits":1.5,"balanceCredits":1.5,"affordable":true,"targetExactCredits":1.5,"targetExactNote":"example"},"replay":{"steps":[{"stepOrder":1,"label":"example","disposition":"example","reason":"example"}]},"plan":{"redone":1,"reused":1,"skipped":1},"sourceWorkflowDefinitionId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","targets":[{"stepOrder":1,"stepLabel":"example","stepType":"example","itemIds":["example"],"instruction":"example","kind":"example"}],"filmBase":{"versionNumber":1,"runVersionNumber":1,"newerThanRun":true,"label":"example"},"inputChanges":[{"inputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","type":"example","before":"example","after":"example","value":{}}]}""", Request = """{"stepOrder":1,"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","instruction":"example","itemIds":["example"],"overrides":{"key":{}},"targets":[{"stepOrder":1,"stepResultId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","instruction":"example","itemIds":["example"],"overrides":{"key":{}}}],"inputs":{},"brief":{"language":"example","sourceLanguage":"example","lengthSec":1,"format":"mp4","resolution":"example","stylePreset":"example","styleId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","style":{"pacing":"Slow","storytelling":"Chronological","editing":"JumpCuts","tone":"Calm","captions":"Clean","color":"Natural","music":"Low","graphics":"None","notes":"example","language":"example","dynamics":"Calm"},"tone":"Calm","designSystem":"example","voice":{"mode":"None","projectVoiceId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","libraryVoiceId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"},"sourceFiles":[{"role":"Video","fileIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"]}],"notes":"example","overlayCardAudio":"example","avatar":{"avatarId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"},"inputs":{},"pace":"example"}}""")]
    [RequireScope(ApiScopes.RunsExecute)]
    [Idempotent]
    [HttpPost("runs/{runId:guid}/change-requests")]
    [ProducesResponseType(typeof(StepChangeRequestResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Create(Guid projectId, Guid runId, [FromBody] CreateStepChangeRequest? request, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(_currentUser) is { } unverified) return PublicRefusal(unverified);
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A request body is required.");
        if (_trialCredits is not null)
            await _trialCredits.EnsureTrialGrantAsync(_currentUser.UserId, _currentUser.OrganizationId, ct);

        StepChangeRequestResult? refused = null;
        PlanGateViolation? planRefusal = null;
        StepChangeRequestResponse? created = null;
        RunRateDecision decision = await _guard.TryAcquireAsync(
            _currentUser.UserId, projectId, RunRateBucket.Paid, RunRateEvent.RevisionSource, async () =>
            {
                try
                {
                    StepChangeRequestResult result = await _changes.RequestAsync(
                        access.Project!, runId, _currentUser.UserId, _currentUser.OrganizationId, request, CancellationToken.None, ExecutionInitiator.Api);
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
            ? PublicError(StatusCodes.Status409Conflict, "CHANGE_REFUSED", "The change could not be started.")
            : StatusCode(StatusCodes.Status201Created, created);
    }

    private static ObjectResult Refusal(StepChangeRequestResult result)
    {
        Dictionary<string, object?> body = new() { ["message"] = result.Message };
        if (result.Code is not null) body["code"] = result.Code;
        foreach ((string key, object? value) in result.Extra ?? new Dictionary<string, object?>())
            body.TryAdd(key, value);
        return new ObjectResult(body) { StatusCode = result.StatusCode };
    }
}
