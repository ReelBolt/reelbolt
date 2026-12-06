using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// Post text for a finished video over the public API. It runs the dashboard's own <see cref="PostTextsController"/>
/// (the same Edit authority, plan gate, credit hold, hourly cap and moderation screen), text only: the video is never
/// read, so <c>readVideo</c> is not accepted. <c>POST …/post-text/estimate</c> prices a request first; the write route
/// answers <c>402 INSUFFICIENT_CREDITS</c> when the hold is refused. Hashtags are suggested, not measured.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicPostTextController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IServiceProvider _services;

    public PublicPostTextController(
        IProjectAccessService projectAccess,
        IServiceProvider services)
    {
        _projectAccess = projectAccess;
        _services = services;
    }

    [PublicOperationId("projects.postText.estimate")]
    [PublicApiExample(200, """{"billingEnabled":true,"credits":1.5,"balance":1.5,"affordable":true,"included":true,"model":"example","language":"example","used":{"projectDetails":true,"brief":true,"script":true,"narration":true,"transcript":true,"about":true,"videoTranscript":true,"frames":true},"rateUsed":1,"rateLimit":1,"retryAfterSeconds":1,"platforms":{"version":1,"lastChecked":"example","items":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","label":"example","hasTitle":true,"maxTitleChars":1,"maxBodyChars":1,"maxHashtags":1,"suggestedHashtags":1,"hashtagsInBody":true}]},"lineItems":[{"kind":"example","credits":1.5,"state":"example","note":"Example text","heldSeparately":true}],"disclosure":"example","video":{"mediaRef":"example","transcript":"example","frames":"example","transcriptNote":"example","framesNote":"example","startTranscript":{"method":"example","path":"folder/example.txt","kinds":["example"]}},"totalCredits":1.5}""", Request = """{"outputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","platforms":["example"],"tone":"example","language":"example","about":"example","hashtagSource":"example"}""")]
    [RequireScope(ApiScopes.RunsRead)]
    [HttpPost("post-text/estimate")]
    [ProducesResponseType(typeof(PostTextEstimateResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Estimate(Guid projectId, [FromBody] PublicPostTextRequest? request, CancellationToken ct)
    {
        if (request?.OutputId is not Guid outputId || outputId == Guid.Empty) return InvalidRequest("outputId is required.");
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return Adapt(await NewController().Estimate(projectId, outputId, ToApp(request), ct));
    }

    [PublicOperationId("projects.postText.write")]
    [PublicApiExample(200, """{"outputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","language":"example","tone":"example","creditsUsed":1.5,"drafts":[{"platform":"example","label":"example","title":"Example","body":"example","hashtags":["example"],"text":"example","characters":1,"limit":1,"titleLimit":1,"trimmed":true}],"used":{"projectDetails":true,"brief":true,"script":true,"narration":true,"transcript":true,"about":true,"videoTranscript":true,"frames":true},"hashtagBasis":{"kind":"example","source":"example","label":"example","sources":[{"title":"Example","host":"example","url":"https://example.com/file"}],"note":"Example text"},"video":{"mediaRef":"example","transcript":"example","frames":"example","transcriptNote":"example","framesNote":"example","startTranscript":{"method":"example","path":"folder/example.txt","kinds":["example"]}}}""", Request = """{"outputId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","platforms":["example"],"tone":"example","language":"example","about":"example","hashtagSource":"example"}""")]
    [RequireScope(ApiScopes.RunsExecute)]
    [Idempotent]
    [HttpPost("post-text")]
    [ProducesResponseType(typeof(PostTextResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status424FailedDependency)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> Write(Guid projectId, [FromBody] PublicPostTextRequest? request, CancellationToken ct)
    {
        if (request?.OutputId is not Guid outputId || outputId == Guid.Empty) return InvalidRequest("outputId is required.");
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return Adapt(await NewController().Write(projectId, outputId, ToApp(request), ct));
    }

    private static PostTextRequest ToApp(PublicPostTextRequest request) =>
        new(request.Platforms, request.Tone, request.Language, request.About, false, request.HashtagSource);

    private PostTextsController NewController()
    {
        PostTextsController controller = Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<PostTextsController>(_services);
        controller.ControllerContext = new ControllerContext(new ActionContext(
            new DefaultHttpContext { RequestServices = _services }, new RouteData(), new ControllerActionDescriptor()));
        return controller;
    }

    private ActionResult Adapt<T>(ActionResult<T> answer)
    {
        if (answer.Result is null) return Ok(answer.Value);
        if (answer.Result is ObjectResult { StatusCode: null or < 300 } ok) return StatusCode(ok.StatusCode ?? StatusCodes.Status200OK, ok.Value);
        return PublicRefusal(answer.Result);
    }
}
