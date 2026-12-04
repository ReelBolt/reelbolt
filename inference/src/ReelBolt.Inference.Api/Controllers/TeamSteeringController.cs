using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.TeamSteering;
using ReelBolt.Shared.Auth;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>Every team route is a bare 404 while <c>TeamSteering:Enabled</c> is false, even for a body that would fail binding.</summary>
public sealed class TeamSteeringEnabledFilter(IOptionsSnapshot<TeamSteeringOptions> options) : IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (!options.Value.Enabled)
            context.Result = new NotFoundResult();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}

/// <summary>
/// The customer in the room (docs/design/shared-project-engine.md): messages and controls for a running team. Project-scoped like
/// every execution endpoint: the project is resolved through <see cref="IProjectAccessService"/> as the first statement of each
/// action (404 across organizations; 403 for a member who may only view), and the run must belong to that project. A message is
/// request-level intent and never grants a tool, a lane, a cap or consent; those keep their own controls.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:guid}/executions/{executionId:guid}/team")]
[Authorize]
[TypeFilter(typeof(TeamSteeringEnabledFilter))]
public sealed class TeamSteeringController : ControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly ITeamSteeringService team;
    private readonly ICurrentUser currentUser;

    public TeamSteeringController(IProjectAccessService projectAccess, ITeamSteeringService team, ICurrentUser currentUser)
    {
        _projectAccess = projectAccess;
        this.team = team;
        this.currentUser = currentUser;
    }

    [HttpGet("messages")]
    public async Task<IActionResult> List(Guid projectId, Guid executionId, [FromQuery] long afterSequence, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.ListAsync(access.Project!, executionId, currentUser.UserId, Math.Max(0, afterSequence), ct));
    }

    [HttpPost("messages")]
    public async Task<IActionResult> Post(Guid projectId, Guid executionId, [FromBody] PostTeamMessageRequest? request, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(currentUser) is { } unverified) return unverified;
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.PostAsync(access.Project!, executionId, currentUser.UserId, request, ct));
    }

    /// <summary>Pause after this turn: the engine ends the consumer at a turn boundary and holds no capacity while paused.</summary>
    [HttpPost("pause")]
    public async Task<IActionResult> Pause(Guid projectId, Guid executionId, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(currentUser) is { } unverified) return unverified;
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.ControlAsync(access.Project!, executionId, currentUser.UserId, ReelBolt.Shared.Data.Models.TeamMessage.PauseControl, ct));
    }

    /// <summary>Finish now: close the session at the best revision and render.</summary>
    [HttpPost("finish")]
    public async Task<IActionResult> Finish(Guid projectId, Guid executionId, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(currentUser) is { } unverified) return unverified;
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.ControlAsync(access.Project!, executionId, currentUser.UserId, ReelBolt.Shared.Data.Models.TeamMessage.FinishControl, ct));
    }

    /// <summary>What extending the session ceiling costs and whether the balance covers it. Writes nothing.</summary>
    [HttpGet("extend")]
    public async Task<IActionResult> Quote(Guid projectId, Guid executionId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.QuoteExtensionAsync(access.Project!, executionId, ct));
    }

    /// <summary>Extend the ceiling: needs the explicit acceptance of the quoted figure and a balance check.</summary>
    [HttpPost("extend")]
    public async Task<IActionResult> Extend(Guid projectId, Guid executionId, [FromBody] ExtendTeamCeilingRequest? request, CancellationToken ct)
    {
        if (EmailVerificationGate.Check(currentUser) is { } unverified) return unverified;
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return denied;
        return Map(await team.ExtendAsync(access.Project!, executionId, currentUser.UserId, request, ct));
    }

    private IActionResult Map<T>(TeamSteeringResult<T> result) where T : class
    {
        if (result.Value is { } value)
            return StatusCode(result.StatusCode, value);
        Dictionary<string, object?> body = new() { ["code"] = result.Code, ["message"] = result.Message };
        foreach ((string key, object? v) in result.Extra ?? new Dictionary<string, object?>())
            body[key] = v;
        if (result.StatusCode == 429 && result.Extra?.TryGetValue("retryAfterSeconds", out object? retry) == true)
            Response.Headers.RetryAfter = retry?.ToString();
        return StatusCode(result.StatusCode, body);
    }
}
