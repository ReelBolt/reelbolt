using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.SfxLibrary;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// The built-in sound-effects library: <c>GET /api/public/v1/sound-effects</c> browses it and
/// <c>POST /api/public/v1/projects/{projectId}/sound-effects</c> copies one into a project through the
/// dashboard's <see cref="SfxLibraryProjectAdder"/>. Browsing and adding are free (no credit, no quota);
/// adding needs Edit permission on the project.
/// </summary>
[Route("api/public/v1")]
public sealed class PublicSoundEffectsController(
    InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess,
    SfxLibraryProjectAdder? adder = null) : PublicResourceControllerBase
{
    public const int MaxPageSize = 100;
    public const string CapCode = "SFX_LIBRARY_PROJECT_CAP";
    public const string RateLimitCode = "SFX_LIBRARY_RATE_LIMIT";

    [RequireScope(ApiScopes.FilesRead)]
    [PublicOperationId("soundEffects.search")]
    [PublicApiExample(200, """{"items":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","slug":"example","title":"Example","category":"example","tags":["example"],"durationMs":1,"sizeBytes":1,"mimeType":"example","licence":"example","author":"example","sourceUrl":"https://example.com/file"}],"total":1,"page":1,"pageSize":1,"categories":[{"category":"example","count":1}]}""")]
    [HttpGet("sound-effects")]
    [ProducesResponseType(typeof(PublicSfxSearchView), StatusCodes.Status200OK)]
    public async Task<ActionResult> Search(
        [FromQuery] string? query, [FromQuery] string? category, [FromQuery] string? tag,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] int? maxDurationMs = null,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        List<SfxLibraryItem> all = await db.SfxLibraryItems.AsNoTracking()
            .Where(i => i.IsEnabled)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Slug)
            .ToListAsync(ct);

        List<PublicSfxCategoryCount> categories = [.. all
            .GroupBy(i => i.Category, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new PublicSfxCategoryCount(g.Key, g.Count()))];

        IEnumerable<SfxLibraryItem> filtered = all;
        if (!string.IsNullOrWhiteSpace(category))
            filtered = filtered.Where(i => string.Equals(i.Category, category.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(tag))
            filtered = filtered.Where(i => i.Tags.Contains(tag.Trim().ToLowerInvariant(), StringComparer.Ordinal));
        if (maxDurationMs is { } maxMs)
            filtered = filtered.Where(i => i.DurationMs <= maxMs);
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            filtered = filtered.Where(i =>
                i.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Slug.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || i.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        List<SfxLibraryItem> matches = filtered.ToList();
        List<PublicSfxItemView> items = [.. matches.Skip((page - 1) * pageSize).Take(pageSize).Select(ToView)];
        return Ok(new PublicSfxSearchView(items, matches.Count, page, pageSize, categories));
    }

    [RequireScope(ApiScopes.FilesWrite)]
    [PublicOperationId("projects.soundEffects.add")]
    [PublicApiExample(200, """{"mediaRef":"example","fileId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Example"}""", Request = """{"soundId":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"}""")]
    [HttpPost("projects/{projectId:guid}/sound-effects")]
    [ProducesResponseType(typeof(PublicSfxAddView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult> Add(Guid projectId, [FromBody] PublicSfxAddRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (adder is null)
            return PublicError(StatusCodes.Status501NotImplemented, "SFX_LIBRARY_DISABLED", "The sound-effects library is not available in this deployment.");
        if (request?.SoundId is not Guid soundId || soundId == Guid.Empty)
            return InvalidRequest("soundId is required.");

        SfxAddResult result = await adder.AddAsync(projectId, soundId, currentUser.UserId, ct);
        return result.Outcome switch
        {
            SfxAddOutcome.Added or SfxAddOutcome.AlreadyThere => Ok(ToAddView(result.File!)),
            SfxAddOutcome.CapReached => PublicError(StatusCodes.Status409Conflict, CapCode,
                "This project already holds the maximum number of library sounds."),
            SfxAddOutcome.RateLimited => PublicError(StatusCodes.Status429TooManyRequests, RateLimitCode,
                "Too many sound additions; try again in a minute."),
            _ => NotFoundError("The sound was not found.")
        };
    }

    private static PublicSfxItemView ToView(SfxLibraryItem i) => new(
        i.Id.ToString("D"), i.Slug, i.Title, i.Category, i.Tags, i.DurationMs, i.SizeBytes,
        i.MimeType, i.Licence, i.Author, i.SourceUrl);

    private static PublicSfxAddView ToAddView(ProjectFile f) => new($"file:{f.Id:D}", f.Id.ToString("D"), f.OriginalFileName);
}
