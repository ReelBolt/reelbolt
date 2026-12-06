using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Graphics;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The paid and read-only picture routes of <c>/api/public/v1/projects/{projectId}/picture-documents/{documentId}</c>:
/// the AI tools list, every AI operation with a stated quote first, designed graphics, a look at a picture, a batch
/// layer delete and a layer's pixels. The AI routes run the assistant's own tools as the API caller
/// (<see cref="IPublicPictureToolRunner"/>): the quote is the tool's proposal, the run is its apply, so project
/// access, the subject and media consent rules, the credit hold (402) and the billing metering are the tools' own.
/// Media egress is never granted here: a call that needs it is refused with <see cref="MediaEgressRefusedCode"/>.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/picture-documents/{documentId:guid}")]
public sealed class PublicPictureOperationsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IPublicPictureToolRunner runner;
    private readonly IImageDocumentCommands commands;
    private readonly IGraphicDesignService graphics;

    public PublicPictureOperationsController(
        IProjectAccessService projectAccess,
        IPublicPictureToolRunner runner,
        IImageDocumentCommands commands,
        IGraphicDesignService graphics)
    {
        _projectAccess = projectAccess;
        this.runner = runner;
        this.commands = commands;
        this.graphics = graphics;
    }

    public const string MediaEgressRefusedCode = "MEDIA_EGRESS_NOT_ALLOWED";
    public const string EstimateRequiredCode = "ESTIMATE_REQUIRED";
    public const string EstimateStaleCode = "ESTIMATE_STALE";
    public const string InsufficientCreditsCode = "INSUFFICIENT_CREDITS";
    public const string GraphicRateLimitedCode = "GRAPHIC_RATE_LIMITED";
    public const string GraphicNotRevisableCode = "GRAPHIC_NOT_REVISABLE";

    private const string EstimateExample =
        """{"summary":"Run erase on \"Photo\".","estimatedCost":{"credits":0.5,"lowCredits":null,"highCredits":null,"requiredCredits":null,"note":"About 0.5 credits per run."},"estimateToken":"8f1c0e2a","paid":true,"needsVerifiedEmail":null}""";

    private const string OpsRequestExample =
        """{"baseRevision":3,"ops":[{"op":"addText","layer":"Title","text":"Launch day","fontSize":96,"x":80,"y":120},{"op":"editLayer","layer":"Photo","opacity":0.9,"crop":{"x":0,"y":0,"w":1,"h":0.8}},{"op":"reorder","layer":"Title","position":5}]}""";

    private const string OpsReceiptExample =
        """{"revision":4,"previousRevision":3,"summary":"applied 3 edits to \"Thumbnail\"","steps":[{"step":1,"op":"addText","layer":"Title","did":"added the text \"Launch day\""},{"step":2,"op":"editLayer","layer":"Photo","did":"changed opacity, crop"},{"step":3,"op":"reorder","layer":"Title","did":"moved \"Title\" to position 5"}],"inverse":[{"op":"reorder","layer":"Title","position":4},{"op":"editLayer","layer":"Photo","opacity":1,"crop":{"x":0,"y":0,"w":1,"h":1}},{"op":"deleteLayer","layer":"Title"}],"irreversible":[]}""";

    private const string CheckExample =
        """{"revision":4,"canvas":{"width":1280,"height":720,"background":"#101820"},"layerCount":3,"visibleLayerCount":3,"clean":false,"findings":[{"layer":"Title","issue":"partlyOffCanvas","detail":"The layer is partly off the canvas: about 80% of it shows."}],"findingsNotShown":0}""";

    private const string OperationBody =
        """{"tool":"erase","layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","area":{"left":0.1,"top":0.1,"right":0.4,"bottom":0.4}}""";

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("tools")]
    [PublicOperationId("pictureDocuments.tools")]
    [PublicApiExample(200, """{"tools":[{"tool":"erase","what":"Removes what is in an area of a picture layer.","needs":"layerId and area","available":true,"unavailableBecause":null,"estimatedCost":{"credits":0.5,"lowCredits":null,"highCredits":null,"requiredCredits":null,"note":"About 0.5 credits per run."}}],"note":"Every tool is a paid call."}""")]
    [ProducesResponseType(typeof(PublicPictureToolsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Tools(Guid projectId, Guid documentId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        JsonObject answer = await runner.InvokeAsync("ListPictureTools", projectId, documentId, Args(), ct);
        if (Refusal(answer) is { } refusal) return refusal;
        List<PublicPictureToolView> tools = [];
        foreach (JsonNode? node in answer["tools"] as JsonArray ?? [])
            if (node is JsonObject tool)
                tools.Add(new PublicPictureToolView(
                    Text(tool, "tool") ?? string.Empty, Text(tool, "what") ?? string.Empty, Text(tool, "needs") ?? string.Empty,
                    tool["available"]?.GetValue<bool>() ?? false, Text(tool, "unavailableBecause"), Cost(tool["estimatedCost"])));
        return Ok(new PublicPictureToolsView(tools, Text(answer, "note")));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("operations/quote")]
    [PublicOperationId("pictureDocuments.operations.quote")]
    [PublicApiExample(200, EstimateExample, Request = OperationBody)]
    [ProducesResponseType(typeof(PublicOperationEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateOperation(
        Guid projectId, Guid documentId, [FromBody] PublicPictureOperationRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (OperationArgs(request) is not { } args) return InvalidRequest("tool is required and every id must be valid.");
        JsonObject answer = await runner.InvokeAsync("ProposeRunPictureTool", projectId, documentId, args, ct);
        return Refusal(answer) ?? EstimateView(answer);
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("operations")]
    [PublicOperationId("pictureDocuments.operations.run")]
    [PublicApiExample(200, """{"summary":"ran erase on \"Photo\"","layerIds":["c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"],"notice":null}""", Request = OperationBody)]
    [ProducesResponseType(typeof(PublicOperationResultView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> RunOperation(
        Guid projectId, Guid documentId, [FromBody] PublicPictureOperationRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (OperationArgs(request) is not { } args) return InvalidRequest("tool is required and every id must be valid.");
        if (string.IsNullOrWhiteSpace(request!.EstimateToken))
            return PublicError(StatusCodes.Status400BadRequest, EstimateRequiredCode, "Get an estimate first and send its estimateToken with the same body.");
        args["confirmationToken"] = request.EstimateToken;
        JsonObject answer = await runner.InvokeAsync("ApplyRunPictureTool", projectId, documentId, args, ct);
        if (Refusal(answer) is { } refusal) return refusal;
        return Ok(new PublicOperationResultView(
            Text(answer, "summary") ?? string.Empty,
            [.. (answer["layerIds"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? string.Empty).Where(s => s.Length > 0)],
            Text(answer, "notice")));
    }

    private const string CutOutBody =
        """{"prompt":"the car","points":[{"x":420,"y":310,"label":1}],"boxes":[{"xMin":100,"yMin":80,"xMax":900,"yMax":600}]}""";

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("subjects/quote")]
    [PublicOperationId("pictureDocuments.subjects.quote")]
    [PublicApiExample(200, EstimateExample, Request = CutOutBody)]
    [ProducesResponseType(typeof(PublicOperationEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateCutOut(
        Guid projectId, Guid documentId, [FromBody] PublicCutOutRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (CutOutArgs(request) is not { } args) return InvalidRequest("layerId must be a layer id.");
        JsonObject answer = await runner.InvokeAsync("ProposeCutOutPictureSubject", projectId, documentId, args, ct);
        return Refusal(answer) ?? EstimateView(answer);
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("subjects")]
    [PublicOperationId("pictureDocuments.subjects.cutOut")]
    [PublicApiExample(200, """{"summary":"cut 1 subject layer out of \"Photo\"","layerIds":["c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"],"notice":null}""", Request = CutOutBody)]
    [ProducesResponseType(typeof(PublicOperationResultView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CutOutSubjects(
        Guid projectId, Guid documentId, [FromBody] PublicCutOutRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (CutOutArgs(request) is not { } args) return InvalidRequest("layerId must be a layer id.");
        if (string.IsNullOrWhiteSpace(request!.EstimateToken))
            return PublicError(StatusCodes.Status400BadRequest, EstimateRequiredCode, "Get an estimate first and send its estimateToken with the same body.");
        args["confirmationToken"] = request.EstimateToken;
        JsonObject answer = await runner.InvokeAsync("ApplyCutOutPictureSubject", projectId, documentId, args, ct);
        if (Refusal(answer) is { } refusal) return refusal;
        return Ok(new PublicOperationResultView(
            Text(answer, "summary") ?? string.Empty,
            [.. (answer["layers"] as JsonArray ?? []).OfType<JsonObject>().Select(l => Text(l, "layerId") ?? string.Empty).Where(s => s.Length > 0)],
            null));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("graphics/quote")]
    [PublicOperationId("pictureDocuments.graphics.quote")]
    [PublicApiExample(200, EstimateExample, Request = """{"description":"SALE 50%","placement":"top-right"}""")]
    [ProducesResponseType(typeof(PublicOperationEstimateView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EstimateGraphic(
        Guid projectId, Guid documentId, [FromBody] PublicGraphicRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (GraphicArgs(request) is not { } args) return InvalidRequest("description is required and revisesLayerId must be a layer id.");
        JsonObject answer = await runner.InvokeAsync("ProposeDesignGraphic", projectId, documentId, args, ct);
        return Refusal(answer) ?? EstimateView(answer);
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("graphics")]
    [PublicOperationId("pictureDocuments.graphics.create")]
    [PublicApiExample(202, """{"graphicId":"3e8a1f40-2b5c-4d77-8a10-9c4f2b6d7e01","status":"queued","summary":"started designing a graphic"}""", Request = """{"description":"SALE 50%","placement":"top-right","estimateToken":"8f1c0e2a"}""")]
    [ProducesResponseType(typeof(PublicGraphicQueuedView), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> CreateGraphic(
        Guid projectId, Guid documentId, [FromBody] PublicGraphicRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (GraphicArgs(request) is not { } args) return InvalidRequest("description is required and revisesLayerId must be a layer id.");
        if (string.IsNullOrWhiteSpace(request!.EstimateToken))
            return PublicError(StatusCodes.Status400BadRequest, EstimateRequiredCode, "Get an estimate first and send its estimateToken with the same body.");
        args["confirmationToken"] = request.EstimateToken;
        JsonObject answer = await runner.InvokeAsync("ApplyDesignGraphic", projectId, documentId, args, ct);
        if (Refusal(answer) is { } refusal) return refusal;
        return StatusCode(StatusCodes.Status202Accepted, new PublicGraphicQueuedView(
            Text(answer, "graphicId") ?? string.Empty, Camel(Text(answer, "status") ?? "queued"), Text(answer, "summary") ?? string.Empty));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("graphics/{graphicId:guid}")]
    [PublicOperationId("pictureDocuments.graphics.get")]
    [PublicApiExample(200, """{"id":"3e8a1f40-2b5c-4d77-8a10-9c4f2b6d7e01","documentId":"5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11","status":"completed","description":"SALE 50%","frameWidth":512,"frameHeight":256,"placement":"top-right","revisesLayerId":null,"layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","summary":"Designed a sale badge"}""")]
    [ProducesResponseType(typeof(PublicGraphicJobView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetGraphic(Guid projectId, Guid documentId, Guid graphicId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } failure) return PublicRefusal(failure);
        ImageGraphicJobDto? job = await graphics.GetAsync(access.Project!, documentId, graphicId, ct);
        return job is null
            ? NotFoundError("The graphic was not found.")
            : Ok(new PublicGraphicJobView(
                Id(job.Id), Id(job.DocumentId), Camel(job.Status), job.Description, job.FrameWidth, job.FrameHeight, job.Placement,
                job.RevisesLayerId is { } revised ? Id(revised) : null, job.LayerId is { } layer ? Id(layer) : null, job.Summary));
    }

    [RequireScope(ApiScopes.RunsExecute)]
    [HttpPost("look")]
    [PublicOperationId("pictureDocuments.look")]
    [PublicApiExample(200, """{"layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","layer":"Photo","model":"vision","answer":"A person at a desk.","truncated":false}""", Request = """{"question":"What is in this picture?"}""")]
    [ProducesResponseType(typeof(PublicLookView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status402PaymentRequired)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Look(Guid projectId, Guid documentId, [FromBody] PublicLookRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Dictionary<string, object?> args = Args();
        if (!string.IsNullOrWhiteSpace(request?.LayerId))
        {
            if (!Guid.TryParse(request.LayerId, out Guid layer)) return InvalidRequest("layerId must be a layer id.");
            args["layerId"] = layer;
        }

        args["question"] = request?.Question;
        args["allowMediaEgress"] = request?.AllowMediaEgress;
        JsonObject answer = await runner.InvokeAsync(PublicPictureToolRunner.LookTool, projectId, documentId, args, ct);
        if (Refusal(answer) is { } refusal) return refusal;
        return Ok(new PublicLookView(
            Text(answer, "layerId"), Text(answer, "layer") ?? string.Empty, Text(answer, "model") ?? string.Empty,
            Text(answer, "answer") ?? string.Empty, answer["truncated"]?.GetValue<bool>() ?? false));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("layers/delete")]
    [PublicOperationId("pictureDocuments.layers.deleteMany")]
    [PublicApiExample(200, """{"deleted":["c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"]}""", Request = """{"layerIds":["c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"]}""")]
    [ProducesResponseType(typeof(PublicDeletePictureLayersView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteLayers(
        Guid projectId, Guid documentId, [FromBody] PublicDeletePictureLayersRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request?.LayerIds is not { Count: > 0 and <= 50 } ids)
            return InvalidRequest("layerIds needs between 1 and 50 layer ids.");
        List<Guid> parsed = [];
        foreach (string id in ids)
        {
            if (!Guid.TryParse(id, out Guid layer)) return InvalidRequest("Every layer id must be valid.");
            parsed.Add(layer);
        }

        ImageCommandOutcome document = await commands.GetDocumentAsync(projectId, documentId, ct);
        if (!document.Ok) return Refused(document);
        HashSet<Guid> existing = [.. (document.Read<EditImageDocumentDto>()?.Layers ?? []).Select(l => l.Id)];
        if (parsed.Any(l => !existing.Contains(l))) return NotFoundError("A layer was not found.");

        List<string> deleted = [];
        foreach (Guid layer in parsed.Distinct())
        {
            ImageCommandOutcome outcome = await commands.DeleteLayerAsync(projectId, documentId, layer, ct);
            if (!outcome.Ok)
                return PublicError(
                    outcome.StatusCode, outcome.Code ?? PublicApiErrorCodes.ForStatus(outcome.StatusCode),
                    outcome.Message ?? PublicApiErrorCodes.MessageForStatus(outcome.StatusCode), new { deleted });
            deleted.Add(Id(layer));
        }

        return Ok(new PublicDeletePictureLayersView(deleted));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("ops")]
    [PublicOperationId("pictureDocuments.ops.apply")]
    [PublicApiExample(200, OpsReceiptExample, Request = OpsRequestExample)]
    [ProducesResponseType(typeof(PublicApplyPictureOpsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> ApplyOps(
        Guid projectId, Guid documentId, [FromBody] PublicApplyPictureOpsRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request?.BaseRevision is not { } baseRevision) return InvalidRequest("baseRevision is required.");
        if (request.Ops is not { Count: > 0 }) return InvalidRequest("ops needs at least one step.");
        Dictionary<string, object?> args = Args();
        args["ops"] = request.Ops;
        args["baseRevision"] = baseRevision;
        JsonObject proposal = await runner.InvokeAsync("ProposePictureOps", projectId, documentId, args, ct);
        if (Refusal(proposal) is { } proposalRefusal) return proposalRefusal;
        args["confirmationToken"] = Text(proposal, "confirmationToken");
        JsonObject answer = await runner.InvokeAsync("ApplyPictureOps", projectId, documentId, args, ct);
        if (Refusal(answer) is { } refusal) return refusal;
        return Ok(new PublicApplyPictureOpsView(
            Whole(answer, "revision"),
            Whole(answer, "previousRevision"),
            Text(answer, "summary") ?? string.Empty,
            [.. (answer["steps"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new PublicPictureOpStep(
                Whole(s, "step"), Text(s, "op") ?? string.Empty, Text(s, "layer"), Text(s, "did") ?? string.Empty))],
            answer["inverse"]?.Deserialize<List<PictureOp>>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [],
            [.. (answer["irreversible"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? string.Empty)]));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("check")]
    [PublicOperationId("pictureDocuments.check")]
    [PublicApiExample(200, CheckExample)]
    [ProducesResponseType(typeof(PublicPictureCheckView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Check(Guid projectId, Guid documentId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        JsonObject answer = await runner.InvokeAsync("CheckPicture", projectId, documentId, Args(), ct);
        if (Refusal(answer) is { } refusal) return refusal;
        JsonObject canvas = answer["canvas"] as JsonObject ?? [];
        return Ok(new PublicPictureCheckView(
            Whole(answer, "revision"),
            new PublicPictureCheckCanvas(Whole(canvas, "width"), Whole(canvas, "height"), Text(canvas, "background") ?? "transparent"),
            Whole(answer, "layerCount"),
            Whole(answer, "visibleLayerCount"),
            answer["clean"]?.GetValue<bool>() ?? false,
            [.. (answer["findings"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new PublicPictureFinding(
                Text(f, "layer") ?? string.Empty, Text(f, "issue") ?? string.Empty, Text(f, "detail") ?? string.Empty))],
            Whole(answer, "findingsNotShown")));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("layers/{layerId:guid}/image")]
    [PublicOperationId("pictureDocuments.layers.image")]
    [Produces("image/png", "image/jpeg", "image/webp")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> LayerImage(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        IActionResult result = await commands.GetLayerImageAsync(projectId, documentId, layerId, ct);
        IActionResult shaped = ShapeLayerImage(result, Response);
        return shaped is ObjectResult or StatusCodeResult ? PublicRefusal(shaped) : shaped;
    }

    /// <summary>The editor's answer as the public one: the pixels stream with the safe-content headers and range support.</summary>
    public static IActionResult ShapeLayerImage(IActionResult editorResult, HttpResponse response)
    {
        if (editorResult is not FileStreamResult file) return editorResult;
        SafeContentPolicy.ApplySecurityHeaders(response);
        return new FileStreamResult(file.FileStream, file.ContentType) { EnableRangeProcessing = true };
    }

    private ObjectResult Refused(ImageCommandOutcome outcome) =>
        PublicRefusal(new ObjectResult(outcome.Body is { } body ? JsonNode.Parse(body.GetRawText()) : null)
        {
            StatusCode = outcome.StatusCode
        });

    private static Dictionary<string, object?> Args() => [];

    private static int Whole(JsonObject node, string name) => node[name] is JsonValue v && v.TryGetValue(out int n) ? n : 0;

    private static string? Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue(out string? text) ? text
        : node[name] is { } other and not JsonObject and not JsonArray ? other.ToString() : null;

    private static PublicCreditEstimate? Cost(JsonNode? node) => node is JsonObject o
        ? new PublicCreditEstimate(Number(o, "credits"), Number(o, "lowCredits"), Number(o, "highCredits"), Number(o, "requiredCredits"), Text(o, "note"))
        : null;

    private static double? Number(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out double d) ? d : null;

    private ActionResult EstimateView(JsonObject answer) => Ok(new PublicOperationEstimateView(
        Text(answer, "summary") ?? string.Empty,
        Cost(answer["estimatedCost"]) ?? new PublicCreditEstimate(null, null, null, null, null),
        Text(answer, "confirmationToken") ?? string.Empty,
        answer["paid"]?.GetValue<bool>() ?? true,
        answer["needsVerifiedEmail"]?.GetValue<bool>()));

    private static Dictionary<string, object?>? OperationArgs(PublicPictureOperationRequest? r)
    {
        if (r is null || string.IsNullOrWhiteSpace(r.Tool)) return null;
        Dictionary<string, object?> args = new()
        {
            ["tool"] = r.Tool.Trim(),
            ["prompt"] = r.Prompt,
            ["top"] = r.Top,
            ["right"] = r.Right,
            ["bottom"] = r.Bottom,
            ["left"] = r.Left,
            ["factor"] = r.Factor,
            ["width"] = r.Width,
            ["height"] = r.Height,
            ["subjects"] = r.Subjects is null ? null : JsonSerializer.SerializeToElement(r.Subjects),
            ["allowMediaEgress"] = r.AllowMediaEgress,
            ["area"] = r.Area is null ? null : JsonSerializer.SerializeToElement(new PictureArea(r.Area.Left, r.Area.Top, r.Area.Right, r.Area.Bottom))
        };
        if (!string.IsNullOrWhiteSpace(r.LayerId))
        {
            if (!Guid.TryParse(r.LayerId, out Guid layer)) return null;
            args["layerId"] = layer;
        }

        if (r.ReferenceFileIds is { Count: > 0 } references)
        {
            List<Guid> ids = [];
            foreach (string reference in references)
            {
                if (!Guid.TryParse(reference, out Guid file)) return null;
                ids.Add(file);
            }

            args["referenceProjectFileIds"] = JsonSerializer.SerializeToElement(ids);
        }

        return args;
    }

    private static Dictionary<string, object?>? CutOutArgs(PublicCutOutRequest? r)
    {
        if (r is null) return null;
        Dictionary<string, object?> args = new()
        {
            ["prompt"] = r.Prompt,
            ["returnMultipleMasks"] = r.ReturnMultipleMasks,
            ["maxMasks"] = r.MaxMasks,
            ["points"] = r.Points is null ? null : JsonSerializer.SerializeToElement(r.Points.Select(p => new CutOutPoint(p.X, p.Y, p.Label))),
            ["boxes"] = r.Boxes is null ? null : JsonSerializer.SerializeToElement(r.Boxes.Select(b => new CutOutBox(b.XMin, b.YMin, b.XMax, b.YMax)))
        };
        if (!string.IsNullOrWhiteSpace(r.LayerId))
        {
            if (!Guid.TryParse(r.LayerId, out Guid layer)) return null;
            args["layerId"] = layer;
        }

        return args;
    }

    private static Dictionary<string, object?>? GraphicArgs(PublicGraphicRequest? r)
    {
        if (r is null || string.IsNullOrWhiteSpace(r.Description)) return null;
        Dictionary<string, object?> args = new()
        {
            ["description"] = r.Description,
            ["placement"] = r.Placement,
            ["width"] = r.Width,
            ["height"] = r.Height
        };
        if (!string.IsNullOrWhiteSpace(r.RevisesLayerId))
        {
            if (!Guid.TryParse(r.RevisesLayerId, out Guid layer)) return null;
            args["revisesLayerId"] = layer;
        }

        return args;
    }

    /// <summary>The tool's refusal ({ error, code? }) as a named public refusal, or null when the tool answered.</summary>
    private ObjectResult? Refusal(JsonObject answer) => PublicToolRefusals.From(answer) is { } refusal
        ? PublicError(refusal.Status, refusal.Code, refusal.Message, refusal.Extras)
        : null;
}
