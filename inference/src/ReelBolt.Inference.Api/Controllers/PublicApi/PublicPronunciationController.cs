using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Pronunciation;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// <c>PUT /api/public/v1/projects/{projectId}/pronunciations/{term}</c>: create or replace one entry of a
/// project's pronunciation glossary through the dashboard's <see cref="ProjectPronunciationService"/>. Edit
/// permission on the project; the glossary cap, duplicate term and content-policy refusals are the service's.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/pronunciations")]
public sealed class PublicPronunciationController : PublicResourceControllerBase
{
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly ProjectPronunciationService _service;

    public PublicPronunciationController(
        ICurrentUser currentUser, IProjectAccessService projectAccess, ProjectPronunciationService service)
    {
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _service = service;
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [PublicOperationId("projects.pronunciations.save")]
    [PublicApiExample(200, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","term":"example","spelling":"example","caseSensitive":true,"updatedAt":"2026-12-06T10:00:00Z"}""", Request = """{"term":"example","spelling":"example","caseSensitive":true}""")]
    [HttpPut("{term}")]
    [ProducesResponseType(typeof(PublicPronunciationEntryView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> Put(Guid projectId, string term, [FromBody] PublicPronunciationRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        string requestedTerm = string.IsNullOrWhiteSpace(request?.Term) ? term : request!.Term!.Trim();
        string spelling = request?.Spelling?.Trim() ?? string.Empty;
        if (requestedTerm.Length == 0 || spelling.Length == 0)
            return InvalidRequest("term and spelling are required.");
        bool caseSensitive = request?.CaseSensitive ?? false;

        ModerationAttribution attribution = ProjectPronunciationService.Attribution(
            access.Project!.OrganizationId, projectId, _currentUser.UserId);
        List<ProjectPronunciationEntry> existing = await _service.ListAsync(projectId, ct);
        ProjectPronunciationEntry? same = existing.FirstOrDefault(
            e => string.Equals(e.Term, requestedTerm, StringComparison.OrdinalIgnoreCase));

        PronunciationSaveResult result = same is null
            ? await _service.CreateAsync(projectId, requestedTerm, spelling, caseSensitive, attribution, ct)
            : await _service.UpdateAsync(projectId, same.Id, requestedTerm, spelling, caseSensitive, attribution, ct);
        return Map(result);
    }

    private ActionResult Map(PronunciationSaveResult r) => r.Status switch
    {
        PronunciationSaveStatus.Invalid => InvalidRequest("That pronunciation entry is not valid."),
        PronunciationSaveStatus.Full => PublicError(StatusCodes.Status409Conflict, "glossary_full",
            $"A project can hold at most {ProjectPronunciationEntry.MaxEntriesPerProject} pronunciations. Remove one first."),
        PronunciationSaveStatus.TermExists => PublicError(StatusCodes.Status409Conflict, "glossary_term_exists",
            "That word is already in the glossary."),
        PronunciationSaveStatus.Blocked => PublicError(StatusCodes.Status400BadRequest, "content_blocked",
            r.Errors?.FirstOrDefault() ?? "That pronunciation may violate the content policy."),
        PronunciationSaveStatus.NotFound => NotFoundError("The pronunciation entry was not found."),
        _ => Ok(ToView(r.Entry!))
    };

    private static PublicPronunciationEntryView ToView(ProjectPronunciationEntry e) =>
        new(Id(e.Id), e.Term, e.Spelling, e.CaseSensitive, Utc(e.UpdatedAt));
}
