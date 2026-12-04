using Microsoft.EntityFrameworkCore;
using ReelBolt.Shared.Analysis;
using ReelBolt.WorkflowEngine.Data;

namespace ReelBolt.WorkflowEngine.Services.Video.Caching;

/// <summary>
/// Where the pass cache gets a source's digest: the very value <c>media_analysis_results</c> is keyed on (lower-case hex
/// SHA-256 of the file's bytes), already stored on the project file by the hash sweep. Nothing is hashed here.
/// </summary>
public interface IContentDigestLookup
{
    /// <summary>
    /// The digest of the object at <paramref name="storageKey"/> when the stored hash vouches for exactly <paramref name="version"/>
    /// (the store's ETag); null when there is no file row, no hash yet, or the hash was taken of other bytes.
    /// </summary>
    Task<string?> FindAsync(Guid projectId, string storageKey, string version, CancellationToken ct);
}

/// <summary>Reads <c>project_files.ContentSha256</c> (engine mapping, read-only) and trusts it only with a matching ETag.</summary>
public sealed class ProjectFileContentDigestLookup(IDbContextFactory<WorkflowEngineDbContext> dbFactory) : IContentDigestLookup
{
    public async Task<string?> FindAsync(Guid projectId, string storageKey, string version, CancellationToken ct)
    {
        await using WorkflowEngineDbContext db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        string? digest = await db.ProjectFiles.AsNoTracking()
            .Where(f => f.ProjectId == projectId && f.StorageKey == storageKey && f.ContentSha256ETag == version)
            .Select(f => f.ContentSha256).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return AnalysisAddress.IsDigest(digest) ? digest : null;
    }
}
