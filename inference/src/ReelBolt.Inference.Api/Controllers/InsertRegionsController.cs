using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Follow;
using ReelBolt.Inference.Api.Services.Storage;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// Read side of one media file's tracked screen inserts (<c>r{n}</c>): the newest VideoAnalyze artifact that analysed
/// the source, project-scoped and held/quarantined aware. A foreign or missing project, media or source is the same
/// 404; a held source or analysis answers <c>analysed:false</c> with no regions. No storage key or whole artifact is
/// ever returned. The project is resolved through <see cref="IProjectAccessService"/> with View first.
/// </summary>
[ApiController]
[Route("api/v1/projects/{projectId:guid}/media/{mediaRef}/insert-regions")]
[Authorize]
public class InsertRegionsController : ControllerBase
{
    private readonly InferenceApiDbContext _db;
    private readonly IProjectAccessService _projectAccess;
    private readonly IFileStorageService _storage;
    private readonly ILogger<InsertRegionsController> _logger;

    public InsertRegionsController(
        InferenceApiDbContext db,
        IProjectAccessService projectAccess,
        IFileStorageService storage,
        ILogger<InsertRegionsController> logger)
    {
        _db = db;
        _projectAccess = projectAccess;
        _storage = storage;
        _logger = logger;
    }

    [HttpGet]
    public async Task<ActionResult<InsertRegionsResponse>> Get(Guid projectId, string mediaRef, CancellationToken ct)
    {
        ProjectAccessResult access = await _projectAccess.GetAsync(projectId, ProjectPermission.View, ct);
        if (access.Failure is { } denied) return denied;

        InsertRegionsRead read = await InsertRegionsReader.ReadAsync(_db, _storage, _logger, projectId, mediaRef, ct);
        return read.Found ? Ok(read.Response) : NotFound();
    }
}
