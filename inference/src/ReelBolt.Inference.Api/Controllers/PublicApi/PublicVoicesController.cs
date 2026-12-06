using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.PublicApi;
using ReelBolt.Inference.Api.Services.Voices;
using ReelBolt.Inference.Api.Services.Workflows;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Inference.Api.Controllers.PublicApi;

/// <summary>
/// A project's voices: <c>GET /projects/{projectId}/voices</c>, the speech provider's public voice library
/// (<c>GET /projects/{projectId}/voices/library</c>) and <c>POST /projects/{projectId}/voices</c>, which adds one library voice.
/// A voice is never cloned over the API, so no recording and no consent statement is taken here. Adding is free.
/// </summary>
[Route("api/public/v1/projects/{projectId:guid}/voices")]
public sealed class PublicVoicesController : PublicResourceControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly ProjectVoiceLibraryService _library;

    public PublicVoicesController(
        InferenceApiDbContext db, ICurrentUser currentUser, IProjectAccessService projectAccess, ProjectVoiceLibraryService library)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _library = library;
    }

    public const string LibraryNotSupportedCode = "voice_library_not_supported";
    public const string LibraryFailedCode = "voice_library_failed";
    public const string NotALibraryVoiceCode = "not_a_library_voice";
    public const string VoiceInUseCode = "voice_id_in_use";

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet]
    [PublicOperationId("projects.voices.list")]
    [PublicApiExample(200, """{"items":[{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Aria","description":"warm, female","kind":"library","selectable":true,"unselectableReason":null,"retentionUntil":null,"createdAt":"2026-12-05T10:00:00Z"}]}""")]
    [ProducesResponseType(typeof(PublicVoiceListView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> List(Guid projectId, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        List<ProjectVoice> voices = await _db.ProjectVoices.AsNoTracking()
            .Where(v => v.ProjectId == projectId)
            .OrderByDescending(v => v.CreatedAt)
            .ToListAsync(ct);
        DateTime now = DateTime.UtcNow;
        return Ok(new PublicVoiceListView([.. voices.Select(v => ToView(v, now))]));
    }

    [RequireScope(ApiScopes.ProjectsRead)]
    [HttpGet("library")]
    [PublicOperationId("voices.library.search")]
    [PublicApiExample(200, """{"items":[{"voiceId":"fish-aria","name":"Aria","languages":["en","it"],"tags":["warm"],"previewAvailable":true}],"total":1,"page":1,"pageSize":24}""")]
    [ProducesResponseType(typeof(PublicVoiceLibraryView), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> SearchLibrary(
        Guid projectId, [FromQuery] string? q, [FromQuery] string? language, [FromQuery] int page = 1, CancellationToken ct = default)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        VoiceLibraryResult<VoiceLibraryResponse> result = await _library.SearchAsync(projectId, q, language, page, ct);
        if (result.Failure is { } failure) return LibraryRefusal(failure);

        VoiceLibraryResponse body = result.Value!;
        return Ok(new PublicVoiceLibraryView(
            [.. body.Items.Select(i => new PublicLibraryVoiceView(i.VoiceId, i.Name, i.Languages, i.Tags, i.PreviewAvailable))],
            body.Total, body.Page, body.PageSize));
    }

    [RequireScope(ApiScopes.ProjectsWrite)]
    [HttpPost]
    [PublicOperationId("projects.voices.addLibrary")]
    [PublicApiExample(201, """{"id":"3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23","name":"Aria","description":"warm","kind":"library","selectable":true,"unselectableReason":null,"retentionUntil":null,"createdAt":"2026-12-05T10:00:00Z"}""", Request = """{"voiceId":"fish-aria","name":"Aria"}""")]
    [ProducesResponseType(typeof(PublicVoiceView), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> AddLibrary(Guid projectId, [FromBody] PublicAddLibraryVoiceRequest? request, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.Edit, ct);
        if (access.Failure is { } denied) return PublicRefusal(denied);

        string vendorVoiceId = request?.VoiceId?.Trim() ?? string.Empty;
        if (vendorVoiceId.Length == 0 || vendorVoiceId.Length > 500)
            return InvalidRequest("voiceId is required: the voiceId the voice library search returned.");
        string? chosenName = string.IsNullOrWhiteSpace(request?.Name) ? null : request!.Name!.Trim();
        if (chosenName is { Length: > MaxNameChars })
            return InvalidRequest($"name must be at most {MaxNameChars} characters.");

        VoiceLibraryResult<VoiceLibraryItemResponse?> found = await _library.FindAsync(projectId, vendorVoiceId, ct);
        if (found.Failure is { } failure) return LibraryRefusal(failure);
        if (found.Value is not { } voice)
            return PublicError(StatusCodes.Status404NotFound, NotALibraryVoiceCode,
                "That id is not a public voice of the voice library. Find the voice with the library search and pass its voiceId.");

        if (await VoiceoverVoiceConsentSaveValidator.VendorRows(_db, projectId, [voice.VoiceId])
                .AnyAsync(v => v.ProjectId != projectId && v.Source == ProjectVoiceSource.Cloned, ct))
            return PublicError(StatusCodes.Status400BadRequest, VoiceInUseCode, VendorVoiceIdRule.Message(voice.VoiceId));

        string name = chosenName ?? (string.IsNullOrWhiteSpace(voice.Name) ? voice.VoiceId : voice.Name.Trim());
        if (name.Length > MaxNameChars) name = name[..MaxNameChars];
        string? description = voice.Tags.Count > 0 ? string.Join(", ", voice.Tags) : null;
        if (description is { Length: > MaxDescriptionChars }) description = description[..MaxDescriptionChars];

        ProjectVoice row = new()
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Name = name,
            Description = description,
            Source = ProjectVoiceSource.Library,
            RemoteVoiceId = voice.VoiceId,
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = _currentUser.UserId
        };
        _db.ProjectVoices.Add(row);
        await _db.SaveChangesAsync(ct);
        return StatusCode(StatusCodes.Status201Created, ToView(row, DateTime.UtcNow));
    }

    private const int MaxNameChars = 200;
    private const int MaxDescriptionChars = 2000;

    private ObjectResult LibraryRefusal(VoiceLibraryFailure failure) => failure.Kind switch
    {
        VoiceLibraryFailureKind.BadRequest => InvalidRequest(failure.Message),
        VoiceLibraryFailureKind.Unpriced => PublicError(StatusCodes.Status409Conflict, "model_unpriced", failure.Message),
        VoiceLibraryFailureKind.NotSupported => PublicError(StatusCodes.Status404NotFound, LibraryNotSupportedCode, failure.Message),
        _ => PublicError(StatusCodes.Status502BadGateway, LibraryFailedCode, failure.Message)
    };

    private static PublicVoiceView ToView(ProjectVoice v, DateTime now) => new(
        Id(v.Id), v.Name, v.Description, Camel(v.Source.ToString()), v.IsSelectable(now), v.UnselectableReason(now),
        v.RetentionUntil is { } until ? Utc(until) : null, Utc(v.CreatedAt));
}
