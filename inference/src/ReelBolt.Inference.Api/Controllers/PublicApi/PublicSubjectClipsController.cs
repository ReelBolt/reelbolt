using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Avatars;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// A clip that shows the project's avatars and objects, through the editor's own <see cref="ISubjectClipService"/>:
/// <c>POST /projects/{projectId}/subject-clips/estimate</c> states the price and writes nothing,
/// <c>POST /projects/{projectId}/subject-clips</c> starts the clip behind the same credit check, plan gate, verified email,
/// consent and run-rate rules as the app, and <c>GET /projects/{projectId}/subject-clips/{executionId}</c> follows it. A
/// call may allow sending the avatars' media for itself (<c>allowMediaEgress</c>) only when the API key holds the
/// <c>media.egress</c> scope; a route never records the project's one-time agreement.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/subject-clips")]
public sealed class PublicSubjectClipsController : PublicResourceControllerBase
{
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly ISubjectClipService _clips;
    private readonly IOptions<AvatarOptions> _options;
    private readonly IMediaEgressCallPermission _egress;

    public PublicSubjectClipsController(
        ICurrentUser currentUser, IProjectAccessService projectAccess, ISubjectClipService clips, IOptions<AvatarOptions> options, IMediaEgressCallPermission egress)
    {
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _clips = clips;
        _options = options;
        _egress = egress;
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("estimate")]
    [PublicOperationId("projects.subjectClips.estimate")]
    [PublicApiExample(200, """{"billingEnabled":true,"credits":1.5,"creditsHigh":2,"balanceCredits":40,"affordable":true,"path":"References","stillIncluded":false,"unavailableReason":null,"unavailableCode":null}""", Request = """{"subjects":[{"avatarId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"prompt":"the kettle steams on a stove","durationSeconds":5,"takes":1}""")]
    [ProducesResponseType(typeof(PublicSubjectClipEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Estimate(Guid projectId, [FromBody] PublicSubjectClipRequest? body, CancellationToken ct)
    {
        if (!_options.Value.AnyEnabled) return NotFoundError();
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        SubjectClipOutcome<SubjectClipEstimate> outcome = await _clips.EstimateAsync(
            access.Project!, Actor(), ToRequest(body), await MediaAllowedAsync(access.Project!, body?.AllowMediaEgress, ct), ct);
        if (outcome.Refusal is { } refusal) return Refused(refusal);
        SubjectClipEstimate e = outcome.Value!;
        return Ok(new PublicSubjectClipEstimateView(
            e.BillingEnabled, e.Credits, e.CreditsHigh, e.BalanceCredits, e.Affordable, e.Path, e.StillIncluded,
            e.UnavailableReason, e.UnavailableCode));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost]
    [PublicOperationId("projects.subjectClips.create")]
    [PublicApiExample(202, """{"executionId":"7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02","state":"queued","credits":1.5}""", Request = """{"subjects":[{"avatarId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}],"prompt":"the kettle steams on a stove","durationSeconds":5,"takes":1}""")]
    [ProducesResponseType(typeof(PublicSubjectClipStartedView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Start(Guid projectId, [FromBody] PublicSubjectClipRequest? body, CancellationToken ct)
    {
        if (!_options.Value.AnyEnabled) return NotFoundError();
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        SubjectClipOutcome<SubjectClipStarted> outcome = await _clips.StartAsync(
            access.Project!, Actor(), ToRequest(body), await MediaAllowedAsync(access.Project!, body?.AllowMediaEgress, ct), ct);
        if (outcome.Refusal is { } refusal) return Refused(refusal);
        SubjectClipStarted started = outcome.Value!;
        return Accepted(new PublicSubjectClipStartedView(Id(started.ExecutionId), started.State, started.Credits));
    }

    [RequireScope(ApiScopes.RunsRead)]
    [HttpGet("{executionId:guid}")]
    [PublicOperationId("projects.subjectClips.get")]
    [PublicApiExample(200, """{"executionId":"7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02","state":"ready","outputFileIds":["9b8a7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d"],"message":null,"failureCode":null,"subjects":[{"name":"Kettle","kind":"Object"}]}""")]
    [ProducesResponseType(typeof(PublicSubjectClipStatusView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, Guid executionId, CancellationToken ct)
    {
        if (!_options.Value.AnyEnabled) return NotFoundError();
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        SubjectClipStatus? status = await _clips.GetAsync(projectId, executionId, ct);
        if (status is null) return NotFoundError("The clip was not found.");
        return Ok(new PublicSubjectClipStatusView(
            Id(status.ExecutionId), status.State, [.. status.OutputFileIds.Select(Id)], status.Message, status.FailureCode,
            [.. status.Subjects.Select(s => new PublicSubjectClipSubjectView(s.Name, s.Kind))]));
    }

    private SubjectClipActor Actor() => new(_currentUser.UserId, _currentUser.EmailVerified, ExecutionInitiator.Api);

    private async Task<bool> MediaAllowedAsync(Project project, bool? allowMediaEgress, CancellationToken ct) =>
        allowMediaEgress == true
        && project.SubjectMediaConsentAt is null
        && await _egress.MayAllowAsync(
            MediaEgressCall.FromRequest(MediaEgressSurface.SubjectClip, _currentUser.UserId, project.Id, HttpContext), ct);

    private static SubjectClipRequest ToRequest(PublicSubjectClipRequest? body) => new(
        body?.Subjects?.Select(s => Guid.TryParse(s?.AvatarId, out Guid id) ? id : Guid.Empty).ToList(),
        body?.Prompt, body?.CapabilityId, body?.DurationSeconds, body?.Ratio, body?.Resolution, body?.Takes,
        body?.SpeechFileId, body?.SubjectMode);

    private ObjectResult Refused(AvatarRefusal refusal) =>
        refusal.StatusCode == StatusCodes.Status404NotFound && refusal.Code == "not_found"
            ? NotFoundError()
            : PublicRefusal(refusal.ToResult());
}
