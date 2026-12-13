using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>Holds the scratch reservations of one stage; disposing releases them all.</summary>
public sealed class ScratchLeases : IDisposable
{
    private readonly List<IDisposable> _leases = [];

    public void Add(IDisposable lease) => _leases.Add(lease);

    public void Dispose()
    {
        foreach (IDisposable lease in _leases)
            lease.Dispose();
        _leases.Clear();
    }

    /// <summary>
    /// Checks the project file's stored size against the platform source limit (throws
    /// <see cref="SourceTooLargeException"/>), then reserves scratch space for it and keeps the lease here.
    /// Returns the stored size (0 when unknown or no guard is configured, which means no timeout scaling).
    /// Only for a LOCAL workspace: a remote runner stages on its own disk and is bounded by the worker's own
    /// MaxStageBytes (which follows the same limit), so callers on a remote workspace skip this.
    /// </summary>
    public async Task<long> ReserveAsync(
        IScratchDiskGuard? guard,
        Storage.IProjectFileWorkspace files,
        Guid projectId,
        string storageKey,
        CancellationToken ct,
        bool localWorkspace = true)
    {
        if (guard is null)
            return 0;
        long bytes = await SourceBytesAsync(files, projectId, storageKey, ct).ConfigureAwait(false);
        if (bytes > guard.MaxSourceBytes)
            throw new SourceTooLargeException();
        if (localWorkspace)
            _leases.Add(await guard.ReserveAsync(bytes, ct).ConfigureAwait(false));
        return bytes;
    }

    public static async Task<long> SourceBytesAsync(
        Storage.IProjectFileWorkspace files, Guid projectId, string storageKey, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<Storage.ProjectWorkspaceFile> rows = await files.ListFilesAsync(projectId, ct).ConfigureAwait(false);
            return rows.FirstOrDefault(f => string.Equals(f.StorageKey, storageKey, StringComparison.Ordinal))?.SizeBytes ?? 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
    }
}

/// <summary>A source over the platform limit; the message carries the code so the failure classifier maps it.</summary>
public sealed class SourceTooLargeException() : IOException($"{VideoSourceLimits.TooLargeCode}: this source is larger than the platform can edit.")
{
}
