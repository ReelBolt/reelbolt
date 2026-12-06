using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// Audio cleanup, video enhance, object effects and media overlays. Each runs the shared assistant tool as an API caller, so
/// the plan feature, the verified email, the credit preflight (402 <c>INSUFFICIENT_CREDITS</c>) and the project's existing
/// consent are the app's own. A hosted AI target, a hosted enhance engine and an object search answer by name when the
/// project has not already consented (<c>NEEDS_CUSTOMER_OK</c>, <c>OBJECT_CONSENT_REQUIRED</c>); no route ever records
/// consent. A paid action needs the <c>confirmationToken</c> its estimate route returned.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicMediaActionsController : PublicToolControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;

    public PublicMediaActionsController(
        InferenceApiDbContext db, IProjectAccessService projectAccess, IPublicToolInvoker tools)
        : base(tools)
    {
        _db = db;
        _projectAccess = projectAccess;
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("media/{mediaRef}/audio-cleanup/estimate")]
    [PublicOperationId("projects.media.cleanup.estimate")]
    [PublicApiExample(200, """{"confirmationToken":"<token>","summary":"Clean the audio of interview.mp4 (remove hum). It is free.","free":true,"credits":null,"hosted":null,"source":"interview.mp4","seconds":null}""", Request = """{"target":"Hum"}""")]
    [ProducesResponseType(typeof(PublicMediaEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateCleanup(Guid projectId, string mediaRef, [FromBody] PublicAudioCleanupRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (MediaArguments(mediaRef) is not { } source) return InvalidMediaRef();
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ProposeCleanAudio", projectId, CleanupArguments(source, request), ct);
        return refusal ?? Ok(Estimate(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("media/{mediaRef}/audio-cleanup")]
    [PublicOperationId("projects.media.cleanup")]
    [PublicApiExample(202, """{"executionId":"7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02","state":"queued","status":null,"summary":null,"hosted":null,"credits":null,"target":"Hum","source":"interview.mp4"}""", Request = """{"target":"Hum","confirmationToken":"<token>"}""")]
    [ProducesResponseType(typeof(PublicMediaStartedView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Cleanup(Guid projectId, string mediaRef, [FromBody] PublicAudioCleanupRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (string.IsNullOrWhiteSpace(request.ConfirmationToken)) return EstimateRequired();
        if (MediaArguments(mediaRef) is not { } source) return InvalidMediaRef();
        Dictionary<string, object?> arguments = CleanupArguments(source, request);
        arguments["confirmationToken"] = request.ConfirmationToken;
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ApplyCleanAudio", projectId, arguments, ct);
        return refusal ?? Accepted(Started(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("media/{mediaRef}/video-enhance/estimate")]
    [PublicOperationId("projects.media.enhance.estimate")]
    [PublicApiExample(200, """{"confirmationToken":"<token>","summary":"Upscale of clip.mp4 (12 s long). About 1.2 credits.","free":false,"credits":1.2,"hosted":true,"source":"clip.mp4","seconds":12}""", Request = """{"op":"Upscale","engine":"Hosted","upscaleFactor":2}""")]
    [ProducesResponseType(typeof(PublicMediaEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateEnhance(Guid projectId, string mediaRef, [FromBody] PublicVideoEnhanceRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (MediaArguments(mediaRef) is not { } source) return InvalidMediaRef();
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ProposeEnhanceVideo", projectId, EnhanceArguments(source, request), ct);
        return refusal ?? Ok(Estimate(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("media/{mediaRef}/video-enhance")]
    [PublicOperationId("projects.media.enhance")]
    [PublicApiExample(202, """{"executionId":"7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02","state":"queued","status":null,"summary":null,"hosted":true,"credits":1.2,"target":"Upscale","source":null}""", Request = """{"op":"Upscale","engine":"Hosted","upscaleFactor":2,"confirmationToken":"<token>"}""")]
    [ProducesResponseType(typeof(PublicMediaStartedView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Enhance(Guid projectId, string mediaRef, [FromBody] PublicVideoEnhanceRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (string.IsNullOrWhiteSpace(request.ConfirmationToken)) return EstimateRequired();
        if (MediaArguments(mediaRef) is not { } source) return InvalidMediaRef();
        Dictionary<string, object?> arguments = EnhanceArguments(source, request);
        arguments["confirmationToken"] = request.ConfirmationToken;
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ApplyEnhanceVideo", projectId, arguments, ct);
        return refusal ?? Accepted(Started(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("timelines/{timelineId:guid}/object-effects/estimate")]
    [PublicOperationId("timelines.objectEffects.estimate")]
    [PublicApiExample(200, """{"confirmationToken":"<token>","summary":"Blur the license plate in 2 clips of Main cut; about 0.6 credits.","free":false,"credits":0.6,"hosted":null,"source":"street.mp4","seconds":null}""", Request = """{"objectDescription":"the license plate","effect":"Blur","fileName":"street.mp4"}""")]
    [ProducesResponseType(typeof(PublicMediaEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateObjectEffect(Guid projectId, Guid timelineId, [FromBody] PublicObjectEffectRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (await TimelineNameAsync(projectId, timelineId, ct) is not { } timeline) return NotFoundError("The timeline was not found.");
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ProposeObjectEffect", projectId, EffectArguments(timeline, request), ct);
        return refusal ?? Ok(Estimate(answer!));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("timelines/{timelineId:guid}/object-effects")]
    [PublicOperationId("timelines.objectEffects.create")]
    [PublicApiExample(202, """{"executionId":null,"state":null,"status":"queued","summary":"Started looking for the license plate in street.mp4.","hosted":null,"credits":null,"target":null,"source":null}""", Request = """{"objectDescription":"the license plate","effect":"Blur","fileName":"street.mp4","confirmationToken":"<token>"}""")]
    [ProducesResponseType(typeof(PublicMediaStartedView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateObjectEffect(Guid projectId, Guid timelineId, [FromBody] PublicObjectEffectRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request is null) return InvalidRequest("A request body is required.");
        if (string.IsNullOrWhiteSpace(request.ConfirmationToken)) return EstimateRequired();
        if (await TimelineNameAsync(projectId, timelineId, ct) is not { } timeline) return NotFoundError("The timeline was not found.");
        Dictionary<string, object?> arguments = EffectArguments(timeline, request);
        arguments["confirmationToken"] = request.ConfirmationToken;
        (JsonObject? answer, ObjectResult? refusal) = await RunToolAsync("ApplyObjectEffect", projectId, arguments, ct);
        return refusal ?? Accepted(Started(answer!));
    }

    [RequireScope(ApiScopes.WorkflowsWrite)]
    [HttpPost("workflows/{workflowId:guid}/steps/{stepOrder:int}/media-overlays")]
    [PublicOperationId("workflows.steps.mediaOverlay.set")]
    [PublicApiExample(200, """{"workflowId":"5c4b3a29-1f0e-4d8c-b7a6-958473625140","stepOrder":3,"stepLabel":"Compile","mediaFileName":"logo.png","form":"Inset"}""", Request = """{"mediaFileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","form":"Inset","anchor":"BottomRight","startSec":2,"endSec":8}""")]
    [ProducesResponseType(typeof(PublicMediaOverlayView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> SetMediaOverlay(
        Guid projectId, Guid workflowId, int stepOrder, [FromBody] PublicMediaOverlayRequest? request, CancellationToken ct)
    {
        if (await EditAsync(projectId, ct) is { } denied) return denied;
        if (request?.MediaFileId is not { } mediaFileId) return InvalidRequest("mediaFileId is required.");
        if (!await _db.WorkflowDefinitions.AsNoTracking().AnyAsync(w => w.Id == workflowId && w.ProjectId == projectId, ct))
            return NotFoundError("The workflow was not found.");

        Dictionary<string, object?> arguments = new(StringComparer.Ordinal)
        {
            ["mediaFileId"] = mediaFileId,
            ["workflowId"] = workflowId,
            ["stepOrder"] = stepOrder,
            ["form"] = request.Form,
            ["anchor"] = request.Anchor,
            ["size"] = request.Size,
            ["startSec"] = request.StartSec,
            ["endSec"] = request.EndSec,
            ["opacity"] = request.Opacity,
            ["cardAudio"] = request.CardAudio,
            ["audio"] = request.Audio,
            ["audioLevel"] = request.AudioLevel
        };
        (JsonObject? proposal, ObjectResult? refusal) = await RunToolAsync("ProposeSetMediaOverlay", projectId, arguments, ct);
        if (refusal is not null) return refusal;
        arguments["confirmationToken"] = Text(proposal!, "confirmationToken");
        (JsonObject? done, refusal) = await RunToolAsync("ApplySetMediaOverlay", projectId, arguments, ct);
        if (refusal is not null) return refusal;
        return Ok(new PublicMediaOverlayView(
            Text(done!, "workflowId") ?? Id(workflowId), Count(done!, "stepOrder") ?? stepOrder, Text(done!, "stepLabel"),
            Text(done!, "mediaFileName"), Text(done!, "form")));
    }

    private async Task<ObjectResult?> EditAsync(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        return access.Failure is { } denied ? PublicRefusal(denied) : null;
    }

    private async Task<string?> TimelineNameAsync(Guid projectId, Guid timelineId, CancellationToken ct) =>
        await _db.EditTimelines.AsNoTracking()
            .Where(t => t.Id == timelineId && t.ProjectId == projectId)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(ct);

    private ObjectResult EstimateRequired() => PublicError(
        StatusCodes.Status400BadRequest, EstimateRequiredCode,
        "This action may cost credits. Ask for its estimate first (the same body to the estimate route) and send the confirmationToken it returns.");

    private ObjectResult InvalidMediaRef() =>
        InvalidRequest("mediaRef must be file:{fileId} for a project file or step_result:{outputId} for a finished render.");

    private static Dictionary<string, object?>? MediaArguments(string mediaRef)
    {
        int colon = mediaRef.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || !Guid.TryParse(mediaRef[(colon + 1)..], out Guid id)) return null;
        return mediaRef[..colon] switch
        {
            "file" => new Dictionary<string, object?>(StringComparer.Ordinal) { ["fileId"] = id },
            "step_result" => new Dictionary<string, object?>(StringComparer.Ordinal) { ["outputId"] = id },
            _ => null
        };
    }

    private static Dictionary<string, object?> CleanupArguments(Dictionary<string, object?> source, PublicAudioCleanupRequest request)
    {
        Dictionary<string, object?> arguments = new(source, StringComparer.Ordinal) { ["target"] = request.Target, ["outputKind"] = request.OutputKind };
        return arguments;
    }

    private static Dictionary<string, object?> EnhanceArguments(Dictionary<string, object?> source, PublicVideoEnhanceRequest r) =>
        new(source, StringComparer.Ordinal)
        {
            ["op"] = r.Op,
            ["engine"] = r.Engine,
            ["upscaleFactor"] = r.UpscaleFactor,
            ["targetHeight"] = r.TargetHeight,
            ["frameMultiplier"] = r.FrameMultiplier,
            ["denoiseStrength"] = r.DenoiseStrength,
            ["keepGrain"] = r.KeepGrain,
            ["shutterAngle"] = r.ShutterAngle,
            ["targetAspect"] = r.TargetAspect,
            ["marginLeft"] = r.MarginLeft,
            ["marginRight"] = r.MarginRight,
            ["marginTop"] = r.MarginTop,
            ["marginBottom"] = r.MarginBottom,
            ["prompt"] = r.Prompt
        };

    private static Dictionary<string, object?> EffectArguments(string timelineName, PublicObjectEffectRequest r) => new(StringComparer.Ordinal)
    {
        ["objectDescription"] = r.ObjectDescription,
        ["effect"] = r.Effect,
        ["timelineName"] = timelineName,
        ["fileName"] = r.FileName,
        ["strength"] = r.Strength,
        ["everythingExceptObject"] = r.EverythingExceptObject
    };

    private static PublicMediaEstimateView Estimate(JsonObject answer)
    {
        JsonNode? credits = answer["credits"] ?? (answer["estimate"] as JsonObject)?["credits"];
        double? amount = credits is JsonValue v && v.TryGetValue(out double number) && number > 0 ? number : null;
        double? seconds = answer["seconds"] is JsonValue s && s.TryGetValue(out double length) ? length : null;
        bool? hosted = answer["hosted"] is JsonValue h && h.TryGetValue(out bool isHosted) ? isHosted : null;
        return new PublicMediaEstimateView(
            Text(answer, "confirmationToken") ?? string.Empty, Text(answer, "summary"), amount is null, amount, hosted,
            Text(answer, "source") ?? Text(answer, "fileName"), seconds);
    }

    private static PublicMediaStartedView Started(JsonObject answer)
    {
        JsonNode? credits = answer["credits"];
        double? amount = credits is JsonValue v && v.TryGetValue(out double number) && number > 0 ? number : null;
        return new PublicMediaStartedView(
            Text(answer, "executionId"), Text(answer, "state"), Text(answer, "status"), Text(answer, "summary"),
            answer["hosted"] is JsonValue h && h.TryGetValue(out bool hosted) ? hosted : null, amount,
            Text(answer, "target") ?? Text(answer, "op"), Text(answer, "source"));
    }
}
