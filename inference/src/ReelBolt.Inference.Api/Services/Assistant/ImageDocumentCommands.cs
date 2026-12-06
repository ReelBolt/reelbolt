using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Background;
using ReelBolt.Shared.Data.Models.Billing;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>What one picture-document command answered: the HTTP status the editor would have seen, and its body.</summary>
public sealed record ImageCommandOutcome(int StatusCode, JsonElement? Body)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public bool Ok => StatusCode is >= 200 and < 300;

    /// <summary>The body's <c>message</c> (or <c>error</c>), the plain sentence every refusal of these routes carries.</summary>
    public string? Message =>
        Body is { ValueKind: JsonValueKind.Object } body
            ? (body.TryGetProperty("message", out JsonElement m) && m.ValueKind == JsonValueKind.String ? m.GetString()
                : body.TryGetProperty("error", out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null)
            : null;

    /// <summary>The body's <c>code</c>, when it has one.</summary>
    public string? Code =>
        Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("code", out JsonElement c) && c.ValueKind == JsonValueKind.String
            ? c.GetString()
            : null;

    public T? Read<T>() => Body is { } body ? body.Deserialize<T>(Web) : default;
}

/// <summary>
/// The picture-document commands the platform assistant may perform, routed through the SAME controller
/// actions the editor calls — so validation, the revision bump, retention marks, vendor dispatch,
/// transparency carry-over, metering and the project access check (which each action performs itself)
/// are exactly the editor's, not a second copy that could drift. See <see cref="ControllerImageDocumentCommands"/>.
/// </summary>
public interface IImageDocumentCommands
{
    /// <summary>Create a picture document from one of the project's images, with that image as its base layer.</summary>
    Task<ImageCommandOutcome> CreateDocumentAsync(Guid projectId, CreateEditImageDocumentRequest request, CancellationToken ct);

    /// <summary>One picture document with its layers, as the editor reads it.</summary>
    Task<ImageCommandOutcome> GetDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(404, null));

    /// <summary>A layer's own pixels as the editor serves them (the stream, or its refusal).</summary>
    Task<Microsoft.AspNetCore.Mvc.IActionResult> GetLayerImageAsync(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct) =>
        Task.FromResult<Microsoft.AspNetCore.Mvc.IActionResult>(new Microsoft.AspNetCore.Mvc.NotFoundResult());

    Task<ImageCommandOutcome> CreateTextLayerAsync(Guid projectId, Guid documentId, CreateTextLayerRequest request, CancellationToken ct);

    Task<ImageCommandOutcome> UpdateLayerAsync(Guid projectId, Guid documentId, Guid layerId, UpdateEditImageLayerRequest request, CancellationToken ct);

    Task<ImageCommandOutcome> DeleteLayerAsync(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct);

    Task<ImageCommandOutcome> UpdateDocumentAsync(Guid projectId, Guid documentId, UpdateEditImageDocumentRequest request, CancellationToken ct);

    Task<ImageCommandOutcome> RunOperationAsync(Guid projectId, Guid documentId, EditImageOperationRequest request, CancellationToken ct);

    /// <summary>
    /// The same operation run for a tool that established, under the one media rule
    /// (<see cref="ReelBolt.Inference.Api.Services.Avatars.IMediaEgressCallPermission"/>), that THIS call may send the
    /// subjects' pictures (<paramref name="mediaEgressGrantedBy"/>, a <c>MediaEgressPermission.By*</c> word) although the
    /// project's consent is not recorded. The default ignores the grant (fail closed: the operation then needs the
    /// project's consent as before); the real adapter hands it to the controller for this one call.
    /// </summary>
    Task<ImageCommandOutcome> RunOperationAsync(
        Guid projectId, Guid documentId, EditImageOperationRequest request, string mediaEgressGrantedBy, CancellationToken ct) =>
        RunOperationAsync(projectId, documentId, request, ct);

    Task<ImageCommandOutcome> SegmentSubjectAsync(Guid projectId, Guid documentId, SegmentSubjectRequest request, CancellationToken ct);

    /// <summary>
    /// Store a mask PNG the server drew (the assistant's "erase this area") at a key shaped exactly like one
    /// <c>assets/upload-url</c> issues for the document, with the same 24-hour retention mark, and return the key.
    /// </summary>
    Task<string> StoreMaskAsync(Guid projectId, Guid organizationId, Guid documentId, byte[] png, CancellationToken ct);

    /// <summary>Every picture of the project, newest first, without layers.</summary>
    Task<ImageCommandOutcome> ListDocumentsAsync(Guid projectId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>A copy of a picture ("Copy of ..."), its layer images copied under the new picture.</summary>
    Task<ImageCommandOutcome> DuplicateDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>Deletes a picture and its layers the way the editor does (a soft delete the retention sweep later reclaims).</summary>
    Task<ImageCommandOutcome> DeleteDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>Places one of the project's images as the top layer.</summary>
    Task<ImageCommandOutcome> CreateLayerFromFileAsync(Guid projectId, Guid documentId, CreateImageLayerFromFileRequest request, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>Replaces a layer's matte with a PNG, the editor's own action (size, format and revision checks included).</summary>
    Task<ImageCommandOutcome> PutLayerMatteAsync(Guid projectId, Guid documentId, Guid layerId, byte[] png, int? baseRevision, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    Task<ImageCommandOutcome> DeleteLayerMatteAsync(Guid projectId, Guid documentId, Guid layerId, int? baseRevision, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    Task<ImageCommandOutcome> ListExportsAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>
    /// Stages a rendered picture the way <c>assets/upload-url</c> would (same key shape, same retention mark) and registers it
    /// as an export of the document through the editor's own export action.
    /// </summary>
    Task<ImageCommandOutcome> CreateExportAsync(
        Guid projectId, Guid organizationId, Guid documentId, byte[] image, string contentType, int width, int height, string? fileName, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));

    /// <summary>How many pictures show a project file's photo.</summary>
    Task<ImageCommandOutcome> GetPictureUsageAsync(Guid projectId, Guid fileId, CancellationToken ct) =>
        Task.FromResult(new ImageCommandOutcome(501, null));
}

/// <summary>
/// <see cref="IImageDocumentCommands"/> over the real controllers, instantiated in the current request's
/// scope with <see cref="ActivatorUtilities"/>: the same constructor the router would use, the same
/// <see cref="Microsoft.AspNetCore.Http.HttpContext"/> (so usage attribution and the caller are the
/// request's own). Deliberately an adapter rather than a refactor of the three controllers into services:
/// it reuses every rule they enforce without moving any of them.
/// </summary>
public sealed class ControllerImageDocumentCommands : IImageDocumentCommands
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly IServiceProvider _services;
    private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor? _httpContext;

    public ControllerImageDocumentCommands(IServiceProvider services, Microsoft.AspNetCore.Http.IHttpContextAccessor? httpContext = null)
    {
        _services = services;
        _httpContext = httpContext;
    }

    public async Task<ImageCommandOutcome> CreateDocumentAsync(Guid projectId, CreateEditImageDocumentRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().Create(projectId, request, ct));

    public async Task<ImageCommandOutcome> GetDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().Get(projectId, documentId, ct));

    public Task<Microsoft.AspNetCore.Mvc.IActionResult> GetLayerImageAsync(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct) =>
        Controller<EditImageDocumentsController>().GetLayerImage(projectId, documentId, layerId, ct);

    public async Task<ImageCommandOutcome> CreateTextLayerAsync(Guid projectId, Guid documentId, CreateTextLayerRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().CreateTextLayer(projectId, documentId, request, ct));

    public async Task<ImageCommandOutcome> UpdateLayerAsync(Guid projectId, Guid documentId, Guid layerId, UpdateEditImageLayerRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().UpdateLayer(projectId, documentId, layerId, request, ct));

    public async Task<ImageCommandOutcome> DeleteLayerAsync(Guid projectId, Guid documentId, Guid layerId, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().DeleteLayer(projectId, documentId, layerId, ct));

    public async Task<ImageCommandOutcome> UpdateDocumentAsync(Guid projectId, Guid documentId, UpdateEditImageDocumentRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().UpdateDocument(projectId, documentId, request, ct));

    public async Task<ImageCommandOutcome> RunOperationAsync(Guid projectId, Guid documentId, EditImageOperationRequest request, CancellationToken ct) =>
        From(await Controller<EditImageOperationsController>().RunOperation(projectId, documentId, request, ct));

    public async Task<ImageCommandOutcome> RunOperationAsync(
        Guid projectId, Guid documentId, EditImageOperationRequest request, string mediaEgressGrantedBy, CancellationToken ct)
    {
        EditImageOperationsController controller = Controller<EditImageOperationsController>();
        // For this one controller instance and this one call only: the instance is discarded after it.
        controller.InProcessMediaEgressGrant = mediaEgressGrantedBy;
        return From(await controller.RunOperation(projectId, documentId, request, ct));
    }

    public async Task<ImageCommandOutcome> SegmentSubjectAsync(Guid projectId, Guid documentId, SegmentSubjectRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().SegmentSubject(projectId, documentId, request, ct));

    public Task<string> StoreMaskAsync(Guid projectId, Guid organizationId, Guid documentId, byte[] png, CancellationToken ct) =>
        StoreEditorObjectAsync(projectId, organizationId, documentId, "mask", ".png", "image/png", png, ct);

    private async Task<string> StoreEditorObjectAsync(
        Guid projectId, Guid organizationId, Guid documentId, string purpose, string extension, string contentType, byte[] bytes, CancellationToken ct)
    {
        IAmazonS3 s3 = _services.GetRequiredService<IAmazonS3>();
        IConfiguration configuration = _services.GetRequiredService<IConfiguration>();
        InferenceApiDbContext db = _services.GetRequiredService<InferenceApiDbContext>();

        string key = $"{EditImageDocumentSupport.EditorPrefix(projectId, documentId)}{purpose}-{Guid.NewGuid()}{extension}";
        using (MemoryStream body = new(bytes, writable: false))
        {
            PutObjectRequest put = new()
            {
                BucketName = configuration["MinIO:BucketName"] ?? "reelforge",
                Key = key,
                InputStream = body,
                ContentType = contentType,
                AutoCloseStream = false
            };
            put.Metadata["category"] = "agentFiles";
            await s3.PutObjectAsync(put, ct);
        }

        // The same horizon an editor-issued upload gets: ripe 24 hours from now.
        int graceDays = Math.Clamp(configuration.GetValue("Billing:StorageRetention:GraceDays", StorageRetentionService.DefaultGraceDays), 0, 365);
        db.StorageRetentionMarks.Add(new StorageRetentionMark
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            ProjectId = projectId,
            StorageKey = key,
            Category = "agentFiles",
            MarkedAt = DateTime.UtcNow.AddHours(24).AddDays(-graceDays)
        });
        await db.SaveChangesAsync(ct);
        return key;
    }

    public async Task<ImageCommandOutcome> ListDocumentsAsync(Guid projectId, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().List(projectId, ct));

    public async Task<ImageCommandOutcome> DuplicateDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().Duplicate(projectId, documentId, ct));

    public async Task<ImageCommandOutcome> DeleteDocumentAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().Delete(projectId, documentId, ct));

    public async Task<ImageCommandOutcome> CreateLayerFromFileAsync(
        Guid projectId, Guid documentId, CreateImageLayerFromFileRequest request, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().CreateImageLayerFromFile(projectId, documentId, request, ct));

    public async Task<ImageCommandOutcome> PutLayerMatteAsync(
        Guid projectId, Guid documentId, Guid layerId, byte[] png, int? baseRevision, CancellationToken ct)
    {
        EditImageDocumentsController controller = Controller<EditImageDocumentsController>(isolated: true);
        controller.Request.Body = new MemoryStream(png, writable: false);
        controller.Request.ContentLength = png.LongLength;
        controller.Request.ContentType = "image/png";
        return From(await controller.PutLayerMatte(projectId, documentId, layerId, baseRevision, ct));
    }

    public async Task<ImageCommandOutcome> DeleteLayerMatteAsync(
        Guid projectId, Guid documentId, Guid layerId, int? baseRevision, CancellationToken ct) =>
        From(await Controller<EditImageDocumentsController>().DeleteLayerMatte(projectId, documentId, layerId, baseRevision, ct));

    public async Task<ImageCommandOutcome> ListExportsAsync(Guid projectId, Guid documentId, CancellationToken ct) =>
        From(await Controller<EditImageAssetsController>().ListExports(projectId, documentId, ct));

    public async Task<ImageCommandOutcome> CreateExportAsync(
        Guid projectId, Guid organizationId, Guid documentId, byte[] image, string contentType, int width, int height, string? fileName, CancellationToken ct)
    {
        if (!EditImageDocumentSupport.ExportFormats.TryGetValue(contentType, out string? extension))
            return new ImageCommandOutcome(400, JsonSerializer.SerializeToElement(new { message = $"an export is one of: {string.Join(", ", EditImageDocumentSupport.ExportFormats.Keys)}." }));

        string key = await StoreEditorObjectAsync(projectId, organizationId, documentId, "export", extension, contentType.ToLowerInvariant(), image, ct);
        return From(await Controller<EditImageAssetsController>().CreateExport(
            projectId, documentId, new CreateEditImageExportRequest(key, width, height, fileName), ct));
    }

    public async Task<ImageCommandOutcome> GetPictureUsageAsync(Guid projectId, Guid fileId, CancellationToken ct) =>
        From(await Controller<ProjectFilesController>().GetPictureUsage(projectId, fileId, ct));

    private T Controller<T>(bool isolated = false) where T : ControllerBase
    {
        T controller = ActivatorUtilities.CreateInstance<T>(_services);
        Microsoft.AspNetCore.Http.HttpContext? live = _httpContext?.HttpContext;
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = isolated
                ? new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = live?.RequestServices ?? _services, User = live?.User ?? new System.Security.Claims.ClaimsPrincipal() }
                : live ?? new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = _services }
        };
        return controller;
    }

    internal static ImageCommandOutcome From<T>(ActionResult<T> result) =>
        result.Result is { } inner ? From(inner) : new ImageCommandOutcome(200, Serialize(result.Value));

    internal static ImageCommandOutcome From(IActionResult result) => result switch
    {
        ObjectResult o => new ImageCommandOutcome(o.StatusCode ?? 200, Serialize(o.Value)),
        StatusCodeResult s => new ImageCommandOutcome(s.StatusCode, null),
        ForbidResult => new ImageCommandOutcome(403, null),
        ChallengeResult => new ImageCommandOutcome(401, null),
        _ => new ImageCommandOutcome(200, null)
    };

    private static JsonElement? Serialize(object? value) =>
        value is null ? null : JsonSerializer.SerializeToElement(value, value.GetType(), Web);
}
