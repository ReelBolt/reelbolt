using System.ComponentModel;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Makes the editor's lighter copies one at a time, in the order they were asked for. State is truthful: a kind is idle, pending,
/// running, ready, failed with a named code, or not needed. A ready copy is reused until the source's content changes, a copy of a
/// removed or changed source is deleted, and stopping the scheduler cancels the running tool.
/// </summary>
public sealed class DerivativeScheduler(
    LocalStore store,
    DerivativeLibrary library,
    IDerivativeProducer producer,
    string workRoot,
    TimeSpan? sweepEvery = null,
    ILogger? logger = null) : IAsyncDisposable
{
    private static readonly TimeSpan DefaultSweepEvery = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = logger ?? NullLogger.Instance;
    private readonly TimeSpan _sweepEvery = sweepEvery ?? DefaultSweepEvery;
    private readonly Channel<QueuedJob> _queue = Channel.CreateUnbounded<QueuedJob>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly Dictionary<(Guid FileId, string Kind), string> _live = [];
    private readonly Dictionary<(Guid FileId, string Kind), DerivativeKindState> _faulted = [];
    private Task? _loop;
    private int _disposed;

    /// <summary>The folder the copies live in.</summary>
    public DerivativeLibrary Library => library;

    private sealed record QueuedJob(Guid ProjectId, Guid FileId, string Kind);

    /// <summary>Clears the scratch left by a stopped run, removes copies of sources that are gone and starts the worker.</summary>
    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        TryDeleteTree(workRoot);
        Sweep();
        _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    /// <summary>The state of one kind of one source right now.</summary>
    public DerivativeKindState StateOf(FileRecord file, string kind)
    {
        if (!ProducedDerivativeKinds.Contains(kind))
        {
            return DerivativeKindState.NotNeeded(DerivativeCodes.NotProducedLocally);
        }

        lock (_gate)
        {
            if (_live.TryGetValue((file.Id, kind), out var live))
            {
                return DerivativeKindState.Of(live);
            }

            if (_faulted.TryGetValue((file.Id, kind), out var faulted))
            {
                return faulted;
            }
        }

        return CurrentManifest(file)?.Kinds.GetValueOrDefault(kind) ?? DerivativeKindState.Of(DerivativeStates.Idle);
    }

    /// <summary>The ready files of a source, in the order they were made.</summary>
    public IReadOnlyList<DerivativeFileRow> ReadyRows(FileRecord file) =>
        CurrentManifest(file)?.Kinds
            .Where(entry => entry.Value.State == DerivativeStates.Ready)
            .OrderBy(entry => ProducedDerivativeKinds.InOrder.ToList().IndexOf(entry.Key))
            .SelectMany(entry => entry.Value.Rows)
            .ToList() ?? [];

    /// <summary>
    /// Asks for kinds of a source. A kind that is pending, running, ready or not needed is left alone, and so is a failed one unless
    /// <paramref name="retryFailed"/> says a person asked again; an idle kind is queued.
    /// </summary>
    public void Request(FileRecord file, IEnumerable<string> kinds, bool retryFailed = false)
    {
        var wanted = kinds.Where(ProducedDerivativeKinds.Contains).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        foreach (var kind in ProducedDerivativeKinds.InOrder.Where(wanted.Contains))
        {
            var current = StateOf(file, kind).State;
            if (current is DerivativeStates.Pending or DerivativeStates.Running or DerivativeStates.Ready or DerivativeStates.NotNeeded
                || (current == DerivativeStates.Failed && !retryFailed))
            {
                continue;
            }

            if (NotNeededFor(file, kind) is { } code)
            {
                Settle(file, kind, DerivativeKindState.NotNeeded(code));
                continue;
            }

            lock (_gate)
            {
                if (!_live.TryAdd((file.Id, kind), DerivativeStates.Pending))
                {
                    continue;
                }

                _faulted.Remove((file.Id, kind));
            }

            _queue.Writer.TryWrite(new QueuedJob(file.ProjectId, file.Id, kind));
        }
    }

    /// <summary>Deletes the copies of files that are no longer in any project; returns how many source folders were removed.</summary>
    public int Sweep()
    {
        var live = store.ListProjects()
            .SelectMany(project => store.ListFiles(project.Id).Select(file => (project.Id, file.Id)))
            .ToHashSet();
        return library.Sweep(live);
    }

    private static string? NotNeededFor(FileRecord file, string kind) => file.Kind switch
    {
        FileKinds.Image => DerivativeCodes.StillImage,
        FileKinds.Audio when kind != ProducedDerivativeKinds.WaveformPeaks => DerivativeCodes.NoVideoStream,
        FileKinds.Video or FileKinds.Audio => null,
        _ => DerivativeCodes.NotMedia,
    };

    private static bool Matches(DerivativeManifest manifest, FileRecord file) =>
        manifest.Sha256 == file.Sha256 && manifest.Size == file.Size;

    private DerivativeManifest? CurrentManifest(FileRecord file)
    {
        var manifest = library.Read(file.ProjectId, file.Id);
        if (manifest is null)
        {
            return null;
        }

        if (Matches(manifest, file))
        {
            return manifest;
        }

        lock (_gate)
        {
            if (!_live.Keys.Any(key => key.FileId == file.Id))
            {
                library.Delete(file.ProjectId, file.Id);
            }
        }

        return null;
    }

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(_sweepEvery);
                try
                {
                    var job = await _queue.Reader.ReadAsync(idle.Token).ConfigureAwait(false);
                    await RunOneAsync(job, stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested)
                {
                    Sweep();
                }
                catch (ChannelClosedException)
                {
                    return;
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    _logger.LogError(ex, "The derivative worker met an error and goes on with the next job");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private async Task RunOneAsync(QueuedJob job, CancellationToken stop)
    {
        try
        {
            await RunJobAsync(job, stop).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "The {Kind} copy of a file could not be stored", job.Kind);
            lock (_gate)
            {
                _faulted[(job.FileId, job.Kind)] = DerivativeKindState.Failed(DerivativeCodes.StoreFailed);
                _live.Remove((job.FileId, job.Kind));
            }
        }
    }

    private async Task RunJobAsync(QueuedJob job, CancellationToken stop)
    {
        var project = store.FindProject(job.ProjectId);
        var file = store.ListFiles(job.ProjectId).FirstOrDefault(f => f.Id == job.FileId);
        if (project is null || file is null)
        {
            Forget(job);
            return;
        }

        SetLive(job, DerivativeStates.Running);
        DerivativeKindState outcome;
        try
        {
            var rows = await ProduceAsync(project, file, job.Kind, stop).ConfigureAwait(false);
            outcome = DerivativeKindState.Ready(rows);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Forget(job);
            throw;
        }
        catch (DerivativeNotNeededException ex)
        {
            outcome = DerivativeKindState.NotNeeded(ex.Code);
        }
        catch (DerivativeFailedException ex)
        {
            outcome = DerivativeKindState.Failed(ex.Code);
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "The tool for the {Kind} copy of a file could not be started", job.Kind);
            outcome = DerivativeKindState.Failed(DerivativeCodes.ToolNotFound);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The {Kind} copy of a file failed", job.Kind);
            outcome = DerivativeKindState.Failed(DerivativeCodes.ToolFailed);
        }

        Finish(job, file, outcome);
    }

    private void Finish(QueuedJob job, FileRecord started, DerivativeKindState outcome)
    {
        var current = store.ListFiles(job.ProjectId).FirstOrDefault(f => f.Id == job.FileId);
        if (current is null)
        {
            Forget(job);
            library.Delete(job.ProjectId, job.FileId);
            return;
        }

        if (current.Sha256 != started.Sha256 || current.Size != started.Size)
        {
            Forget(job);
            library.Delete(job.ProjectId, job.FileId);
            Request(current, [job.Kind]);
            return;
        }

        Settle(current, job.Kind, outcome);
        Forget(job);
    }

    private void Settle(FileRecord file, string kind, DerivativeKindState state)
    {
        var existing = library.Read(file.ProjectId, file.Id);
        var kinds = existing is not null && Matches(existing, file) ? existing.Kinds : [];
        kinds[kind] = state;
        library.Write(file.ProjectId, file.Id, new DerivativeManifest(file.Sha256, file.Size, kinds));
    }

    private async Task<IReadOnlyList<DerivativeFileRow>> ProduceAsync(ProjectRecord project, FileRecord file, string kind, CancellationToken stop)
    {
        var source = DerivativeSource.Resolve(store, project, file);
        var scratch = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
        PrivateFolders.Create(scratch);
        try
        {
            var link = Path.Combine(scratch, "source" + Path.GetExtension(file.RelPath));
            try
            {
                ScratchSource.Place(source, link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                throw new DerivativeFailedException(DerivativeCodes.SourceUnreadable);
            }

            if (library.Read(file.ProjectId, file.Id) is { } stored && !Matches(stored, file))
            {
                library.Delete(file.ProjectId, file.Id);
            }

            var output = library.EnsureDirectoryOf(file.ProjectId, file.Id);
            var finishedProxy = kind == ProducedDerivativeKinds.Proxy ? null : ReadyProxyPath(file);
            return await producer.ProduceAsync(new DerivativeJob(file, kind, link, output, finishedProxy), stop).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteTree(scratch);
        }
    }

    private string? ReadyProxyPath(FileRecord file)
    {
        var proxy = CurrentManifest(file)?.Kinds.GetValueOrDefault(ProducedDerivativeKinds.Proxy);
        return proxy is { State: DerivativeStates.Ready, Rows: [var row, ..] } ? library.PathOf(file.ProjectId, file.Id, row.FileName) : null;
    }

    private void SetLive(QueuedJob job, string state)
    {
        lock (_gate)
        {
            _live[(job.FileId, job.Kind)] = state;
        }
    }

    private void Forget(QueuedJob job)
    {
        lock (_gate)
        {
            _live.Remove((job.FileId, job.Kind));
        }
    }

    private static void TryDeleteTree(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _queue.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The derivative worker had stopped with an error");
            }
        }

        _stop.Dispose();
    }
}

/// <summary>Finds the real file of a project source, refusing anything that leaves the project folder or is not a regular file.</summary>
public static class DerivativeSource
{
    public static string Resolve(LocalStore store, ProjectRecord project, FileRecord file)
    {
        if (!ProjectFolders.IsAcceptable(store.Root, project.Path))
        {
            throw new DerivativeFailedException(LocalErrorCodes.ProjectFolderRefused);
        }

        if (file.RelPath.Length == 0 || Path.IsPathRooted(file.RelPath) || file.RelPath.Contains(':') || file.RelPath.Split('/', '\\').Any(segment => segment == ".."))
        {
            throw new DerivativeFailedException(LocalErrorCodes.PathOutsideProject);
        }

        var real = ResolvedPath.TryOf(Path.Combine(project.Path, file.RelPath));
        if (real is null || !File.Exists(real))
        {
            throw new DerivativeFailedException(DerivativeCodes.SourceMissing);
        }

        if (!ResolvedPath.IsInside(project.Path, real))
        {
            throw new DerivativeFailedException(LocalErrorCodes.PathOutsideProject);
        }

        return RegularFile.Is(real) ? real : throw new DerivativeFailedException(LocalErrorCodes.NotRegularFile);
    }
}
