using ReelBolt.WorkflowEngine.Services.Storage;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The production cache: mezzanines live in the project's object store under
/// <c>projects/{projectId}/agentFiles/timeline-render-cache/{hash}.mp4</c>, so a hit is a HEAD plus a
/// download and the artifact is scoped to the project it was rendered from (the hash covers asset
/// fingerprints, so a same-recipe object in another project would be identical bytes anyway, but a
/// per-project prefix is what the ownership checks everywhere else assume).
/// </summary>
public sealed class ObjectStoreRegionCache : IRegionCache
{
    public const string CacheDirectory = "timeline-render-cache";

    private readonly IProjectFileWorkspace _workspace;

    public ObjectStoreRegionCache(IProjectFileWorkspace workspace) => _workspace = workspace;

    public static string StorageKeyFor(Guid projectId, string recipeHash) =>
        $"projects/{projectId:D}/agentFiles/{CacheDirectory}/{recipeHash}.mp4";

    public async Task<bool> TryFetchAsync(Guid projectId, string recipeHash, string destinationPath, CancellationToken ct)
    {
        string key = StorageKeyFor(projectId, recipeHash);
        if (!await _workspace.ArtifactExistsAsync(projectId, key, ct).ConfigureAwait(false))
            return false;

        await _workspace.DownloadStorageKeyToFileAsync(projectId, key, destinationPath, ct).ConfigureAwait(false);
        return true;
    }

    public Task StoreAsync(Guid projectId, string recipeHash, string localPath, CancellationToken ct) =>
        _workspace.UploadArtifactAsync(projectId, localPath, $"{CacheDirectory}/{recipeHash}.mp4", "video/mp4", ct);
}
