namespace ReelBolt.Engine.Local;

/// <summary>Time source for debouncing and polling, replaceable in tests.</summary>
public interface IClock
{
    DateTimeOffset Now { get; }

    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>The system clock.</summary>
public sealed class SystemClock : IClock
{
    public DateTimeOffset Now => DateTimeOffset.UtcNow;

    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}

/// <summary>Raises <see cref="Changed"/> with the path of anything that was added, changed or removed.</summary>
public interface IChangeSource : IDisposable
{
    event Action<string>? Changed;
}

/// <summary>Reports changes through a <see cref="FileSystemWatcher"/>, or by polling the root when no watcher can be created.</summary>
public sealed class FolderChangeSource : IChangeSource
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private readonly FileSystemWatcher? _watcher;
    private readonly CancellationTokenSource _stop = new();

    public FolderChangeSource(string root, IClock clock)
    {
        try
        {
            _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, EnableRaisingEvents = true };
            _watcher.Created += (_, e) => Changed?.Invoke(e.FullPath);
            _watcher.Changed += (_, e) => Changed?.Invoke(e.FullPath);
            _watcher.Deleted += (_, e) => Changed?.Invoke(e.FullPath);
            _watcher.Renamed += (_, e) =>
            {
                Changed?.Invoke(e.OldFullPath);
                Changed?.Invoke(e.FullPath);
            };
            _watcher.Error += (_, _) => Changed?.Invoke(root);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            _watcher?.Dispose();
            _watcher = null;
            _ = PollAsync(root, clock, _stop.Token);
        }
    }

    public event Action<string>? Changed;

    public bool UsesPolling => _watcher is null;

    public void Dispose()
    {
        _stop.Cancel();
        _watcher?.Dispose();
        _stop.Dispose();
    }

    private async Task PollAsync(string root, IClock clock, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await clock.DelayAsync(PollInterval, cancellationToken).ConfigureAwait(false);
                Changed?.Invoke(root);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>Debounces file-system changes, rescans the affected projects in the background and wakes the indexer.</summary>
public sealed class FootageWatcher
{
    private readonly string _root;
    private readonly IChangeSource _source;
    private readonly ProjectScanner _scanner;
    private readonly FootageIndexer _indexer;
    private readonly IClock _clock;
    private readonly TimeSpan _debounce;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly HashSet<string> _pending = new(WindowsPaths.HostComparer);
    private readonly object _gate = new();
    private bool _rescanAll;
    private bool _signaled;
    private readonly Action? _rescanned;
    private DateTimeOffset _lastEvent;

    public FootageWatcher(string root, IChangeSource source, ProjectScanner scanner, FootageIndexer indexer, IClock clock, TimeSpan? debounce = null, Action<string>? log = null, Action? rescanned = null)
    {
        _rescanned = rescanned;
        _root = Path.GetFullPath(root);
        _source = source;
        _scanner = scanner;
        _indexer = indexer;
        _clock = clock;
        _debounce = debounce ?? TimeSpan.FromSeconds(1);
        _log = log;
    }

    internal int PendingFolderCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    public const int MaxPendingFolders = 256;
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _source.Changed += OnChanged;
        var backoff = TimeSpan.Zero;
        try
        {
            while (true)
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await WaitForQuietAsync(cancellationToken).ConfigureAwait(false);
                    await RescanAsync(cancellationToken).ConfigureAwait(false);
                    _indexer.Wake();
                    _rescanned?.Invoke();
                    backoff = TimeSpan.Zero;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Invoke($"watcher error: {ex.GetType().Name}");
                    backoff = backoff == TimeSpan.Zero ? TimeSpan.FromSeconds(1) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                    lock (_gate)
                    {
                        _rescanAll = true;
                        _signaled = false;
                    }

                    await _clock.DelayAsync(backoff, cancellationToken).ConfigureAwait(false);
                    Signal();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _source.Changed -= OnChanged;
        }
    }

    private void OnChanged(string path)
    {
        var relative = Path.GetRelativePath(_root, Path.GetFullPath(path));
        if (WindowsPaths.LeavesRoot(relative))
        {
            return;
        }

        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        lock (_gate)
        {
            if (relative == ".")
            {
                _rescanAll = true;
            }
            else if (!first.StartsWith('.'))
            {
                if (_pending.Count >= MaxPendingFolders)
                {
                    _rescanAll = true;
                    _pending.Clear();
                }
                else
                {
                    _pending.Add(first);
                }
            }
            else
            {
                return;
            }

            _lastEvent = _clock.Now;
        }

        Signal();
    }

    private void Signal()
    {
        lock (_gate)
        {
            if (_signaled)
            {
                return;
            }

            _signaled = true;
        }

        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task WaitForQuietAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            await _clock.DelayAsync(_debounce, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_clock.Now - _lastEvent >= _debounce)
                {
                    return;
                }
            }
        }
    }

    private async Task RescanAsync(CancellationToken cancellationToken)
    {
        string[] folders;
        bool all;
        lock (_gate)
        {
            folders = [.. _pending];
            all = _rescanAll;
            _signaled = false;
            _pending.Clear();
            _rescanAll = false;
        }

        if (all)
        {
            await _scanner.ScanRootAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var folder in folders)
        {
            var path = Path.Combine(_root, folder);
            if (!ProjectFolders.IsAcceptable(_root, path))
            {
                continue;
            }

            try
            {
                await _scanner.ScanProjectAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"watcher scan failed: project={folder}");
            }
        }
    }
}
