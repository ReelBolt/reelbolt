using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>Raised when the scratch disk cannot take a stage in time, or a stage ran out of space. Platform-class, refunded.</summary>
public sealed class ScratchBusyException() : IOException(
    $"{ScratchDiskGuard.BusyCode}: the editing machines are busy; nothing was charged.")
{
}

/// <summary>
/// One guard in front of every stage that stages or decodes a whole source, so a 20 GB upload cannot fill
/// the scratch volume under the stages already running.
/// </summary>
public sealed class ScratchDiskGuard : IScratchDiskGuard
{
    public const string BusyCode = "SCRATCH_BUSY";
    public const long HeadroomBytes = 2L * 1024 * 1024 * 1024;
    public const double SourceMultiplier = 1.2;

    private static readonly object Gate = new();
    private static long reservedBytes;

    /// <summary>Set inside <see cref="QuietWaits"/>: a wait for space made there is not counted.</summary>
    private static readonly AsyncLocal<bool> QuietWaiter = new();

    private int _waiters;

    private readonly Func<long> _freeBytes;
    private readonly TimeSpan _maxWait;
    private readonly TimeSpan _poll;
    private readonly ILogger? _logger;

    public ScratchDiskGuard(
        IOptions<VideoEditingOptions> options, ILogger<ScratchDiskGuard> logger, Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
        : this(() => FreeBytes(options.Value.ScratchPath), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5), logger,
            configuration is null ? VideoSourceLimits.Default : VideoSourceLimits.From(configuration))
    {
    }

    public long MaxSourceBytes { get; }

    public int MaxSourceSeconds { get; }

    public ScratchDiskGuard(Func<long> freeBytes, TimeSpan maxWait, TimeSpan poll, ILogger? logger = null, VideoSourceLimits? limits = null)
    {
        MaxSourceBytes = (limits ?? VideoSourceLimits.Default).MaxBytes;
        MaxSourceSeconds = (limits ?? VideoSourceLimits.Default).MaxSeconds;
        _freeBytes = freeBytes;
        _maxWait = maxWait;
        _poll = poll;
        _logger = logger;
    }

    public static long Needed(long sourceBytes) =>
        (long)Math.Ceiling(Math.Max(0, sourceBytes) * SourceMultiplier) + HeadroomBytes;

    public bool TryReserve(long sourceBytes, out IDisposable lease)
    {
        long need = Needed(sourceBytes);
        lock (Gate)
        {
            if (_freeBytes() - reservedBytes >= need)
            {
                reservedBytes += need;
                lease = new Lease(need);
                return true;
            }
        }

        lease = default!;
        return false;
    }

    /// <inheritdoc />
    public bool HasWaiters => Volatile.Read(ref _waiters) > 0;

    /// <summary>
    /// Until the returned scope is disposed, a wait for space made by this async flow is not counted by
    /// <see cref="HasWaiters"/>. For background work that gives way to waiters: its own wait must not make it give way.
    /// </summary>
    public static IDisposable QuietWaits()
    {
        bool before = QuietWaiter.Value;
        QuietWaiter.Value = true;
        return new QuietScope(before);
    }

    public async Task<IDisposable> ReserveAsync(long sourceBytes, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + _maxWait;
        bool logged = false;
        bool counted = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (TryReserve(sourceBytes, out IDisposable lease))
                    return lease;
                if (!logged)
                {
                    _logger?.LogWarning("Scratch disk is full for a {Bytes}-byte source; waiting for space", sourceBytes);
                    logged = true;
                }

                if (DateTime.UtcNow + _poll > deadline)
                    throw new ScratchBusyException();
                if (!counted && !QuietWaiter.Value)
                {
                    Interlocked.Increment(ref _waiters);
                    counted = true;
                }

                await Task.Delay(_poll, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (counted)
                Interlocked.Decrement(ref _waiters);
        }
    }

    private sealed class QuietScope(bool before) : IDisposable
    {
        public void Dispose() => QuietWaiter.Value = before;
    }

    /// <summary>Whether <paramref name="exception"/> is the OS saying the disk is full.</summary>
    public static bool IsDiskFull(Exception? exception) =>
        exception is IOException io && (io.HResult is 28 or unchecked((int)0x80070070) || io.HResult == 0x70 ||
                                       io.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase));

    private static long FreeBytes(string path)
    {
        try
        {
            string probe = Path.GetFullPath(path);
            while (!Directory.Exists(probe) && Path.GetDirectoryName(probe) is { Length: > 0 } parent)
                probe = parent;
            return new DriveInfo(probe).AvailableFreeSpace;
        }
        catch (Exception)
        {
            // Cannot read the volume: fail closed (the caller waits, then SCRATCH_BUSY), never allow on a guess.
            return 0;
        }
    }

    private sealed class Lease(long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                lock (Gate)
                    reservedBytes = Math.Max(0, reservedBytes - bytes);
        }
    }
}

/// <summary>Timeout scopes of one stage, disposed newest first so the previous scope is restored.</summary>
public sealed class ScopeSet : IDisposable
{
    private readonly List<IDisposable> _scopes = [];

    public void Add(IDisposable scope) => _scopes.Add(scope);

    public void Dispose()
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
            _scopes[i].Dispose();
        _scopes.Clear();
    }
}
