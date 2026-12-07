using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Assistant;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/picture-documents</c>: a picture document and its layers and canvas. Every
/// route runs the editor's own actions through <see cref="IImageDocumentCommands"/> (the adapter the assistant uses),
/// so project access, validation, the revision check and retention are the editor's. A refusal keeps the editor's code.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/picture-documents")]
public sealed class PublicPictureDocumentsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IImageDocumentCommands commands;

    public PublicPictureDocumentsController(
        IProjectAccessService projectAccess,
        IImageDocumentCommands commands)
    {
        _projectAccess = projectAccess;
        this.commands = commands;
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string DocumentExample =
        """{"id":"5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11","projectId":"8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55","name":"Thumbnail","sourceFileId":null,"revision":1,"canvasWidth":1280,"canvasHeight":720,"backgroundColor":"#101820","layers":[],"createdAt":"2026-01-01T10:00:00Z","updatedAt":"2026-01-01T10:00:00Z"}""";

    private const string LayerExample =
        """{"id":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","zOrder":2,"role":"overlay","kind":"text","label":"Title","sourceFileId":null,"mimeType":"image/png","width":null,"height":null,"opacity":1,"transform":{"x":0,"y":0,"scale":1,"rotation":0,"flipX":false,"flipY":false},"visible":true,"locked":false,"blendMode":"normal","text":{"text":"Launch day","fontFamily":"Chakra Petch","fontWeight":700,"fontSize":96,"lineHeight":1.05,"letterSpacing":0,"align":"left","color":"#ffffff","stroke":null,"shadow":null,"maxWidth":null,"uppercase":false},"hasMatte":false,"crop":null,"createdAt":"2026-01-01T10:00:00Z"}""";

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("")]
    [PublicOperationId("pictureDocuments.create")]
    [PublicApiExample(201, DocumentExample, Request = """{"name":"Thumbnail","width":1280,"height":720,"backgroundColor":"#101820"}""")]
    [ProducesResponseType(typeof(PublicPictureDocumentView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Create(
        Guid projectId, [FromBody] PublicCreatePictureDocumentRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Guid? source = null;
        if (!string.IsNullOrWhiteSpace(request?.SourceFileId))
        {
            if (!Guid.TryParse(request.SourceFileId, out Guid parsed))
                return InvalidRequest("sourceFileId must be a file id.");
            source = parsed;
        }

        ImageCommandOutcome outcome = await commands.CreateDocumentAsync(
            projectId, new CreateEditImageDocumentRequest(source, request?.Name, request?.Width, request?.Height, request?.BackgroundColor), ct);
        return outcome.Ok ? StatusCode(StatusCodes.Status201Created, ToView(outcome.Read<EditImageDocumentDto>()!)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("{documentId:guid}")]
    [PublicOperationId("pictureDocuments.get")]
    [PublicApiExample(200, DocumentExample)]
    [ProducesResponseType(typeof(PublicPictureDocumentView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, Guid documentId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome outcome = await commands.GetDocumentAsync(projectId, documentId, ct);
        return outcome.Ok ? Ok(ToView(outcome.Read<EditImageDocumentDto>()!)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPatch("{documentId:guid}")]
    [PublicOperationId("pictureDocuments.canvas.update")]
    [PublicApiExample(200, DocumentExample, Request = """{"canvasWidth":1920,"canvasHeight":1080,"backgroundColor":"#000000"}""")]
    [ProducesResponseType(typeof(PublicPictureDocumentView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> UpdateCanvas(
        Guid projectId, Guid documentId, [FromBody] PublicChangePictureCanvasRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A body is required.");
        ImageCommandOutcome outcome = await commands.UpdateDocumentAsync(
            projectId, documentId,
            new UpdateEditImageDocumentRequest(request.Name, request.CanvasWidth, request.CanvasHeight, request.BackgroundColor, request.BaseRevision), ct);
        return outcome.Ok ? Ok(ToView(outcome.Read<EditImageDocumentDto>()!)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("{documentId:guid}/layers/text")]
    [PublicOperationId("pictureDocuments.layers.addText")]
    [PublicApiExample(201, LayerExample, Request = """{"text":{"text":"Launch day","fontSize":96,"color":"#ffffff"},"role":"overlay"}""")]
    [ProducesResponseType(typeof(PublicPictureLayerView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> AddTextLayer(
        Guid projectId, Guid documentId, [FromBody] PublicAddTextLayerRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request?.Text is null) return InvalidRequest("text is required.");
        ImageCommandOutcome outcome = await commands.CreateTextLayerAsync(
            projectId, documentId, new CreateTextLayerRequest(ToApp(request.Text), ToApp(request.Transform), request.Role, request.Label), ct);
        return outcome.Ok ? StatusCode(StatusCodes.Status201Created, ToView(outcome.Read<EditImageLayerDto>()!)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPatch("{documentId:guid}/layers/{layerId:guid}")]
    [PublicOperationId("pictureDocuments.layers.edit")]
    [PublicApiExample(200, LayerExample, Request = """{"opacity":0.8,"visible":true}""")]
    [ProducesResponseType(typeof(PublicPictureLayerView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> EditLayer(
        Guid projectId, Guid documentId, Guid layerId, [FromBody] PublicEditPictureLayerRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("A body is required.");
        ImageCommandOutcome outcome = await commands.UpdateLayerAsync(
            projectId, documentId, layerId,
            new UpdateEditImageLayerRequest(
                request.Role, request.ZOrder, request.Opacity, ToApp(request.Transform), request.BaseRevision, request.Visible,
                request.Locked, request.BlendMode, request.Label, request.Text is null ? null : ToApp(request.Text), ToApp(request.Crop)),
            ct);
        return outcome.Ok ? Ok(ToView(outcome.Read<EditImageLayerDto>()!)) : Refused(outcome);
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpDelete("{documentId:guid}/layers/{layerId:guid}")]
    [PublicOperationId("pictureDocuments.layers.delete")]
    [PublicApiExample(200, """{"layerId":"c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10","deleted":true}""")]
    [ProducesResponseType(typeof(PublicDeletedPictureLayerView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteLayer(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        ImageCommandOutcome outcome = await commands.DeleteLayerAsync(projectId, documentId, layerId, ct);
        return outcome.Ok ? Ok(new PublicDeletedPictureLayerView(Id(layerId), true)) : Refused(outcome);
    }

    private ObjectResult Refused(ImageCommandOutcome outcome) =>
        PublicRefusal(new ObjectResult(outcome.Body is { } body ? System.Text.Json.Nodes.JsonNode.Parse(body.GetRawText()) : null)
        {
            StatusCode = outcome.StatusCode
        });

    internal static PublicPictureDocumentView ToView(EditImageDocumentDto d) => new(
        Id(d.Id), Id(d.ProjectId), d.Name, d.SourceProjectFileId is { } source ? Id(source) : null, d.Revision,
        d.CanvasWidth, d.CanvasHeight, d.BackgroundColor, [.. d.Layers.Select(ToView)], Utc(d.CreatedAt), Utc(d.UpdatedAt));

    internal static PublicPictureLayerView ToView(EditImageLayerDto l) => new(
        Id(l.Id), l.ZOrder, l.Role, Camel(l.Kind), l.Label, l.SourceProjectFileId is { } source ? Id(source) : null, l.MimeType,
        l.Width, l.Height, l.Opacity, ToView(l.Transform), l.Visible, l.Locked, l.BlendMode, TextOf(l), l.HasMatte,
        l.Crop is { } crop ? new PublicPictureCrop(crop.X, crop.Y, crop.W, crop.H) : null, Utc(l.CreatedAt));

    private static PublicPictureText? TextOf(EditImageLayerDto layer)
    {
        if (layer.Content is not { ValueKind: JsonValueKind.Object } content
            || !string.Equals(layer.Kind, "text", StringComparison.OrdinalIgnoreCase))
            return null;
        TextContentDto? text = content.Deserialize<TextContentDto>(Web);
        return text is null
            ? null
            : new PublicPictureText(
                text.Text, text.FontFamily, text.FontWeight, text.FontSize, text.LineHeight, text.LetterSpacing, text.Align, text.Color,
                text.Stroke is { } stroke ? new PublicPictureStroke(stroke.Color, stroke.Width) : null,
                text.Shadow is { } shadow ? new PublicPictureShadow(shadow.Color, shadow.Blur, shadow.OffsetX, shadow.OffsetY) : null,
                text.MaxWidth, text.Uppercase);
    }

    private static PublicPictureTransform ToView(EditImageLayerTransformDto t) => new(t.X, t.Y, t.Scale, t.Rotation, t.FlipX, t.FlipY);

    private static EditImageLayerTransformDto? ToApp(PublicPictureTransform? t) =>
        t is null ? null : new EditImageLayerTransformDto(t.X, t.Y, t.Scale, t.Rotation, t.FlipX, t.FlipY);

    private static EditImageLayerCropDto? ToApp(PublicPictureCrop? c) => c is null ? null : new EditImageLayerCropDto(c.X, c.Y, c.W, c.H);

    private static TextContentDto ToApp(PublicPictureText t) => new(
        t.Text, t.FontFamily, t.FontWeight, t.FontSize, t.LineHeight, t.LetterSpacing, t.Align, t.Color,
        t.Stroke is { } stroke ? new TextStrokeDto(stroke.Color, stroke.Width) : null,
        t.Shadow is { } shadow ? new TextShadowDto(shadow.Color, shadow.Blur, shadow.OffsetX, shadow.OffsetY) : null,
        t.MaxWidth, t.Uppercase);
}
