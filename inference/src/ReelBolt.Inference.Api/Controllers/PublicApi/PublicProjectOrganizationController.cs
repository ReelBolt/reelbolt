using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The workspace's project tags and folders (<c>/api/public/v1/project-tags</c> and
/// <c>/api/public/v1/project-folders</c>), with the same limits, name/colour validation and
/// organization-Edit authority as the dashboard. An API key resolves a name to its id here before
/// setting a project's organization.
/// </summary>
[Route("api/public/v1")]
public sealed class PublicProjectOrganizationController(
    InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, IApiKeyContext keyContext)
    : PublicResourceControllerBase
{
    [RequireScope(ApiScopes.ProjectsRead)]
    [PublicOperationId("projectTags.list")]
    [PublicApiExample(200, """[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","color":"example","projectCount":1,"createdAt":"2026-12-06T10:00:00Z"}]""")]
    [HttpGet("project-tags")]
    [ProducesResponseType(typeof(IReadOnlyList<PublicProjectTagView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> ListTags(CancellationToken ct)
    {
        if (projectAccess.AuthorizeOrganization(ProjectPermission.View).ToFailure() is { } denied) return PublicRefusal(denied);
        if (currentUser.OrganizationId is not { } orgId) return NotFoundError();

        List<ProjectTag> tags = await db.ProjectTags.AsNoTracking()
            .Where(t => t.OrganizationId == orgId)
            .OrderBy(t => t.NameKey)
            .ToListAsync(ct);
        IReadOnlyList<Guid>? visible = keyContext.AllowedProjectIds;
        Dictionary<Guid, int> counts = await db.ProjectTagLinks.AsNoTracking()
            .Where(l => l.Tag.OrganizationId == orgId && (visible == null || visible.Contains(l.ProjectId)))
            .GroupBy(l => l.TagId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        return Ok(tags.Select(t => new PublicProjectTagView(
            Id(t.Id), t.Name, t.Color, counts.GetValueOrDefault(t.Id), Utc(t.CreatedAt))).ToList());
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projectTags.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","color":"example","projectCount":1,"createdAt":"2026-12-06T10:00:00Z"}""", Request = """{"name":"Example","color":"example"}""")]
    [HttpPost("project-tags")]
    [ProducesResponseType(typeof(PublicProjectTagView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateTag([FromBody] PublicProjectTagRequest? request, CancellationToken ct)
    {
        if (projectAccess.AuthorizeOrganization(ProjectPermission.Edit).ToFailure() is { } denied) return PublicRefusal(denied);
        if (currentUser.OrganizationId is not { } orgId) return NotFoundError();

        string? name = ProjectOrganizationRules.NormalizeName(request?.Name, ProjectOrganizationRules.MaxTagNameLength);
        if (name is null)
            return InvalidRequest($"A tag name is 1 to {ProjectOrganizationRules.MaxTagNameLength} characters with no control characters.");
        string? color = ProjectOrganizationRules.NormalizeColor(request?.Color);
        if (color is null)
            return InvalidRequest($"The colour must be one of: {string.Join(", ", ProjectOrganizationRules.Palette)}.");

        return await ProjectOrganizationRules.InTransactionAsync<ActionResult>(db, "project-tags", orgId, async () =>
        {
            if (await db.ProjectTags.CountAsync(t => t.OrganizationId == orgId, ct) >= ProjectOrganizationRules.MaxTagsPerOrganization)
                return PublicError(StatusCodes.Status409Conflict, "TAG_LIMIT_REACHED", "This workspace has reached its tag limit.");

            ProjectTag tag = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                Name = name,
                NameKey = ProjectOrganizationRules.NameKey(name),
                Color = color,
                CreatedAt = DateTime.UtcNow
            };
            db.ProjectTags.Add(tag);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ProjectOrganizationRules.IsUniqueViolation(ex))
            {
                return PublicError(StatusCodes.Status409Conflict, "TAG_NAME_TAKEN", "A tag with that name already exists.");
            }

            return StatusCode(StatusCodes.Status201Created,
                new PublicProjectTagView(Id(tag.Id), tag.Name, tag.Color, 0, Utc(tag.CreatedAt)));
        }, ct);
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [PublicOperationId("projectFolders.list")]
    [PublicApiExample(200, """[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","projectCount":1,"createdAt":"2026-12-06T10:00:00Z"}]""")]
    [HttpGet("project-folders")]
    [ProducesResponseType(typeof(IReadOnlyList<PublicProjectFolderView>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> ListFolders(CancellationToken ct)
    {
        if (projectAccess.AuthorizeOrganization(ProjectPermission.View).ToFailure() is { } denied) return PublicRefusal(denied);
        if (currentUser.OrganizationId is not { } orgId) return NotFoundError();

        List<ProjectFolder> folders = await db.ProjectFolders.AsNoTracking()
            .Where(f => f.OrganizationId == orgId)
            .OrderBy(f => f.NameKey)
            .ToListAsync(ct);
        IReadOnlyList<Guid>? visible = keyContext.AllowedProjectIds;
        Dictionary<Guid, int> counts = await db.Projects.AsNoTracking()
            .Where(p => p.OrganizationId == orgId && p.FolderId != null && (visible == null || visible.Contains(p.Id)))
            .GroupBy(p => p.FolderId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        return Ok(folders.Select(f => new PublicProjectFolderView(
            Id(f.Id), f.Name, counts.GetValueOrDefault(f.Id), Utc(f.CreatedAt))).ToList());
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projectFolders.create")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example","projectCount":1,"createdAt":"2026-12-06T10:00:00Z"}""", Request = """{"name":"Example"}""")]
    [HttpPost("project-folders")]
    [ProducesResponseType(typeof(PublicProjectFolderView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> CreateFolder([FromBody] PublicProjectFolderRequest? request, CancellationToken ct)
    {
        if (projectAccess.AuthorizeOrganization(ProjectPermission.Edit).ToFailure() is { } denied) return PublicRefusal(denied);
        if (currentUser.OrganizationId is not { } orgId) return NotFoundError();

        string? name = ProjectOrganizationRules.NormalizeName(request?.Name, ProjectOrganizationRules.MaxFolderNameLength);
        if (name is null)
            return InvalidRequest($"A folder name is 1 to {ProjectOrganizationRules.MaxFolderNameLength} characters with no control characters.");

        return await ProjectOrganizationRules.InTransactionAsync<ActionResult>(db, "project-folders", orgId, async () =>
        {
            if (await db.ProjectFolders.CountAsync(f => f.OrganizationId == orgId, ct) >= ProjectOrganizationRules.MaxFoldersPerOrganization)
                return PublicError(StatusCodes.Status409Conflict, "FOLDER_LIMIT_REACHED", "This workspace has reached its folder limit.");

            ProjectFolder folder = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = orgId,
                Name = name,
                NameKey = ProjectOrganizationRules.NameKey(name),
                CreatedAt = DateTime.UtcNow
            };
            db.ProjectFolders.Add(folder);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ProjectOrganizationRules.IsUniqueViolation(ex))
            {
                return PublicError(StatusCodes.Status409Conflict, "FOLDER_NAME_TAKEN", "A folder with that name already exists.");
            }

            return StatusCode(StatusCodes.Status201Created,
                new PublicProjectFolderView(Id(folder.Id), folder.Name, 0, Utc(folder.CreatedAt)));
        }, ct);
    }
}
