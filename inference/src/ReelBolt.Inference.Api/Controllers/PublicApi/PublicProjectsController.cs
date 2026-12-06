using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Background;
using ReelBolt.Inference.Api.Services.History;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/projects</c>: the organization's projects, narrowed to the key's project list. Create
/// calls the dashboard's own <see cref="IProjectCreationService"/>.
/// </summary>
[Route("api/public/v1/projects")]
public sealed class PublicProjectsController : PublicResourceControllerBase
{
    public const string ProjectRestrictedKeyCode = "project_restricted_key";
    private const int MaxNameLength = 200;

    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IApiKeyContext _keyContext;
    private readonly IProjectCreationService _creation;
    private readonly IProjectReadinessFacts? _readiness;
    private readonly IProjectHistoryEraser? _historyEraser;
    private readonly IObjectListing? _objectListing;
    private readonly ILogger<PublicProjectsController>? _logger;

    public PublicProjectsController(
        InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
        IApiKeyContext keyContext, IProjectCreationService creation,
        IProjectReadinessFacts? readiness = null, IProjectHistoryEraser? historyEraser = null,
        IObjectListing? objectListing = null, ILogger<PublicProjectsController>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _keyContext = keyContext;
        _creation = creation;
        _readiness = readiness;
        _historyEraser = historyEraser;
        _objectListing = objectListing;
        _logger = logger;
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [PublicOperationId("projects.list")]
    [PublicApiExample(200, """{"data":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z"}],"nextCursor":"eyJ2IjoxfQ"}""")]
    [HttpGet]
    [ProducesResponseType(typeof(PublicApiPage<PublicProjectView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List([FromQuery] int? limit, [FromQuery] string? cursor, CancellationToken ct)
    {
        // The role matrix, not AuthorizeOrganization: that refuses every project-restricted key, and a
        // restricted key lists exactly its own projects. Billing still has no project access (403).
        if (_currentUser.OrganizationId is not Guid organizationId || _currentUser.OrgRole is not { } role)
            return NotFoundError();
        if (!ProjectAccessService.Allowed(role, ProjectPermission.View, isCreator: false))
            return PublicError(StatusCodes.Status403Forbidden, PublicApiErrorCodes.Forbidden,
                PublicApiErrorCodes.MessageForStatus(StatusCodes.Status403Forbidden));

        int take = PublicApiPagination.NormalizeLimit(limit);
        IQueryable<Project> query = _db.Projects.AsNoTracking().Where(p => p.OrganizationId == organizationId);
        if (_keyContext.AllowedProjectIds is { } allowed)
        {
            Guid[] ids = [.. allowed];
            query = query.Where(p => ids.Contains(p.Id));
        }

        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!PublicApiPagination.TryDecodeCursor(cursor, out DateTime at, out Guid after))
                return InvalidRequest("The cursor is not valid.");
            query = query.Where(p => p.CreatedAt < at || (p.CreatedAt == at && p.Id.CompareTo(after) < 0));
        }

        List<Project> rows = await query.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
            .Take(take + 1).ToListAsync(ct);
        bool more = rows.Count > take;
        if (more) rows.RemoveAt(rows.Count - 1);
        string? next = more ? PublicApiPagination.EncodeCursor(rows[^1].CreatedAt, rows[^1].Id) : null;
        return Ok(new PublicApiPage<PublicProjectView>([.. rows.Select(ToView)], next));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [PublicOperationId("projects.get")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z"}""")]
    [HttpGet("{projectId:guid}")]
    [ProducesResponseType(typeof(PublicProjectView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Get(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        return Ok(ToView(access.Project!));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [Idempotent]
    [PublicOperationId("projects.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z"}""", Request = """{"name":"Example","description":"Example text"}""")]
    [HttpPost]
    [ProducesResponseType(typeof(PublicProjectView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult> Create([FromBody] PublicCreateProjectRequest request, CancellationToken ct)
    {
        // A project-restricted key cannot create projects: a new project is outside its list by definition.
        if (_keyContext.AllowedProjectIds is not null)
            return PublicError(StatusCodes.Status403Forbidden, ProjectRestrictedKeyCode,
                "This API key is limited to specific projects and cannot create new ones.");
        if (_projectAccess.AuthorizeOrganization(ProjectPermission.Edit).ToFailure() is { } denied)
            return PublicRefusal(denied);

        string name = request?.Name?.Trim() ?? string.Empty;
        if (name.Length == 0) return InvalidRequest("name is required.");
        if (name.Length > MaxNameLength) return InvalidRequest($"name must be at most {MaxNameLength} characters.");

        ProjectCreationResult created = await _creation.CreateAsync(
            new ProjectCreationInput(name, request!.Description), ct);
        if (created.Failure is { } failure) return PublicRefusal(failure);
        return StatusCode(StatusCodes.Status201Created, ToView(created.Project!));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projects.update")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z"}""", Request = """{"name":"Example","description":"Example text","analyzeOnUpload":true}""")]
    [HttpPatch("{projectId:guid}")]
    [ProducesResponseType(typeof(PublicProjectView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Update(Guid projectId, [FromBody] PublicUpdateProjectRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        string name = request?.Name?.Trim() ?? string.Empty;
        if (name.Length == 0) return InvalidRequest("name is required.");
        if (name.Length > MaxNameLength) return InvalidRequest($"name must be at most {MaxNameLength} characters.");

        Project project = access.Project!;
        project.Name = name;
        if (request!.Description is not null) project.Description = request.Description;
        if (request.AnalyzeOnUpload is { } analyzeOnUpload) project.AnalyzeOnUpload = analyzeOnUpload;
        project.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(ToView(project));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projects.organization.set")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","description":"Example text","createdAt":"2026-12-06T10:00:00Z","updatedAt":"2026-12-06T10:00:00Z"}""", Request = """{"tagIds":["3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"],"folderId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [HttpPut("{projectId:guid}/organization")]
    [ProducesResponseType(typeof(PublicProjectView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SetOrganization(
        Guid projectId, [FromBody] PublicProjectOrganizationRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;
        Guid orgId = project.OrganizationId;

        Guid[] tagIds = [.. (request?.TagIds ?? []).Distinct()];
        if (tagIds.Length > ProjectOrganizationRules.MaxTagsPerProject)
            return PublicError(StatusCodes.Status409Conflict, "PROJECT_TAG_LIMIT_REACHED", "A project can carry at most 20 tags.");
        if (tagIds.Length > 0
            && await _db.ProjectTags.CountAsync(t => tagIds.Contains(t.Id) && t.OrganizationId == orgId, ct) != tagIds.Length)
            return NotFoundError("A tag was not found.");
        if (request?.FolderId is { } folderId
            && !await _db.ProjectFolders.AnyAsync(f => f.Id == folderId && f.OrganizationId == orgId, ct))
            return NotFoundError("The folder was not found.");

        List<ProjectTagLink> existing = await _db.ProjectTagLinks.Where(l => l.ProjectId == projectId).ToListAsync(ct);
        _db.ProjectTagLinks.RemoveRange(existing.Where(l => !tagIds.Contains(l.TagId)));
        foreach (Guid tagId in tagIds.Where(t => existing.All(l => l.TagId != t)))
            _db.ProjectTagLinks.Add(new ProjectTagLink { ProjectId = projectId, TagId = tagId });
        project.FolderId = request?.FolderId;
        project.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(ToView(project));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projects.delete")]
    [HttpDelete("{projectId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Delete(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Delete, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        Project project = access.Project!;

        if ((await ProjectOutputHold.ReadAsync(_db, projectId, ct)).IsActive)
            return PublicError(StatusCodes.Status409Conflict, "project_unavailable", "This project cannot be deleted right now.");

        if (_historyEraser is not null)
        {
            try
            {
                await _historyEraser.DeleteProjectObjectsAsync(projectId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Deleting the history objects of project {ProjectId} failed; the project was kept", projectId);
                return PublicError(StatusCodes.Status500InternalServerError, "project_delete_failed",
                    "The project could not be deleted right now. Try again.");
            }
        }

        await Services.Avatars.ProjectAvatarEvents.AddForProjectDeleteAsync(_db, project, _currentUser.UserId, ct, _objectListing);
        await StorageRetentionService.MarkEventStripsForProjectDeleteAsync(_db, project, _objectListing, ct);
        await StorageRetentionService.MarkAnalysisCacheForProjectDeleteAsync(_db, project, _objectListing, ct);
        _db.Projects.Remove(project);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [PublicOperationId("projects.readiness")]
    [PublicApiExample(200, """{"projectId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","projectName":"example","videoFiles":1,"audioFiles":1,"imageFiles":1,"codeFiles":1,"archiveFiles":1,"unpackingArchives":1,"hasDesignProfile":true,"hasSelectableVoice":true,"providerCapabilities":["example"]}""")]
    [HttpGet("{projectId:guid}/readiness")]
    [ProducesResponseType(typeof(PublicProjectReadinessView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Readiness(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (_readiness is null)
            return PublicError(StatusCodes.Status501NotImplemented, "READINESS_DISABLED", "Project readiness is not available in this deployment.");

        Project project = access.Project!;
        ProjectReadinessSnapshot snapshot = await _readiness.LoadAsync(project, ct);
        return Ok(new PublicProjectReadinessView(
            Id(project.Id), project.Name, snapshot.VideoFiles, snapshot.AudioFiles, snapshot.ImageFiles,
            snapshot.CodeFiles, snapshot.ArchiveFiles, snapshot.UnpackingArchives, snapshot.HasDesignProfile,
            snapshot.HasSelectableVoice,
            [.. snapshot.Capabilities.Select(c => Camel(c.ToString())).Order(StringComparer.Ordinal)]));
    }

    private static PublicProjectView ToView(Project p) =>
        new(Id(p.Id), p.Name, p.Description, Utc(p.CreatedAt), Utc(p.UpdatedAt));
}
