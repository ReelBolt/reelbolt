namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// The cross-execution cache of rendered region mezzanines, keyed by
/// <see cref="RegionRecipeHasher"/>'s hash. A hit skips ffmpeg for that region entirely.
/// </summary>
public interface IRegionCache
{
    /// <summary>Copies the cached mezzanine for <paramref name="recipeHash"/> to <paramref name="destinationPath"/>, or returns false.</summary>
    Task<bool> TryFetchAsync(Guid projectId, string recipeHash, string destinationPath, CancellationToken ct);

    /// <summary>Stores a freshly rendered mezzanine under <paramref name="recipeHash"/>. Best-effort: a failure is logged by the caller and never fails the render.</summary>
    Task StoreAsync(Guid projectId, string recipeHash, string localPath, CancellationToken ct);
}

/// <summary>No cache: every region renders. Used by the golden-parity harness (whose P1 leg requires byte-identical argv across two runs) and by tests.</summary>
public sealed class NullRegionCache : IRegionCache
{
    public static readonly NullRegionCache Instance = new();

    public Task<bool> TryFetchAsync(Guid projectId, string recipeHash, string destinationPath, CancellationToken ct) => Task.FromResult(false);

    public Task StoreAsync(Guid projectId, string recipeHash, string localPath, CancellationToken ct) => Task.CompletedTask;
}
