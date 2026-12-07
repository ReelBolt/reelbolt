using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Inference.Api.Services.Marketplace;
using ReelBolt.Inference.Api.Services.Projects;
using ReelBolt.Inference.Api.Services.Storage;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;

namespace ReelBolt.Inference.Api.Controllers;

/// <summary>
/// The free open beta's sample project: a project that already holds a clip and a finished set of results, so a
/// person with no AI key yet can look around. Nothing is generated, so it costs no AI call and no platform spend.
/// </summary>
[ApiController]
[Route("api/v1/projects/sample-project")]
[Authorize]
public sealed class SampleProjectController : ControllerBase
{
    /// <summary>Name of the sample project.</summary>
    public const string ProjectName = "Sample project";

    /// <summary>Description given to the sample project. It is display text only: a member can edit it, so it never identifies the sample.</summary>
    public const string ProjectDescription = "reelbolt:sample-project";

    /// <summary>Source kind only this controller sets on the prepared results file; it identifies the sample project.</summary>
    internal const string SampleSourceKind = "sample_project";

    internal const string ClipFileName = "Sample clip.mp4";
    internal const string ResultsFileName = "Sample results.md";
    private const string ClipResource = "Samples.first-film.mp4";

    internal const string ClipSummary =
        "A 24 second synthetic film with four 6 second scenes joined by hard cuts, over a tone that goes silent for the last 1.8 seconds of each scene.";

    internal const string ResultsMarkdown = """
        # Sample results

        This is what a finished run looks like. It was prepared in advance: no AI model was called and nothing was charged.

        ## Summary
        A 24 second film in four scenes of 6 seconds each, joined by hard cuts.

        ## Scene list
        1. 0:00 to 0:06, a colour card with the text "Scene 1"
        2. 0:06 to 0:12, a test pattern
        3. 0:12 to 0:18, a colour card with the text "Scene 3"
        4. 0:18 to 0:24, colour bars

        ## Pauses found
        The audio is silent for the last 1.8 seconds of every scene, so each cut is a natural place to trim.

        ## Next step
        Connect your own AI keys under AI providers to run the same analysis on your footage.
        """;

    private readonly InferenceApiDbContext _db;
    private readonly ICurrentUser _currentUser;
    private readonly IProjectAccessService _projectAccess;
    private readonly IProjectCreationService _creation;
    private readonly IFileStorageService _fileStorage;
    private readonly IConfiguration _configuration;
    private readonly IPlanGateService? _planGate;
    private readonly ILogger<SampleProjectController> _logger;

    public SampleProjectController(
        InferenceApiDbContext db,
        ICurrentUser currentUser,
        IProjectAccessService projectAccess,
        IProjectCreationService creation,
        IFileStorageService fileStorage,
        IConfiguration configuration,
        IPlanGateService? planGate = null,
        ILogger<SampleProjectController>? logger = null)
    {
        _db = db;
        _currentUser = currentUser;
        _projectAccess = projectAccess;
        _creation = creation;
        _fileStorage = fileStorage;
        _configuration = configuration;
        _planGate = planGate;
        _logger = logger ?? NullLogger<SampleProjectController>.Instance;
    }

    /// <summary>
    /// Creates the organization's sample project, or returns the one it already has (200 with the same shape,
    /// 201 on first creation). Only while the open beta runs: otherwise 404 <c>SAMPLE_PROJECT_UNAVAILABLE</c>.
    /// Edit access and a verified email. No model is called and no summarization or indexing is queued.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<SampleProjectResponse>> Create(CancellationToken ct)
    {
        if (!OpenBetaOptions.IsEnabled(_configuration))
            return NotFound(new { code = "SAMPLE_PROJECT_UNAVAILABLE", message = "The sample project is only offered during the open beta." });
        if (_projectAccess.AuthorizeOrganization(ProjectPermission.Edit).ToFailure() is { } denied) return denied;
        if (EmailVerificationGate.Check(_currentUser) is { } unverified) return unverified;

        Guid organizationId = _currentUser.OrganizationId!.Value;
        await using MarketplaceKeyLock gate = await MarketplaceKeyLock.AcquireAsync(_db, $"sample-project:{organizationId}", ct);

        Guid? existingId = await _db.ProjectFiles.AsNoTracking()
            .Where(f => f.SourceKind == SampleSourceKind && f.Project.OrganizationId == organizationId)
            .OrderBy(f => f.UploadedAt)
            .Select(f => (Guid?)f.ProjectId)
            .FirstOrDefaultAsync(ct);
        if (existingId is { } found)
            return Ok(new SampleProjectResponse(found, false));

        if (await ReadClipAsync(ct) is not { } clip)
            return StatusCode(StatusCodes.Status500InternalServerError, new { code = "SAMPLE_MISSING", message = "The sample is not available." });
        byte[] results = Encoding.UTF8.GetBytes(ResultsMarkdown);

        if (_planGate is not null
            && await _planGate.CheckUploadAsync(organizationId, clip.LongLength + results.LongLength, ct) is { } overQuota)
            return overQuota.ToResult();

        ProjectCreationResult created = await _creation.CreateAsync(new ProjectCreationInput(ProjectName, ProjectDescription), ct);
        if (created.Failure is { } failure) return failure;
        Project project = created.Project!;

        project.AnalyzeOnUpload = false;
        project.UpdatedAt = DateTime.UtcNow;

        List<string> uploadedKeys = [];
        try
        {
            await AddFileAsync(project, ClipFileName, "video/mp4", "userFiles", clip, ClipSummary, uploadedKeys, ct);
            await AddFileAsync(project, ResultsFileName, "text/markdown", "agentFiles", results, ClipSummary, uploadedKeys, ct);
            await _db.SaveChangesAsync(ct);
            await gate.CommitAsync(ct);
        }
        catch
        {
            await DeleteUploadedAsync(project.Id, uploadedKeys);
            throw;
        }

        return StatusCode(StatusCodes.Status201Created, new SampleProjectResponse(project.Id, true));
    }

    private static async Task<byte[]?> ReadClipAsync(CancellationToken ct)
    {
        await using Stream? resource = typeof(SampleProjectController).Assembly.GetManifestResourceStream(ClipResource);
        if (resource is null) return null;
        using MemoryStream bytes = new();
        await resource.CopyToAsync(bytes, ct);
        return bytes.ToArray();
    }

    private async Task DeleteUploadedAsync(Guid projectId, List<string> keys)
    {
        foreach (string key in keys)
        {
            try
            {
                await _fileStorage.DeleteAsync(projectId, key, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete stored sample project blob {StorageKey} of project {ProjectId}", key, projectId);
            }
        }
    }

    private async Task AddFileAsync(
        Project project, string fileName, string mimeType, string category, byte[] content, string summary, List<string> uploadedKeys, CancellationToken ct)
    {
        Guid fileId = Guid.NewGuid();
        Dictionary<string, string> metadata = new()
        {
            ["project-id"] = project.Id.ToString(),
            ["owner-id"] = project.OwnerId.ToString(),
            ["org-id"] = project.OrganizationId.ToString(),
            ["uploaded-by"] = _currentUser.UserId.ToString(),
            ["project-file-id"] = fileId.ToString()
        };
        using MemoryStream stream = new(content);
        StoredFileObject stored = await _fileStorage.UploadAsync(
            project.Id, fileId, stream, fileName, mimeType, metadata, ct, category: category, originalPath: fileName);
        uploadedKeys.Add(stored.StorageKey);
        _db.ProjectFiles.Add(new ProjectFile
        {
            Id = fileId,
            ProjectId = project.Id,
            OriginalFileName = stored.OriginalFileName,
            OriginalPath = stored.OriginalPath,
            DirectoryPath = stored.DirectoryPath,
            Category = category,
            StorageKey = stored.StorageKey,
            StorageFileName = stored.StorageFileName,
            StorageBucket = stored.BucketName,
            StoragePrefix = stored.StoragePrefix,
            StorageMetadataJson = stored.StorageMetadataJson,
            MimeType = mimeType,
            SizeBytes = content.LongLength,
            AgentSummary = summary,
            SourceKind = SampleSourceKind,
            SummaryStatus = SummaryStatus.Done,
            IndexingStatus = FileIndexingStatus.NotIndexed,
            UploadedAt = DateTime.UtcNow
        });
    }
}

/// <summary>The sample project's id, and whether this call created it.</summary>
public sealed record SampleProjectResponse(Guid ProjectId, bool Created);
