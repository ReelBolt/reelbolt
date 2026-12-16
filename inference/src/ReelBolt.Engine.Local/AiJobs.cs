using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ReelBolt.Engine.Local;

/// <summary>What the editor reads about one job.</summary>
public sealed record AiJobView(Guid Id, string Capability, string State, string? ErrorCode, string? Message, Guid? FileId, string? MessageCode = null);

/// <summary>The jobs the engine runs for AI capabilities: it polls each one, stores the produced media in the project folder and registers it as a project file.</summary>
public sealed partial class AiJobs : IAsyncDisposable
{
    public const int MaxActivePerCapability = 2;
    public const int MaxRetained = 200;
    public const long MaxVoiceBytes = 100L * 1024 * 1024;
    public const long MaxVideoBytes = 1024L * 1024 * 1024;
    public const long MaxImageBytes = 50L * 1024 * 1024;
    public const string OutputFolder = "AI";
    public const string TimedOutCode = "ai_timed_out";
    public const string OutputTooLargeCode = "ai_output_too_large";
    public const string OutputFailedCode = "ai_output_failed";
    public const string UnrecognisedExtension = ".bin";
    public const string UnrecognisedMessageCode = "ai_result_format_unrecognised";
    public const string UnrecognisedNote = "The result was saved in the AI folder of the project, but its format is not recognised, so it is not listed as a picture.";

    private readonly LocalStore _store;
    private readonly ProjectScanner _scanner;
    private readonly IClock _clock;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _maxDuration;
    private readonly ConcurrentDictionary<Guid, Job> _jobs = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _reserved = new();

    public AiJobs(LocalStore store, ProjectScanner scanner, IClock? clock = null, TimeSpan? pollInterval = null, TimeSpan? maxDuration = null)
    {
        _store = store;
        _scanner = scanner;
        _clock = clock ?? new SystemClock();
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(3);
        _maxDuration = maxDuration ?? TimeSpan.FromMinutes(30);
    }

    public bool TryReserve(string capability)
    {
        lock (_gate)
        {
            var active = _jobs.Values.Count(job => job.Capability == capability && !AiJobStates.IsTerminal(job.View().State));
            var held = _reserved.GetValueOrDefault(capability);
            if (active + held >= MaxActivePerCapability)
            {
                return false;
            }

            _reserved[capability] = held + 1;
            return true;
        }
    }

    public void Release(string capability)
    {
        lock (_gate)
        {
            _reserved[capability] = Math.Max(0, _reserved.GetValueOrDefault(capability) - 1);
        }
    }

    public AiJobView Begin(Guid projectId, IAiOperation operation, AiRemoteJob remote)
    {
        Prune();
        var job = new Job(Guid.NewGuid(), projectId, operation, remote);
        lock (_gate)
        {
            _jobs[job.Id] = job;
            _reserved[job.Capability] = Math.Max(0, _reserved.GetValueOrDefault(job.Capability) - 1);
        }

        job.Task = Task.Run(() => RunAsync(job));
        return job.View();
    }

    public AiJobView? Get(Guid projectId, Guid jobId) =>
        _jobs.TryGetValue(jobId, out var job) && job.ProjectId == projectId ? job.View() : null;

    public async Task<AiJobView?> CancelAsync(Guid projectId, Guid jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job) || job.ProjectId != projectId)
        {
            return null;
        }

        if (job.Cancel())
        {
            await job.CancelRemoteAsync().ConfigureAwait(false);
        }

        return job.View();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var job in _jobs.Values)
        {
            job.Stop();
        }

        try
        {
            await Task.WhenAll(_jobs.Values.Select(job => job.Task ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }
    }

    private async Task RunAsync(Job job)
    {
        var token = job.Token;
        try
        {
            var deadline = _clock.Now + _maxDuration;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var poll = await job.Operation.PollAsync(job.Remote, token).ConfigureAwait(false);
                if (poll.State == AiJobStates.Succeeded)
                {
                    await FinishAsync(job, token).ConfigureAwait(false);
                    return;
                }

                if (poll.State == AiJobStates.Failed)
                {
                    job.Fail(poll.ErrorCode ?? AiAccess.ProviderFailedCode, poll.Message ?? AiAccess.ProviderFailedMessage);
                    return;
                }

                if (poll.State == AiJobStates.Cancelled)
                {
                    job.Cancel();
                    return;
                }

                job.Progress(poll.State);
                if (_clock.Now >= deadline)
                {
                    job.Fail(TimedOutCode, "The provider took too long. Nothing was added to the project.");
                    await job.CancelRemoteAsync().ConfigureAwait(false);
                    return;
                }

                await _clock.DelayAsync(_pollInterval, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            job.Cancel();
        }
        catch (Exception ex)
        {
            var failure = AiFailures.Of(ex);
            job.Fail(failure.Code, failure.Message);
        }
    }

    private async Task FinishAsync(Job job, CancellationToken token)
    {
        var project = _store.FindProject(job.ProjectId);
        if (project is null)
        {
            job.Fail(OutputFailedCode, "The project is no longer there, so the result was not stored.");
            return;
        }

        await using var output = await job.Operation.ResultAsync(job.Remote, token).ConfigureAwait(false);
        var extension = ExtensionPattern().IsMatch(output.Extension) ? output.Extension : DefaultExtension(job.Capability);
        var prefix = job.Capability switch
        {
            AiCapabilityIds.Voice => "voice-over",
            AiCapabilityIds.Image => "generated-image",
            _ => "generated-clip",
        };
        var name = $"{prefix}-{_clock.Now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{job.Id.ToString("N")[..8]}{extension}";
        var staging = Path.Combine(_store.Root, LocalStore.StateDirectoryName, "ai-work");
        Directory.CreateDirectory(staging);
        var part = Path.Combine(staging, job.Id.ToString("N") + ".part");
        try
        {
            var limit = job.Capability switch
            {
                AiCapabilityIds.Voice => MaxVoiceBytes,
                AiCapabilityIds.Image => MaxImageBytes,
                _ => MaxVideoBytes,
            };
            if (!await CopyBoundedAsync(output.Content, part, limit, token).ConfigureAwait(false))
            {
                job.Fail(OutputTooLargeCode, "The result is larger than the engine accepts, so it was not stored.");
                return;
            }

            var folder = Path.Combine(project.Path, OutputFolder);
            Directory.CreateDirectory(folder);
            File.Move(part, Path.Combine(folder, name));
        }
        finally
        {
            File.Delete(part);
        }

        await _scanner.ScanProjectAsync(project.Path, token).ConfigureAwait(false);
        var registered = _store.ListFiles(project.Id).FirstOrDefault(file => file.RelPath == OutputFolder + "/" + name);
        if (registered is null && extension == UnrecognisedExtension)
        {
            job.Succeed(null, UnrecognisedNote);
            return;
        }

        if (registered is null)
        {
            job.Fail(OutputFailedCode, "The result was stored but the project did not accept it as a file.");
            return;
        }

        job.Succeed(registered.Id, extension == UnrecognisedExtension ? UnrecognisedNote : null);
    }

    private static string DefaultExtension(string capability) => capability switch
    {
        AiCapabilityIds.Voice => ".wav",
        AiCapabilityIds.Image => ".png",
        _ => ".mp4",
    };

    private static async Task<bool> CopyBoundedAsync(Stream source, string path, long limit, CancellationToken token)
    {
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                return false;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }

        return true;
    }

    private void Prune()
    {
        if (_jobs.Count < MaxRetained)
        {
            return;
        }

        foreach (var stale in _jobs.Values.Where(job => AiJobStates.IsTerminal(job.View().State)).OrderBy(job => job.Created).Take(_jobs.Count - MaxRetained / 2))
        {
            _jobs.TryRemove(stale.Id, out _);
        }
    }

    [GeneratedRegex(@"^\.[a-z0-9]{2,5}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ExtensionPattern();

    private sealed class Job(Guid id, Guid projectId, IAiOperation operation, AiRemoteJob remote)
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private string _state = AiJobStates.Queued;
        private string? _errorCode;
        private string? _message;
        private Guid? _fileId;
        private string? _messageCode;

        public Guid Id { get; } = id;

        public Guid ProjectId { get; } = projectId;

        public IAiOperation Operation { get; } = operation;

        public AiRemoteJob Remote { get; } = remote;

        public string Capability => Operation.Capability;

        public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;

        public CancellationToken Token => _cts.Token;

        public Task? Task { get; set; }

        public AiJobView View()
        {
            lock (_gate)
            {
                return new AiJobView(Id, Capability, _state, _errorCode, _message, _fileId, _messageCode);
            }
        }

        public void Progress(string state)
        {
            lock (_gate)
            {
                if (!AiJobStates.IsTerminal(_state))
                {
                    _state = state;
                }
            }
        }

        public void Succeed(Guid? fileId, string? note = null)
        {
            lock (_gate)
            {
                if (Finish(AiJobStates.Succeeded, null, note, fileId) && note is not null)
                {
                    _messageCode = UnrecognisedMessageCode;
                }
            }
        }

        public void Fail(string code, string message) => Finish(AiJobStates.Failed, code, message, null);

        public bool Cancel()
        {
            var changed = Finish(AiJobStates.Cancelled, null, null, null);
            _cts.Cancel();
            return changed;
        }

        public void Stop() => _cts.Cancel();

        public async Task CancelRemoteAsync()
        {
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await Operation.CancelAsync(Remote, limit.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        private bool Finish(string state, string? code, string? message, Guid? fileId)
        {
            lock (_gate)
            {
                if (AiJobStates.IsTerminal(_state))
                {
                    return false;
                }

                _state = state;
                _errorCode = code;
                _message = message;
                _fileId = fileId;
                return true;
            }
        }
    }
}
