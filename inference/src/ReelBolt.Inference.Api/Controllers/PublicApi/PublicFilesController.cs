using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Moderation;
using ReelBolt.Inference.Api.Services.Outputs;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Uploads;
using ReelBolt.Shared;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Text;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects/{projectId}/files</c>. Thin over the services the dashboard's
/// <c>ProjectFilesController</c> calls, with the same gate order: project access first, then the email gate
/// (import), then the service, which owns the quota and size rules.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/files")]
public sealed class PublicFilesController : PublicResourceControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IDirectUploadService? _directUploads;
    private readonly IDirectUploadFinalizer? _finalizer;
    private readonly IUrlImportService? _urlImport;
    private readonly IOutputLinkService? _links;
    private readonly IProjectFileDeletionService _deletion;
    private readonly PublishModeration? _publishModeration;
    private readonly IFileStorageService? _fileStorage;
    private readonly AssistantFileTools? _fileTools;

    public PublicFilesController(
        InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        IProjectFileDeletionService deletion,
        IDirectUploadService? directUploads = null, IDirectUploadFinalizer? finalizer = null,
        IUrlImportService? urlImport = null, IOutputLinkService? links = null,
        PublishModeration? publishModeration = null, IFileStorageService? fileStorage = null,
        AssistantFileTools? fileTools = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _deletion = deletion;
        _directUploads = directUploads;
        _finalizer = finalizer;
        _urlImport = urlImport;
        _links = links;
        _publishModeration = publishModeration;
        _fileStorage = fileStorage;
        _fileTools = fileTools;
    }

    private string CallerKey => _currentUser.UserId.ToString("D");

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.list")]
    [PublicApiExample(200, """{"data":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"createdAt":"2026-12-06T10:00:00Z","status":"ok"}],"nextCursor":"eyJ2IjoxfQ"}""")]
    [HttpGet]
    [ProducesResponseType(typeof(PublicApiPage<PublicFileView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(
        Guid projectId, [FromQuery] int? limit, [FromQuery] string? cursor,
        [FromQuery] string? pathPrefix, [FromQuery] string? mimePrefix, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        int take = PublicApiPagination.NormalizeLimit(limit);
        IQueryable<ProjectFile> query = _db.ProjectFiles.AsNoTracking()
            .Where(f => f.ProjectId == projectId
                        && f.CsamStatus != CsamScanStatus.Quarantined
                        && f.ModerationStatus != FileModerationStatus.Quarantined);
        if (!string.IsNullOrEmpty(pathPrefix))
            query = query.Where(f => f.OriginalPath != null && f.OriginalPath.StartsWith(pathPrefix));
        if (!string.IsNullOrEmpty(mimePrefix))
            query = query.Where(f => f.MimeType.StartsWith(mimePrefix));
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PublicApiPagination.TryDecodeCursor(cursor, out DateTime at, out Guid after))
                return InvalidRequest("The cursor is not valid.");
            query = query.Where(f => f.UploadedAt < at || (f.UploadedAt == at && f.Id.CompareTo(after) < 0));
        }

        List<ProjectFile> rows = await query.OrderByDescending(f => f.UploadedAt).ThenByDescending(f => f.Id)
            .Take(take + 1).ToListAsync(ct);
        bool more = rows.Count > take;
        if (more) rows.RemoveAt(rows.Count - 1);
        string? next = more ? PublicApiPagination.EncodeCursor(rows[^1].UploadedAt, rows[^1].Id) : null;

        // A file whose bytes are not served is left out of the list like a missing one.
        HashSet<Guid> held = await OutputGate.HeldFileIdsAsync(_db, projectId, rows, ct);
        return Ok(new PublicApiPage<PublicFileView>([.. rows.Where(f => !held.Contains(f.Id)).Select(ToView)], next));
    }

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.get")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"createdAt":"2026-12-06T10:00:00Z","status":"ok"}""")]
    [HttpGet("{fileId:guid}")]
    [ProducesResponseType(typeof(PublicFileView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        ProjectFile? file = await FindVisibleAsync(projectId, fileId, ct);
        return file is null ? NotFoundError("The file was not found.") : Ok(ToView(file));
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [Idempotent]
    [PublicOperationId("files.upload.begin")]
    [PublicApiExample(201, """{"uploadId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","mode":"example","parts":[{"partNumber":1,"url":"https://example.com/file","expiresAt":"2026-12-06T10:00:00Z"}],"partSizeBytes":1,"headers":{"key":"example"}}""", Request = """{"fileName":"example","directoryPath":"folder/example.txt","sizeBytes":1,"mimeType":"example"}""")]
    [HttpPost("uploads")]
    [ProducesResponseType(typeof(PublicUploadView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> CreateUpload(Guid projectId, [FromBody] PublicCreateUploadRequest request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;

        if (_directUploads is null) return DirectUploadUnavailable();
        if (request?.SizeBytes is not long size || size < 0)
            return InvalidRequest("sizeBytes is required and must not be negative.");

        string? relativePath = string.IsNullOrWhiteSpace(request.DirectoryPath)
            ? null
            : request.DirectoryPath.Trim().Trim('/', '\\') + "/" + (request.FileName ?? string.Empty).Trim();
        try
        {
            DirectUploadTicket ticket = await _directUploads.CreateAsync(
                new DirectUploadRequest(projectId, project.OrganizationId, CallerKey, request.FileName ?? string.Empty,
                    relativePath, size, request.MimeType, DirectUploadService.Category), ct);

            List<PublicUploadPartView> parts = [];
            if (ticket.Mode == DirectUploadMode.SinglePut)
            {
                parts.Add(new PublicUploadPartView(1, ticket.Url ?? string.Empty,
                    DateTimeOffset.FromUnixTimeSeconds(ticket.ExpiresAtUnix).UtcDateTime));
            }
            else
            {
                for (int first = 1; first <= ticket.PartCount; first += DirectUploadService.MaxPartUrlsPerCall)
                {
                    int[] numbers = [.. Enumerable.Range(first, Math.Min(DirectUploadService.MaxPartUrlsPerCall, ticket.PartCount - first + 1))];
                    foreach (DirectUploadPartUrl part in await _directUploads.PresignPartsAsync(ticket, numbers, ct))
                        parts.Add(new PublicUploadPartView(part.PartNumber, part.Url,
                            DateTimeOffset.FromUnixTimeSeconds(part.ExpiresAtUnix).UtcDateTime));
                }
            }

            return StatusCode(StatusCodes.Status201Created, new PublicUploadView(
                PublicUploadId.Encode(ticket),
                ticket.Mode == DirectUploadMode.SinglePut ? "single" : "multipart",
                parts,
                ticket.Mode == DirectUploadMode.SinglePut ? ticket.SizeBytes : ticket.PartSizeBytes,
                ticket.Headers));
        }
        catch (DirectUploadRefusedException refused)
        {
            return Refusal(refused);
        }
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [Idempotent]
    [PublicOperationId("files.upload.complete")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"createdAt":"2026-12-06T10:00:00Z","status":"ok"}""", Request = """{"parts":[{"partNumber":1,"etag":"example"}]}""")]
    [HttpPost("uploads/{uploadId}/complete")]
    [ProducesResponseType(typeof(PublicFileView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PublicFileView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> CompleteUpload(
        Guid projectId, string uploadId, [FromBody] PublicCompleteUploadRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        if (_directUploads is null || _finalizer is null) return DirectUploadUnavailable();

        DirectUploadTicketEcho? echo = PublicUploadId.TryDecode(uploadId, projectId);
        if (echo is null || string.IsNullOrWhiteSpace(echo.UploadToken) || string.IsNullOrWhiteSpace(echo.Key) || echo.FileId == Guid.Empty)
            return InvalidUpload();
        string? expectedKey = DirectUploadService.DeriveKey(projectId, echo.FileId, echo.FileName, echo.RelativePath);
        if (expectedKey is null || !string.Equals(echo.Key, expectedKey, StringComparison.Ordinal))
            return InvalidUpload();
        DirectUploadTicket? ticket = _directUploads.Verify(echo, CallerKey);
        if (ticket is null) return InvalidUpload();

        IReadOnlyList<DirectUploadCompletedPart> parts = [.. (request?.Parts ?? [])
            .Select(p => new DirectUploadCompletedPart(p.PartNumber, p.Etag ?? string.Empty))];
        DirectUploadFinalizeResult finished = await _finalizer.FinalizeAsync(
            projectId, _currentUser.UserId, ticket, new DirectUploadCompletion(parts), ct);

        return finished.Outcome switch
        {
            DirectUploadFinalizeOutcome.Held => PublicRefusal(OutputGate.Unavailable()),
            DirectUploadFinalizeOutcome.Refused => Refusal(finished.Refused!),
            DirectUploadFinalizeOutcome.Quarantined => FileUnavailable(),
            DirectUploadFinalizeOutcome.Replayed => Ok(ToView(finished.File!)),
            _ => StatusCode(StatusCodes.Status201Created, ToView(finished.File!))
        };
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [Idempotent]
    [PublicOperationId("files.import")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"createdAt":"2026-12-06T10:00:00Z","status":"ok"}""", Request = """{"url":"https://example.com/file","fileName":"example","directoryPath":"folder/example.txt"}""")]
    [HttpPost("import")]
    [ProducesResponseType(typeof(PublicFileView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> Import(Guid projectId, [FromBody] PublicImportFileRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (EmailVerificationGate.Check(_currentUser) is { } unverified) return PublicRefusal(unverified);

        if (_urlImport is null)
            return PublicError(StatusCodes.Status501NotImplemented, "IMPORT_DISABLED",
                "This deployment does not import files from URLs.");

        UrlImportResult result = await _urlImport.ImportAsync(
            access.Project!, _currentUser.UserId, request?.Url ?? string.Empty, request?.FileName, request?.DirectoryPath, ct);
        if (result.Refusal is { } refusal)
        {
            return PublicError(refusal.StatusCode, refusal.Code, refusal.Message, new
            {
                upstreamStatus = refusal.UpstreamStatus,
                limit = refusal.LimitBytes,
                current = refusal.UsedBytes
            });
        }

        // The import's post-add path (inside UrlImportService) already scanned it.
        if (result.File!.CsamStatus == CsamScanStatus.Quarantined) return FileUnavailable();
        return StatusCode(StatusCodes.Status201Created, ToView(result.File!));
    }

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.downloadLink.get")]
    [PublicApiExample(200, """{"url":"https://example.com/file","expiresAt":"2026-12-06T10:00:00Z"}""")]
    [HttpGet("{fileId:guid}/download-link")]
    [ProducesResponseType(typeof(PublicDownloadLinkView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status501NotImplemented)]
    public async Task<ActionResult> DownloadLink(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        // The same gates, in the same order, as the dashboard download: missing or quarantined 404, held,
        // then the stored publish verdict. Only then is a link minted.
        ProjectFile? file = await _db.ProjectFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.ProjectId == projectId, ct);
        if (file is null) return NotFoundError("The file was not found.");
        if (file.CsamStatus == CsamScanStatus.Quarantined
            || file.ModerationStatus == FileModerationStatus.Quarantined) return NotFoundError("The file was not found.");
        if (await OutputGate.IsFileHeldAsync(_db, file, ct)) return PublicRefusal(OutputGate.Unavailable());
        if (_publishModeration is not null
            && await _publishModeration.GateStoredFileAsync(projectId, file.StorageKey, ct) is { } refused)
            return PublicRefusal(refused.ToRefusal(this));

        if (_links is null)
            return PublicError(StatusCodes.Status501NotImplemented, "LINKS_DISABLED", "This deployment does not mint download links.");

        // OutputLink.v1 (15 minutes by default). The link re-checks View at fetch time against this user.
        OutputLink link = _links.Create(new OutputLinkTarget(projectId, OutputLinkKind.ProjectFile, file.Id, null), _currentUser.UserId, null);
        return Ok(new PublicDownloadLinkView(link.Url, link.ExpiresAt));
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("files.delete")]
    [HttpDelete("{fileId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Delete(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;

        ProjectFile? file = await _db.ProjectFiles.FirstOrDefaultAsync(f => f.Id == fileId && f.ProjectId == projectId, ct);
        if (file is null || file.CsamStatus == CsamScanStatus.Quarantined) return NotFoundError("The file was not found.");
        if (await OutputGate.IsFileHeldAsync(_db, file, ct)) return PublicRefusal(OutputGate.Unavailable());
        if (await ReelBolt.Shared.Avatars.AvatarFileUse.FirstUseAsync(_db, projectId, [file.Id], ct) is { } avatarUse)
            return AvatarInUse(avatarUse);

        // D10 picture copies and the rest of the deletion are the one path the dashboard also takes.
        if (await _deletion.DeleteAsync(project, file, ct) is { } failure) return PublicRefusal(failure);
        return NoContent();
    }

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.content")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"content":"example","truncated":true}""")]
    [HttpGet("{fileId:guid}/content")]
    [ProducesResponseType(typeof(PublicFileContentView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> GetContent(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_fileStorage is null) return FileContentUnavailable();

        Project project = access.Project!;
        ProjectFile? file = await FindTextFileAsync(projectId, fileId, ct);
        if (file is null) return NotFoundError("The file was not found.");
        if (await TextReadRefusalAsync(project, file, ct) is { } refused) return refused;

        (string text, bool truncated) = await ReadTextAsync(project, file, AssistantFileTools.MaxReadBytes, ct);
        return Ok(new PublicFileContentView(Id(file.Id), file.OriginalFileName, file.OriginalPath, file.MimeType,
            file.SizeBytes, text, truncated));
    }

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.lines")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","startLine":1,"endLine":1,"totalLines":1,"totalChars":1,"truncated":true,"content":"example","truncatedBy":"example"}""")]
    [HttpGet("{fileId:guid}/lines")]
    [ProducesResponseType(typeof(PublicFileLinesView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> GetLines(
        Guid projectId, Guid fileId, [FromQuery] int startLine = 1, [FromQuery] int lineCount = 400,
        CancellationToken ct = default)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_fileStorage is null) return FileContentUnavailable();

        Project project = access.Project!;
        ProjectFile? file = await FindTextFileAsync(projectId, fileId, ct);
        if (file is null) return NotFoundError("The file was not found.");
        if (await TextReadRefusalAsync(project, file, ct) is { } refused) return refused;

        (string text, bool sourceTruncated) = await ReadTextAsync(project, file, AssistantFileTools.MaxContentBytes, ct);
        TextLineSlice slice = TextLineWindow.Read(text, startLine, lineCount);
        string content = slice.Content;
        int endLine = slice.EndLine;
        string? truncatedBy = null;
        if (content.Length > ProjectFileTargetedEdits.MaxReadChars)
        {
            content = content[..ProjectFileTargetedEdits.MaxReadChars];
            endLine = slice.StartLine + content.Count(c => c == '\n');
            truncatedBy = "max_chars";
        }

        return Ok(new PublicFileLinesView(Id(file.Id), file.OriginalFileName, file.OriginalPath,
            slice.StartLine, endLine, slice.TotalLines, text.Length, slice.Truncated || sourceTruncated || truncatedBy is not null,
            content, truncatedBy));
    }

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("files.outline")]
    [PublicApiExample(200, """{"kind":"example","totalLines":1,"totalChars":1,"note":"Example text","headings":[{"line":1,"level":1,"text":"example"}],"truncated":true}""")]
    [HttpGet("{fileId:guid}/outline")]
    [ProducesResponseType(typeof(PublicFileOutlineView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> GetOutline(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_fileStorage is null) return FileContentUnavailable();

        Project project = access.Project!;
        ProjectFile? file = await FindTextFileAsync(projectId, fileId, ct);
        if (file is null) return NotFoundError("The file was not found.");
        if (await TextReadRefusalAsync(project, file, ct) is { } refused) return refused;

        (string text, bool truncated) = await ReadTextAsync(project, file, AssistantFileTools.MaxContentBytes, ct);
        if (truncated)
            return PublicError(StatusCodes.Status422UnprocessableEntity, "file_too_large",
                "The file is too large to outline; read a line range instead.");
        return Content(PublicWording.Neutral(ProjectFileOutline.Build(file.OriginalFileName, text)), "application/json");
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("files.write")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"overwritten":true}""", Request = """{"content":"example","fileName":"example","directoryPath":"folder/example.txt","mimeType":"example"}""")]
    [HttpPost("text")]
    [ProducesResponseType(typeof(PublicFileWriteView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> CreateText(
        Guid projectId, [FromBody] PublicWriteFileContentRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request?.Content is null) return InvalidRequest("content is required.");
        if (string.IsNullOrWhiteSpace(request.FileName)) return InvalidRequest("fileName is required.");
        if (request.Content.Length > AssistantFileTools.MaxContentBytes) return ContentTooLarge();
        if (_fileTools is null) return FileContentUnavailable();

        string path;
        try
        {
            path = ProjectFilePath.CombineDirectoryAndFileName(
                ProjectFilePath.NormalizeDirectoryPath(request.DirectoryPath), ProjectFilePath.NormalizeRelativePath(request.FileName));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return PublicError(StatusCodes.Status400BadRequest, "invalid_path",
                "The file name and directory must be relative and must not contain '..'.");
        }

        if (await _db.ProjectFiles.AsNoTracking().AnyAsync(f => f.ProjectId == projectId && f.OriginalPath == path, ct))
            return PublicError(StatusCodes.Status409Conflict, "file_exists",
                "A file already exists at this path; rewrite it with PUT on its id.");

        string mimeType = string.IsNullOrWhiteSpace(request.MimeType) ? "text/plain" : request.MimeType!;
        AssistantFileTools.ProjectFileSaveOutcome outcome = await _fileTools.SaveTextAsync(
            access.Project!, _currentUser.UserId, null, request.DirectoryPath, request.FileName!, mimeType,
            Encoding.UTF8.GetBytes(request.Content), ct);
        ActionResult saved = SaveOutcome(outcome);
        return saved is ObjectResult { StatusCode: StatusCodes.Status200OK } ok
            ? StatusCode(StatusCodes.Status201Created, ok.Value)
            : saved;
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("files.replace")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"overwritten":true}""", Request = """{"content":"example","fileName":"example","directoryPath":"folder/example.txt","mimeType":"example"}""")]
    [HttpPut("{fileId:guid}/content")]
    [ProducesResponseType(typeof(PublicFileWriteView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> PutContent(
        Guid projectId, Guid fileId, [FromBody] PublicWriteFileContentRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request?.Content is null) return InvalidRequest("content is required.");
        if (request.Content.Length > AssistantFileTools.MaxContentBytes) return ContentTooLarge();
        if (_fileTools is null) return FileContentUnavailable();

        Project project = access.Project!;
        ProjectFile? existing = await FindTextFileAsync(projectId, fileId, ct, forWrite: true);
        if (existing is null) return NotFoundError("The file was not found.");
        if (!ProjectFileTextPolicy.IsLikelyText(existing.MimeType, existing.OriginalFileName))
            return PublicError(StatusCodes.Status409Conflict, "not_text", "File is not a text-editable asset.");

        string fileName = string.IsNullOrWhiteSpace(request.FileName) ? existing.OriginalFileName : request.FileName!;
        string? directory = request.DirectoryPath ?? existing.DirectoryPath;
        if (!SamePath(existing, directory, fileName, out bool validPath))
        {
            return validPath
                ? PublicError(StatusCodes.Status400BadRequest, "path_mismatch",
                    "fileName and directoryPath must match the file in the URL; this route rewrites that file in place.")
                : PublicError(StatusCodes.Status400BadRequest, "invalid_path",
                    "The file name and directory must be relative and must not contain '..'.");
        }

        if (!string.IsNullOrWhiteSpace(request.MimeType)
            && ProjectOutputKeys.IsAddressableOutput(projectId, existing.StorageKey)
            && !string.Equals(request.MimeType.Trim(), existing.MimeType, StringComparison.OrdinalIgnoreCase))
        {
            return PublicError(StatusCodes.Status409Conflict, "OUTPUT_CONTENT_TYPE_LOCKED",
                "The content type of a generated output cannot be changed.");
        }

        string mimeType = string.IsNullOrWhiteSpace(request.MimeType) ? existing.MimeType : request.MimeType!;
        byte[] bytes = Encoding.UTF8.GetBytes(request.Content);

        AssistantFileTools.ProjectFileSaveOutcome outcome = await _fileTools.SaveTextAsync(
            project, _currentUser.UserId, existing, directory, fileName, mimeType, bytes, ct);
        return SaveOutcome(outcome);
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("files.edit")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"overwritten":true}""", Request = """{"edits":[{"oldText":"example","newText":"example","replaceAll":true}]}""")]
    [HttpPatch("{fileId:guid}/content")]
    [ProducesResponseType(typeof(PublicFileWriteView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> EditContent(
        Guid projectId, Guid fileId, [FromBody] PublicEditFileContentRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        Project project = access.Project!;
        (EditableText? target, string? refusal) = await LoadEditableTextAsync(project, fileId, ct);
        if (target is null) return TextEditRefusal(refusal!);

        List<ProjectFileEdit> edits = [.. (request?.Edits ?? [])
            .Select(e => new ProjectFileEdit(e.OldText ?? string.Empty, e.NewText ?? string.Empty, e.ReplaceAll))];
        if (!ProjectFileTargetedEdits.TryEdit(target.Content, edits, out string result, out string error))
            return InvalidRequest(error);
        return await SaveEditedAsync(project, target.File, result, ct);
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("files.insert")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","path":"folder/example.txt","mimeType":"example","sizeBytes":1,"overwritten":true}""", Request = """{"afterLine":1,"text":"example"}""")]
    [HttpPost("{fileId:guid}/lines")]
    [ProducesResponseType(typeof(PublicFileWriteView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> InsertLines(
        Guid projectId, Guid fileId, [FromBody] PublicInsertFileLinesRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (request is null) return InvalidRequest("afterLine and text are required.");

        Project project = access.Project!;
        (EditableText? target, string? refusal) = await LoadEditableTextAsync(project, fileId, ct);
        if (target is null) return TextEditRefusal(refusal!);

        if (!ProjectFileTargetedEdits.TryInsert(target.Content, request.AfterLine, request.Text, out string result, out string error))
            return InvalidRequest(error);
        return await SaveEditedAsync(project, target.File, result, ct);
    }

    private sealed record EditableText(ProjectFile File, string Content);

    private async Task<(EditableText? Target, string? Refusal)> LoadEditableTextAsync(Project project, Guid fileId, CancellationToken ct)
    {
        if (_fileStorage is null) return (null, "file_content_unavailable");
        ProjectFile? file = await FindTextFileAsync(project.Id, fileId, ct, forWrite: true);
        if (file is null) return (null, "not_found");
        if (await TextReadRefusalAsync(project, file, ct) is not null) return (null, "unavailable");
        if (!ProjectFileTextPolicy.IsWritableText(file.OriginalFileName)) return (null, "not_text");

        (byte[] bytes, bool truncated) = await AssistantFileTools.ReadBoundedAsync(
            _fileStorage, project.Id, file.StorageKey, AssistantFileTools.MaxContentBytes, ct);
        if (truncated) return (null, "file_too_large");
        try
        {
            return (new EditableText(file, ProjectFileTargetedEdits.Utf8Decode(bytes)), null);
        }
        catch (DecoderFallbackException)
        {
            return (null, "not_text");
        }
    }

    private ActionResult TextEditRefusal(string refusal) => refusal switch
    {
        "not_found" => NotFoundError("The file was not found."),
        "not_text" => PublicError(StatusCodes.Status409Conflict, "not_text", "File is not a text-editable asset."),
        "file_too_large" => PublicError(StatusCodes.Status422UnprocessableEntity, "file_too_large",
            "The file is too large for an in-place edit."),
        "file_content_unavailable" => FileContentUnavailable(),
        _ => PublicError(StatusCodes.Status422UnprocessableEntity, "FILE_UNAVAILABLE", "This file cannot be used.")
    };

    private async Task<ActionResult> SaveEditedAsync(Project project, ProjectFile file, string content, CancellationToken ct)
    {
        if (_fileTools is null) return FileContentUnavailable();
        byte[] bytes = new UTF8Encoding(false).GetBytes(content);
        AssistantFileTools.ProjectFileSaveOutcome outcome = await _fileTools.SaveTextAsync(
            project, _currentUser.UserId, file, file.DirectoryPath, file.OriginalFileName, file.MimeType, bytes, ct);
        return SaveOutcome(outcome);
    }

    private static bool SamePath(ProjectFile existing, string? directory, string fileName, out bool valid)
    {
        try
        {
            string path = ProjectFilePath.CombineDirectoryAndFileName(
                ProjectFilePath.NormalizeDirectoryPath(directory), ProjectFilePath.NormalizeRelativePath(fileName));
            valid = true;
            return string.Equals(path, existing.OriginalPath, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            valid = false;
            return false;
        }
    }

    private ObjectResult AvatarInUse(ReelBolt.Shared.Avatars.AvatarFileUseConflict use) =>
        PublicError(StatusCodes.Status409Conflict, ReelBolt.Shared.Avatars.AvatarFileUse.InUseCode, use.Message,
            new { avatarId = use.AvatarId, avatarName = use.AvatarName, fileId = use.FileId, avatars = use.Avatars });

    private ActionResult SaveOutcome(AssistantFileTools.ProjectFileSaveOutcome outcome)
    {
        if (outcome.Ok)
            return Ok(new PublicFileWriteView(Id(outcome.File!.Id), outcome.File.OriginalFileName,
                outcome.File.OriginalPath, outcome.File.MimeType, outcome.File.SizeBytes, outcome.Overwritten));

        int status = outcome.ErrorCode is "OUTPUT_UNAVAILABLE" or "FILE_IN_USE_BY_AVATAR" ? StatusCodes.Status409Conflict
            : outcome.ErrorCode is "not_text" or "invalid_path" or "invalid_content" ? StatusCodes.Status400BadRequest
            : outcome.ErrorCode is "content_too_large" ? StatusCodes.Status413PayloadTooLarge
            : StatusCodes.Status422UnprocessableEntity;
        object? extras = outcome.LimitBytes is { } limit
            ? new { limitBytes = limit, usedBytes = outcome.UsedBytes }
            : null;
        return PublicError(status, outcome.ErrorCode ?? "file_write_failed", outcome.ErrorMessage ?? "The file was not written.", extras);
    }

    private async Task<ProjectFile?> FindTextFileAsync(Guid projectId, Guid fileId, CancellationToken ct, bool forWrite = false)
    {
        IQueryable<ProjectFile> rows = forWrite ? _db.ProjectFiles : _db.ProjectFiles.AsNoTracking();
        ProjectFile? file = await rows.FirstOrDefaultAsync(
            f => f.Id == fileId && f.ProjectId == projectId
                 && f.CsamStatus != CsamScanStatus.Quarantined
                 && f.ModerationStatus != FileModerationStatus.Quarantined, ct);
        return file is null || await OutputGate.IsFileHeldAsync(_db, file, ct) ? null : file;
    }

    private async Task<ObjectResult?> TextReadRefusalAsync(Project project, ProjectFile file, CancellationToken ct)
    {
        if (!ProjectFileTextPolicy.IsLikelyText(file.MimeType, file.OriginalFileName))
            return PublicError(StatusCodes.Status409Conflict, "not_text", "File is not a text-editable asset.");
        if (_publishModeration is not null
            && await _publishModeration.GateStoredFileAsync(project.Id, file.StorageKey, ct) is not null)
            return PublicError(StatusCodes.Status422UnprocessableEntity, "FILE_UNAVAILABLE", "This file cannot be used.");
        return null;
    }

    private async Task<(string Text, bool Truncated)> ReadTextAsync(Project project, ProjectFile file, int limit, CancellationToken ct)
    {
        (byte[] bytes, bool truncated) = await AssistantFileTools.ReadBoundedAsync(
            _fileStorage!, project.Id, file.StorageKey, limit, ct);
        return (Encoding.UTF8.GetString(bytes), truncated);
    }

    private ObjectResult FileContentUnavailable() =>
        PublicError(StatusCodes.Status501NotImplemented, "FILE_CONTENT_DISABLED",
            "This deployment does not serve project-file text content.");

    private ObjectResult ContentTooLarge() =>
        PublicError(StatusCodes.Status413PayloadTooLarge, "content_too_large",
            $"The content exceeds the {AssistantFileTools.MaxContentBytes} byte limit.");

    private async Task<ProjectFile?> FindVisibleAsync(Guid projectId, Guid fileId, CancellationToken ct)
    {
        ProjectFile? file = await _db.ProjectFiles.AsNoTracking().FirstOrDefaultAsync(
            f => f.Id == fileId && f.ProjectId == projectId
                 && f.CsamStatus != CsamScanStatus.Quarantined
                 && f.ModerationStatus != FileModerationStatus.Quarantined, ct);
        if (file is null || await OutputGate.IsFileHeldAsync(_db, file, ct)) return null;
        return file;
    }

    private PublicFileView ToView(ProjectFile f) => new(
        Id(f.Id), f.OriginalFileName, f.OriginalPath ?? f.OriginalFileName, f.MimeType, f.SizeBytes, Utc(f.UploadedAt), StatusOf(f));

    /// <summary>Plain words: <c>checking</c> until the safety scan has a verdict, else <c>ready</c>.</summary>
    private static string StatusOf(ProjectFile f) =>
        f.CsamStatus is CsamScanStatus.Pending or CsamScanStatus.Scanning || f.ModerationStatus == FileModerationStatus.Scanning
            ? "checking"
            : "ready";

    private ObjectResult InvalidUpload() =>
        PublicError(StatusCodes.Status400BadRequest, "invalid_upload", "This upload id is not one this server issued to you for this project.");

    /// <summary>The one answer for a file whose scan matched: generic by design.</summary>
    private ObjectResult FileUnavailable() =>
        PublicError(StatusCodes.Status422UnprocessableEntity, "FILE_UNAVAILABLE", "This file cannot be used.");

    private ObjectResult DirectUploadUnavailable() =>
        PublicError(StatusCodes.Status501NotImplemented, "DIRECT_UPLOAD_DISABLED",
            "This deployment does not support uploading directly to storage.");

    private ObjectResult Refusal(DirectUploadRefusedException refused) =>
        refused.Code == ReelBolt.Shared.Billing.PlanGate.StorageCode
            ? PublicError(refused.StatusCode, refused.Code, refused.Message, new
            {
                feature = "storage",
                limit = refused.LimitBytes,
                current = refused.UsedBytes,
                incoming = refused.IncomingBytes,
                plan = refused.Plan
            })
            : PublicError(refused.StatusCode, refused.Code, refused.Message);
}
