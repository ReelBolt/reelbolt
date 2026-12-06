using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The picture routes that manage whole pictures and what they hold: list, copy and delete a picture, place an image
/// as a layer, set or remove a layer's mask, record and list exports, and how many pictures show a file. Copy, delete,
/// list and place run the editor's own actions through <see cref="IImageDocumentCommands"/>; the mask and the export
/// read a project file, so they run the assistant's own tools (<see cref="IPublicPictureToolRunner"/>), which check the
/// file, its size and the picture before writing through the same editor actions.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicPictureManagementController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IImageDocumentCommands commands;
    private readonly IPublicPictureToolRunner runner;
    private readonly InferenceApiDbContext db;

    public PublicPictureManagementController(
        IProjectAccessService projectAccess,
        IImageDocumentCommands commands,
        IPublicPictureToolRunner runner,
        InferenceApiDbContext db)
    {
        this.db = db;
        _projectAccess = projectAccess;
        this.commands = commands;
        this.runner = runner;
    }

    private const string ListExample =
        """[{"id":"5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11","name":"Thumbnail","sourceFileId":null,"revision":4,"layerCount":3,"createdAt":"2026-01-01T10:00:00Z","updatedAt":"2026-01-02T09:30:00Z"}]""";

    private const string DocumentExample =
        """{"id":"5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11","projectId":"8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55","name":"Copy of Thumbnail","sourceFileId":null,"revision":1,"canvasWidth":1280,"canvasHeight":720,"backgroundColor":"#101820","layers":[],"createdAt":"2026-01-01T10:00:00Z","updatedAt":"2026-01-01T10:00:00Z"}""";

    private const string LayerExample =
        """{"id":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","zOrder":4,"role":"overlay","kind":"image","label":"logo.png","sourceFileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22","mimeType":"image/png","width":200,"height":100,"opacity":1,"transform":{"x":0,"y":0,"scale":1,"rotation":0,"flipX":false,"flipY":false},"visible":true,"locked":false,"blendMode":"normal","text":null,"hasMatte":false,"crop":null,"createdAt":"2026-01-01T10:00:00Z"}""";

    private const string ExportExample =
        """{"id":"3d9c8f10-6e0a-4f6b-9a0c-6a1e2d3b4c5d","fileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22","width":1280,"height":720,"revision":4,"createdAt":"2026-01-02T09:30:00Z"}""";

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("picture-documents")]
    [PublicOperationId("pictureDocuments.list")]
    [PublicApiExample(200, "{\"data\":" + ListExample + ",\"nextCursor\":null}")]
    [ProducesResponseType(typeof(PublicApiPage<PublicPictureSummaryView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        DateTime? at = null;
        Guid after = Guid.Empty;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PublicApiPagination.TryDecodeCursor(cursor, out DateTime decodedAt, out after))
                return InvalidRequest("The cursor is not valid.");
            at = decodedAt;
        }

        ImageCommandOutcome outcome = await commands.ListDocumentsAsync(projectId, ct);
        if (!outcome.Ok) return Refused(outcome);
        IEnumerable<EditImageDocumentSummaryDto> ordered = (outcome.Read<List<EditImageDocumentSummaryDto>>() ?? [])
            .OrderByDescending(d => d.UpdatedAt).ThenByDescending(d => d.Id);
        if (at is { } cursorAt)
            ordered = ordered.Where(d => d.UpdatedAt < cursorAt || (d.UpdatedAt == cursorAt && d.Id.CompareTo(after) < 0));
        int take = PublicApiPagination.NormalizeLimit(limit);
        List<EditImageDocumentSummaryDto> rows = [.. ordered.Take(take + 1)];
        bool more = rows.Count > take;
        if (more) rows.RemoveAt(rows.Count - 1);
        string? next = more ? PublicApiPagination.EncodeCursor(rows[^1].UpdatedAt, rows[^1].Id) : null;
        return Ok(new PublicApiPage<PublicPictureSummaryView>([.. rows.Select(d => new PublicPictureSummaryView(
            Id(d.Id), d.Name, d.SourceProjectFileId is { } source ? Id(source) : null, d.Revision, d.LayerCount, Utc(d.CreatedAt), Utc(d.UpdatedAt)))], next));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("picture-documents/{documentId:guid}/duplicate")]
    [PublicOperationId("pictureDocuments.duplicate")]
    [PublicApiExample(201, DocumentExample)]
    [ProducesResponseType(typeof(PublicPictureDocumentView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Duplicate(Guid projectId, Guid documentId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome outcome = await commands.DuplicateDocumentAsync(projectId, documentId, ct);
        return outcome.Ok
            ? StatusCode(StatusCodes.Status201Created, PublicPictureDocumentsController.ToView(outcome.Read<EditImageDocumentDto>()!))
            : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpDelete("picture-documents/{documentId:guid}")]
    [PublicOperationId("pictureDocuments.delete")]
    [PublicApiExample(200, """{"documentId":"5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11","deleted":true}""")]
    [ProducesResponseType(typeof(PublicDeletedPictureView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Delete(Guid projectId, Guid documentId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome outcome = await commands.DeleteDocumentAsync(projectId, documentId, ct);
        return outcome.Ok ? Ok(new PublicDeletedPictureView(Id(documentId), true)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("picture-documents/{documentId:guid}/layers/from-file")]
    [PublicOperationId("pictureDocuments.layers.addFromFile")]
    [PublicApiExample(201, LayerExample, Request = """{"fileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22","role":"overlay","label":"logo.png"}""")]
    [ProducesResponseType(typeof(PublicPictureLayerView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> AddLayerFromFile(
        Guid projectId, Guid documentId, [FromBody] PublicLayerFromFileRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!Guid.TryParse(request?.FileId, out Guid fileId)) return InvalidRequest("fileId must be a file id.");
        ImageCommandOutcome outcome = await commands.CreateLayerFromFileAsync(
            projectId, documentId, new CreateImageLayerFromFileRequest(fileId, request!.Role, request.Label), ct);
        return outcome.Ok
            ? StatusCode(StatusCodes.Status201Created, PublicPictureDocumentsController.ToView(outcome.Read<EditImageLayerDto>()!))
            : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPut("picture-documents/{documentId:guid}/layers/{layerId:guid}/matte")]
    [PublicOperationId("pictureDocuments.layers.matte.set")]
    [PublicApiExample(200, """{"layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","hasMatte":true,"summary":"masked \"Photo\" with \"mask.png\""}""", Request = """{"fileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22"}""")]
    [ProducesResponseType(typeof(PublicMatteView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SetMatte(
        Guid projectId, Guid documentId, Guid layerId, [FromBody] PublicSetMatteRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!Guid.TryParse(request?.FileId, out Guid fileId)) return InvalidRequest("fileId must be a PNG project file id.");
        (JsonObject? answer, ObjectResult? refusal) = await ProposeAndApplyAsync(
            "SetPictureLayerMatte", projectId, documentId, new Dictionary<string, object?> { ["layerId"] = layerId, ["fileId"] = fileId }, ct);
        return refusal ?? Ok(new PublicMatteView(Id(layerId), true, Text(answer!, "summary") ?? string.Empty));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpDelete("picture-documents/{documentId:guid}/layers/{layerId:guid}/matte")]
    [PublicOperationId("pictureDocuments.layers.matte.delete")]
    [PublicApiExample(200, """{"layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","hasMatte":false,"summary":"removed the mask of \"Photo\""}""")]
    [ProducesResponseType(typeof(PublicMatteView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteMatte(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome document = await commands.GetDocumentAsync(projectId, documentId, ct);
        if (!document.Ok) return Refused(document);
        string? name = document.Read<EditImageDocumentDto>()?.Layers.FirstOrDefault(l => l.Id == layerId)?.Label;
        ImageCommandOutcome outcome = await commands.DeleteLayerMatteAsync(projectId, documentId, layerId, null, ct);
        return outcome.Ok ? Ok(new PublicMatteView(Id(layerId), false, $"removed the mask of \"{name ?? "the layer"}\"")) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("picture-documents/{documentId:guid}/exports")]
    [PublicOperationId("pictureDocuments.exports.create")]
    [PublicApiExample(201, """{"fileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22","file":"thumbnail.png","width":1280,"height":720,"summary":"recorded an export of \"Thumbnail\""}""", Request = """{"fileId":"9e2c7b40-1d3a-4f5e-8a6b-7c8d9e0f1a2b","fileName":"thumbnail.png"}""")]
    [ProducesResponseType(typeof(PublicCreatedExportView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateExport(
        Guid projectId, Guid documentId, [FromBody] PublicCreateExportRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!Guid.TryParse(request?.FileId, out Guid fileId)) return InvalidRequest("fileId must be the id of the rendered image file.");
        Dictionary<string, object?> args = new() { ["fileId"] = fileId, ["fileName"] = request!.FileName };
        (JsonObject? answer, ObjectResult? refusal) = await ProposeAndApplyAsync("ExportPicture", projectId, documentId, args, ct);
        if (refusal is not null) return refusal;
        return StatusCode(StatusCodes.Status201Created, new PublicCreatedExportView(
            Text(answer!, "fileId"), Text(answer!, "file"), Whole(answer!, "width"), Whole(answer!, "height"), Text(answer!, "summary") ?? string.Empty));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("picture-documents/{documentId:guid}/exports")]
    [PublicOperationId("pictureDocuments.exports.list")]
    [PublicApiExample(200, "{\"data\":[" + ExportExample + "],\"nextCursor\":null}")]
    [ProducesResponseType(typeof(PublicApiPage<PublicPictureExportView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ListExports(
        Guid projectId, Guid documentId, [FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        DateTime? at = null;
        Guid after = Guid.Empty;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PublicApiPagination.TryDecodeCursor(cursor, out DateTime decodedAt, out after))
                return InvalidRequest("The cursor is not valid.");
            at = decodedAt;
        }

        ImageCommandOutcome outcome = await commands.ListExportsAsync(projectId, documentId, ct);
        if (!outcome.Ok) return Refused(outcome);
        List<EditImageExportDto> all = outcome.Read<List<EditImageExportDto>>() ?? [];
        HashSet<Guid> servable = [.. (await PictureExportFiles.ServableNamesAsync(db, projectId, all, ct)).Keys];
        IEnumerable<EditImageExportDto> ordered = all.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id);
        if (at is { } cursorAt)
            ordered = ordered.Where(e => e.CreatedAt < cursorAt || (e.CreatedAt == cursorAt && e.Id.CompareTo(after) < 0));
        int take = PublicApiPagination.NormalizeLimit(limit);
        List<EditImageExportDto> rows = [.. ordered.Take(take + 1)];
        bool more = rows.Count > take;
        if (more) rows.RemoveAt(rows.Count - 1);
        string? next = more ? PublicApiPagination.EncodeCursor(rows[^1].CreatedAt, rows[^1].Id) : null;
        return Ok(new PublicApiPage<PublicPictureExportView>([.. rows.Select(e => new PublicPictureExportView(
            Id(e.Id), e.ProjectFileId is { } file && servable.Contains(file) ? Id(file) : null, e.Width, e.Height, e.Revision, Utc(e.CreatedAt)))], next));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("files/{fileId:guid}/picture-usage")]
    [PublicOperationId("files.pictureUsage")]
    [PublicApiExample(200, """{"fileId":"0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22","pictures":2}""")]
    [ProducesResponseType(typeof(PublicPictureUsageView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> PictureUsage(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome outcome = await commands.GetPictureUsageAsync(projectId, fileId, ct);
        return outcome.Ok ? Ok(new PublicPictureUsageView(Id(fileId), outcome.Read<PictureUsageResponse>()?.Pictures ?? 0)) : Refused(outcome);
    }

    private async Task<(JsonObject? Answer, ObjectResult? Refusal)> ProposeAndApplyAsync(
        string pair, Guid projectId, Guid documentId, Dictionary<string, object?> args, CancellationToken ct)
    {
        JsonObject proposal = await runner.InvokeAsync("Propose" + pair, projectId, documentId, args, ct);
        if (Refusal(proposal) is { } proposalRefusal) return (null, proposalRefusal);
        args["confirmationToken"] = Text(proposal, "confirmationToken");
        JsonObject answer = await runner.InvokeAsync("Apply" + pair, projectId, documentId, args, ct);
        return Refusal(answer) is { } refusal ? (null, refusal) : (answer, null);
    }

    private ObjectResult Refused(ImageCommandOutcome outcome) =>
        PublicRefusal(new ObjectResult(outcome.Body is { } body ? JsonNode.Parse(body.GetRawText()) : null)
        {
            StatusCode = outcome.StatusCode
        });

    private ObjectResult? Refusal(JsonObject answer) => PublicToolRefusals.From(answer) is { } refusal
        ? PublicError(refusal.Status, refusal.Code, refusal.Message, refusal.Extras)
        : null;

    private static int Whole(JsonObject node, string name) => node[name] is JsonValue v && v.TryGetValue(out int n) ? n : 0;

    private static string? Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue(out string? text) ? text
        : node[name] is { } other and not JsonObject and not JsonArray ? other.ToString() : null;
}
