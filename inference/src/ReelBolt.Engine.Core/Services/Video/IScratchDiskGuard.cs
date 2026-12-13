namespace ReelBolt.WorkflowEngine.Services.Video;

public interface IScratchDiskGuard
{
    /// <summary>
    /// Waits (bounded, cancellable) until the scratch volume, minus what other stages in this process
    /// already reserved, can hold <paramref name="sourceBytes"/> × 1.2 + 2 GiB, then returns a lease
    /// that holds that reservation until disposed. Throws <see cref="ScratchBusyException"/> on timeout.
    /// </summary>
    Task<IDisposable> ReserveAsync(long sourceBytes, CancellationToken ct);

    /// <summary>The same check without waiting: false when the space is not there right now.</summary>
    bool TryReserve(long sourceBytes, out IDisposable lease);

    /// <summary>
    /// True while at least one stage waits in <see cref="ReserveAsync"/> for space it did not get at once. Background
    /// work that holds a reservation reads it to give way. A guard that cannot tell answers false.
    /// </summary>
    bool HasWaiters => false;

    /// <summary>The platform's source limit (<c>VideoSources:MaxBytes</c>), checked before any staging.</summary>
    long MaxSourceBytes { get; }

    /// <summary>The platform's source length limit (<c>VideoSources:MaxSeconds</c>).</summary>
    int MaxSourceSeconds { get; }
}
