using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Agents.Tools;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.History;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// A project's saved versions over the public API: list, what changed, save a named version and restore
/// single items. Versions are addressed by number. A whole-project restore is refused with
/// <see cref="ProjectRestoreNeedsPersonCode"/> for an API key, exactly as the assistant refuses it over MCP;
/// the person restores a whole project in the app.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}")]
public sealed class PublicProjectVersionsController : PublicResourceControllerBase
{
    private readonly IProjectAccessService _projectAccess;
    private readonly IProjectHistoryService _history;
    private readonly IProjectHistoryRestoreService _restore;
    private readonly ICurrentUser _currentUser;

    public PublicProjectVersionsController(
        IProjectAccessService projectAccess,
        IProjectHistoryService history,
        IProjectHistoryRestoreService restore,
        ICurrentUser currentUser)
    {
        _projectAccess = projectAccess;
        _history = history;
        _restore = restore;
        _currentUser = currentUser;
    }

    public const string ProjectRestoreNeedsPersonCode = "PROJECT_RESTORE_NEEDS_PERSON";
    public const string InvalidScopeCode = "INVALID_SCOPE";
    public const string InvalidItemsCode = "INVALID_ITEMS";
    public const string VersionNotFoundCode = "VERSION_NOT_FOUND";
    public const string InvalidNameCode = "INVALID_VERSION_NAME";
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;
    public const int MaxChangesListed = 200;

    [PublicOperationId("projects.versions.list")]
    [PublicApiExample(200, """{"versions":[{"number":1,"name":"Example","cause":"example","createdAt":"2026-12-06T10:00:00Z","expiresAt":"2026-12-06T10:00:00Z","createdBy":"example","itemCount":1,"totalBytes":1}],"retentionDays":1,"historyBytes":1}""")]
    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("versions")]
    [ProducesResponseType(typeof(PublicProjectVersionsView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(
        Guid projectId, [FromQuery] int? limit, [FromQuery] int? before, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        ProjectHistoryVersionsPage? page = await _history.ListVersionsAsync(
            projectId, Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit), before, ct);
        if (page is null) return NotFoundError();
        return Ok(new PublicProjectVersionsView([.. page.Versions.Select(ToView)], page.RetentionDays, page.HistoryBytes));
    }

    [PublicOperationId("projects.changes.get")]
    [PublicApiExample(200, """{"from":{"number":1,"name":"Example","cause":"example","createdAt":"2026-12-06T10:00:00Z","expiresAt":"2026-12-06T10:00:00Z","createdBy":"example","itemCount":1,"totalBytes":1},"to":"example","changes":[{"kind":"example","name":"Example","previousName":"example","change":"example"}],"unchangedCount":1,"truncated":true}""")]
    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("versions/{fromVersion:int}/changes")]
    [ProducesResponseType(typeof(PublicProjectChangesView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Changes(
        Guid projectId, int fromVersion, [FromQuery] int? toVersion, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        ProjectHistoryVersionInfo? from = await FindVersionAsync(projectId, fromVersion, ct);
        if (from is null) return VersionNotFound(fromVersion);
        ProjectHistoryVersionInfo? to = null;
        if (toVersion is { } toNumber)
        {
            to = await FindVersionAsync(projectId, toNumber, ct);
            if (to is null) return VersionNotFound(toNumber);
        }

        ProjectHistoryChanges? changes = await _history.ComputeChangesAsync(projectId, from.Id, to?.Id, ct);
        if (changes is null) return VersionNotFound(fromVersion);
        return Ok(new PublicProjectChangesView(
            ToView(from),
            to is null ? "now" : $"version {to.Number}",
            [.. changes.Changes.Take(MaxChangesListed).Select(c => new PublicProjectChangeView(
                AssistantHistoryItems.KindLabel(c.Kind), AssistantHistoryItems.Label(c.Kind, c.Name), c.PreviousName, c.Change))],
            changes.UnchangedCount,
            changes.Truncated || changes.Changes.Count > MaxChangesListed));
    }

    [PublicOperationId("projects.versions.create")]
    [PublicApiExample(201, """{"number":1,"name":"Example","cause":"example","createdAt":"2026-12-06T10:00:00Z","expiresAt":"2026-12-06T10:00:00Z","createdBy":"example","itemCount":1,"totalBytes":1}""", Request = """{"name":"Example"}""")]
    [Idempotent]
    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("versions")]
    [ProducesResponseType(typeof(PublicProjectVersionView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult> Save(Guid projectId, [FromBody] PublicSaveVersionRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);
        if (!ProjectVersionName.IsValid(request?.Name))
        {
            return PublicError(StatusCodes.Status400BadRequest, InvalidNameCode,
                $"A version name is 1 to {ProjectVersionName.MaxLength} characters without control characters.");
        }

        string name = request!.Name!.Trim();
        ProjectVersion? version;
        try
        {
            version = await _history.CaptureAsync(projectId, ProjectVersionCause.Named, name, _currentUser.UserId, ct);
        }
        catch (ProjectHistoryTooLargeException ex)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, ex.Code, "This project has too many files to save as one version.");
        }
        catch (ProjectHistoryNamedVersionLimitException ex)
        {
            return PublicError(StatusCodes.Status409Conflict, ex.Code, ex.Message);
        }

        if (version is null) return NotFoundError();
        ProjectHistoryVersionInfo? info = await _history.GetVersionInfoAsync(projectId, version.Id, ct);
        return info is null ? NotFoundError() : StatusCode(StatusCodes.Status201Created, ToView(info));
    }

    [PublicOperationId("projects.versions.restore")]
    [PublicApiExample(200, """{"versionNumber":1,"versionName":"example","safetyVersionNumber":1,"restored":[{"kind":"example","name":"Example"}],"removed":[{"kind":"example","name":"Example"}],"skipped":[{"kind":"example","name":"Example","reason":"example"}],"notices":[{"kind":"example","name":"Example","code":"example"}]}""", Request = """{"scope":"example","items":["example"]}""")]
    [Idempotent]
    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost("versions/{versionNumber:int}/restore")]
    [ProducesResponseType(typeof(PublicRestoreVersionView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult> Restore(
        Guid projectId, int versionNumber, [FromBody] PublicRestoreVersionRequest? request, CancellationToken ct)
    {
        bool wholeProject = string.Equals(request?.Scope?.Trim(), "project", StringComparison.OrdinalIgnoreCase);
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        if (!wholeProject && !string.Equals(request?.Scope?.Trim(), "item", StringComparison.OrdinalIgnoreCase))
            return PublicError(StatusCodes.Status400BadRequest, InvalidScopeCode, "scope must be \"item\" or \"project\".");
        if (wholeProject && ExecutionInitiator.Api.IsAutomation())
        {
            return PublicError(StatusCodes.Status403Forbidden, ProjectRestoreNeedsPersonCode,
                AssistantHistoryTools.McpProjectScopeMessage);
        }

        ProjectHistoryVersionInfo? info = await FindVersionAsync(projectId, versionNumber, ct);
        ProjectHistoryVersionDetail? detail = info is null ? null : await _history.GetVersionAsync(projectId, info.Id, ct);
        if (info is null || detail is null) return VersionNotFound(versionNumber);

        AssistantHistoryItems.Resolution resolution = AssistantHistoryItems.Resolve(detail.Items, request?.Items);
        if (resolution.Error is not null)
            return PublicError(StatusCodes.Status400BadRequest, InvalidItemsCode, ReadError(resolution.Error));

        ProjectHistoryRestoreResult? result;
        try
        {
            result = await _restore.RestoreAsync(projectId, info.Id, ProjectHistoryRestoreScope.Item, resolution.Refs, _currentUser.UserId, ct);
        }
        catch (ProjectHistoryRestoreConflictException ex)
        {
            return PublicError(StatusCodes.Status409Conflict, ex.Code, ex.Message);
        }
        catch (ProjectHistoryTooLargeException ex)
        {
            return PublicError(StatusCodes.Status413PayloadTooLarge, ex.Code,
                "This project has too many files to _restore safely; no changes were made.");
        }
        catch (ProjectHistoryNothingToRestoreException ex)
        {
            return PublicError(StatusCodes.Status400BadRequest, ProjectHistoryNothingToRestoreException.ErrorCode, ex.Message);
        }

        if (result is null) return VersionNotFound(versionNumber);
        ProjectHistoryVersionInfo? safety = await _history.GetVersionInfoAsync(projectId, result.SafetyVersionId, ct);
        Dictionary<(ProjectVersionItemKind, string), string?> names = detail.Items.ToDictionary(i => (i.Kind, i.Key), i => i.Name);
        return Ok(new PublicRestoreVersionView(
            info.Number, info.Name, safety?.Number,
            [.. result.Restored.Select(e => new PublicRestoredItemView(AssistantHistoryItems.KindLabel(e.Kind), AssistantHistoryItems.Label(e.Kind, e.Name)))],
            [.. result.Removed.Select(e => new PublicRestoredItemView(AssistantHistoryItems.KindLabel(e.Kind), AssistantHistoryItems.Label(e.Kind, e.Name)))],
            [.. result.Skipped.Select(s => new PublicSkippedItemView(AssistantHistoryItems.KindLabel(s.Kind), AssistantHistoryItems.Label(s.Kind, s.Name), s.Reason))],
            [.. result.Notices.Select(n => new PublicRestoreNoticeView(
                AssistantHistoryItems.KindLabel(n.Kind), AssistantHistoryItems.Label(n.Kind, names.GetValueOrDefault((n.Kind, n.Key))), n.Code))]));
    }

    private async Task<ProjectHistoryVersionInfo?> FindVersionAsync(Guid projectId, int number, CancellationToken ct)
    {
        if (number < 1 || number == int.MaxValue) return null;
        ProjectHistoryVersionsPage? page = await _history.ListVersionsAsync(projectId, 1, number + 1, ct);
        ProjectHistoryVersionInfo? first = page?.Versions.FirstOrDefault();
        return first is not null && first.Number == number ? first : null;
    }

    private ObjectResult VersionNotFound(int number) =>
        PublicError(StatusCodes.Status404NotFound, VersionNotFoundCode, $"Version {number} was not found.");

    private static string ReadError(string errorJson)
    {
        using JsonDocument doc = JsonDocument.Parse(errorJson);
        return doc.RootElement.TryGetProperty("error", out JsonElement e) ? e.GetString() ?? "Invalid items." : "Invalid items.";
    }

    private static PublicProjectVersionView ToView(ProjectHistoryVersionInfo v) => new(
        v.Number, v.Name, v.Cause, Utc(v.CreatedAt), v.ExpiresAt is { } e ? Utc(e) : null, v.CreatedByName, v.ItemCount, v.TotalBytes);
}
