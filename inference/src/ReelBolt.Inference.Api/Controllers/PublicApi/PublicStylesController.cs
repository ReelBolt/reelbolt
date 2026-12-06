using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Inference.Api.Services.PublicApi;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>/api/public/v1/styles</c>: the editing styles a workflow can run with. The routes run the dashboard's own
/// <see cref="StylesController"/>, so ownership (a key sees and changes only its own styles), the style limit and
/// validation are the dashboard's.
/// </summary>
[Route("api/public/v1/styles")]
public sealed class PublicStylesController : PublicResourceControllerBase
{
    private readonly InferenceApiDbContext db;
    private readonly ICurrentUser currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IApiKeyContext? keyContext;

    public PublicStylesController(
        InferenceApiDbContext db,
        ICurrentUser currentUser,
        IProjectAccessService projectAccess,
        IApiKeyContext? keyContext = null)
    {
        this.db = db;
        this.currentUser = currentUser;
        _projectAccess = projectAccess;
        this.keyContext = keyContext;
    }

    private const string StyleExample =
        """{"id":"0b8d5a52-7f55-4f0e-9a50-6f3c0a3d7e21","name":"Fast and bold","description":"Short cuts, loud captions","projectId":null,"config":{"Pacing":"Fast","Notes":"Keep it punchy"},"createdAt":"2026-01-01T10:00:00Z","updatedAt":"2026-01-01T10:00:00Z"}""";

    private StylesController Styles => new(db, currentUser, _projectAccess);

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("")]
    [PublicOperationId("styles.list")]
    [PublicApiExample(200, """{"presets":[{"key":"energetic","name":"Energetic","description":"Fast cuts","config":{"Pacing":"Fast"},"suggestedFormat":"Vertical"}],"styles":[]}""")]
    [ProducesResponseType(typeof(PublicStylesListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List([FromQuery] Guid? projectId, CancellationToken ct)
    {
        ActionResult<List<EditingStyleResponse>> saved = await Styles.List(projectId, ct);
        List<EditingStyleResponse>? savedStyles = saved.Value ?? (saved.Result as ObjectResult)?.Value as List<EditingStyleResponse>;
        if (savedStyles is null && saved.Result is { } failure) return PublicRefusal(failure);
        List<StylePresetResponse> presets = Styles.ListPresets().Value
            ?? (List<StylePresetResponse>)((ObjectResult)Styles.ListPresets().Result!).Value!;
        return Ok(new PublicStylesListView(
            [.. presets.Select(p => new PublicStylePresetView(p.Key, p.Name, p.Description, p.Config, p.SuggestedFormat))],
            [.. (await VisibleAsync(savedStyles ?? [], ct)).Select(ToView)]));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("")]
    [PublicOperationId("styles.save")]
    [PublicApiExample(200, StyleExample, Request = """{"name":"Fast and bold","description":"Short cuts, loud captions","config":{"Pacing":"Fast"}}""")]
    [ProducesResponseType(typeof(PublicStyleView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Save([FromBody] PublicSaveStyleRequest? request, CancellationToken ct)
    {
        if (request is null) return InvalidRequest("A body is required.");
        Guid? pinned = null;
        if (!string.IsNullOrWhiteSpace(request.ProjectId))
        {
            if (!Guid.TryParse(request.ProjectId, out Guid projectGuid)) return InvalidRequest("projectId must be a project id.");
            pinned = projectGuid;
        }

        if (keyContext?.AllowedProjectIds is not null)
        {
            if (pinned is null) return InvalidRequest("A project-restricted key must pin a style to one of its projects (projectId).");
            if (!(await _projectAccess.GetAsync(pinned.Value, ProjectPermission.Edit, ct)).IsFound)
                return NotFoundError("The project was not found.");
        }

        SaveEditingStyleRequest body = new(request.Name ?? string.Empty, request.Description, pinned, request.Config);
        ActionResult<EditingStyleResponse> result;
        if (string.IsNullOrWhiteSpace(request.StyleId))
            result = await Styles.Create(body, ct);
        else if (Guid.TryParse(request.StyleId, out Guid styleId))
        {
            if (!await MayEditAsync(styleId, ct)) return NotFoundError("The style was not found.");
            result = await Styles.Update(styleId, body, ct);
        }
        else
            return InvalidRequest("styleId must be a style id.");

        if (result.Result is ObjectResult { Value: EditingStyleResponse created, StatusCode: null or < 300 })
            return Ok(ToView(created));
        if (result.Result is { } failure) return PublicRefusal(failure);
        return Ok(ToView(result.Value!));
    }

    private async Task<List<EditingStyleResponse>> VisibleAsync(List<EditingStyleResponse> styles, CancellationToken ct)
    {
        List<EditingStyleResponse> visible = [];
        foreach (EditingStyleResponse style in styles)
            if (style.ProjectId is not { } pinned || (await _projectAccess.GetAsync(pinned, ProjectPermission.View, ct)).IsFound)
                visible.Add(style);
        return visible;
    }

    private async Task<bool> MayEditAsync(Guid styleId, CancellationToken ct)
    {
        Guid? pinned = await db.EditingStyles.AsNoTracking()
            .Where(s => s.Id == styleId && s.OwnerId == currentUser.UserId)
            .Select(s => s.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (pinned is null)
            return keyContext?.AllowedProjectIds is null
                   && await db.EditingStyles.AnyAsync(s => s.Id == styleId && s.OwnerId == currentUser.UserId, ct);
        return (await _projectAccess.GetAsync(pinned.Value, ProjectPermission.Edit, ct)).IsFound;
    }

    private static PublicStyleView ToView(EditingStyleResponse s) => new(
        Id(s.Id), s.Name, s.Description, s.ProjectId is { } project ? Id(project) : null, s.Config, Utc(s.CreatedAt), Utc(s.UpdatedAt));
}
