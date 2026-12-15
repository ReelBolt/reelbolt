using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace ReelBolt.Engine.Local;

/// <summary>Analysis kinds the local passes produce.</summary>
public static class FootageKinds
{
    public const string Silence = "silence";
    public const string Shots = "shots";
    public const string Motion = "motion";
    public const string Events = "events";
    public const string Beats = "beats";
    public const string Transcript = "transcript";
}

/// <summary>Stable error codes stored on analysis rows that carry no result.</summary>
public static class FootageErrorCodes
{
    public const string PassFailed = "PASS_FAILED";
    public const string NotApplicable = "NOT_APPLICABLE";
    public const string ProbeUnreadable = "PROBE_UNREADABLE";
    public const string OutputTooLarge = "PASS_OUTPUT_TOO_LARGE";
    public const string OutputInvalid = "PASS_OUTPUT_INVALID";
    public const string ScratchUnavailable = "SCRATCH_UNAVAILABLE";
    public const string TranscriptionNotConfigured = "TRANSCRIPTION_NOT_CONFIGURED";
}

/// <summary>Kind and version of the row that records a file whose probe could not be used.</summary>
public static class FootageProbeRow
{
    public const string Kind = "probe";
    public const string Version = "1";
}

/// <summary>Result of one pass on one file; <see cref="Json"/> is null when <see cref="ErrorCode"/> is set.</summary>
public sealed record FootagePassOutcome(string Kind, string Version, string? Json, string? ErrorCode);

/// <summary>Seam over the analysis passes: silence, shots, motion, events and beats, and the transcript when a transcription provider is configured.</summary>
public interface IFootagePasses
{
    string VersionOf(string kind);

    Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken);
}

/// <summary>Computes missing analysis kinds for every indexed file, one file at a time, keyed by content digest.</summary>
public sealed class FootageIndexer
{
    public const int MaxProbeJsonChars = 1024 * 1024;
    public const int MaxPassJsonChars = 8 * 1024 * 1024;
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly LocalStore _store;
    private readonly IFootagePasses _passes;
    private readonly IClock _clock;
    private readonly Action<string>? _log;
    private readonly Action? _idle;
    private readonly TranscriptionAccess? _transcription;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly ConcurrentQueue<Guid> _priority = new();
    private readonly ConcurrentDictionary<Guid, byte> _requested = new();
    private readonly ConcurrentDictionary<Guid, byte> _transcriptRequested = new();

    public FootageIndexer(LocalStore store, IFootagePasses passes, IClock? clock = null, Action<string>? log = null, Action? idle = null, TranscriptionAccess? transcription = null)
    {
        _idle = idle;
        _transcription = transcription;
        _store = store;
        _passes = passes;
        _clock = clock ?? new SystemClock();
        _log = log;
    }

    public void Wake() => _wake.Release();

    public bool IsRequested(Guid fileId) => _requested.ContainsKey(fileId);

    public void Prioritise(Guid fileId, bool transcript = false)
    {
        _requested[fileId] = 0;
        if (transcript)
        {
            _transcriptRequested[fileId] = 0;
        }

        _priority.Enqueue(fileId);
        Wake();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var backoff = TimeSpan.Zero;
        try
        {
            while (true)
            {
                try
                {
                    await ProcessPendingAsync(cancellationToken).ConfigureAwait(false);
                    backoff = TimeSpan.Zero;
                    _idle?.Invoke();
                    await _wake.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Invoke($"indexer error: {ex.GetType().Name}");
                    backoff = backoff == TimeSpan.Zero ? TimeSpan.FromSeconds(1) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                    await _clock.DelayAsync(backoff, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> ProcessPendingAsync(CancellationToken cancellationToken)
    {
        var ran = 0;
        var projects = _store.ListProjects();
        while (_priority.TryDequeue(out var fileId))
        {
            var transcript = _transcriptRequested.TryRemove(fileId, out _);
            try
            {
                foreach (var project in projects)
                {
                    if (_store.ListFiles(project.Id).FirstOrDefault(f => f.Id == fileId) is { } urgent)
                    {
                        ran += await ProcessFileSafelyAsync(project, urgent, transcript, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _requested.TryRemove(fileId, out _);
            }
        }

        foreach (var project in projects)
        {
            foreach (var file in _store.ListFiles(project.Id))
            {
                ran += await ProcessFileSafelyAsync(project, file, false, cancellationToken).ConfigureAwait(false);
            }
        }

        return ran;
    }

    private async Task<int> ProcessFileSafelyAsync(ProjectRecord project, FileRecord file, bool transcript, CancellationToken cancellationToken)
    {
        try
        {
            return await ProcessFileAsync(project, file, transcript, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Invoke($"indexer failed on a file: {ex.GetType().Name}");
            return 0;
        }
    }

    private async Task<int> ProcessFileAsync(ProjectRecord project, FileRecord file, bool transcript, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (file.State is FileStates.ProbeUnavailable or FileStates.ProbeFailed)
        {
            return 0;
        }

        if (!ProjectFolders.IsAcceptable(_store.Root, project.Path))
        {
            return 0;
        }

        IReadOnlyList<string> expected;
        try
        {
            expected = ExpectedKinds(file).ToList();
        }
        catch (JsonException)
        {
            RecordUnreadableProbe(file);
            return 0;
        }

        if (transcript && expected.Contains(FootageKinds.Silence) && _transcription is not null && _transcription.Refusal(project.Id) is null)
        {
            expected = [.. expected, FootageKinds.Transcript];
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var existing = _store.AnalysisKeys(file.Sha256);
            var missing = expected.Where(kind => !existing.Contains((kind, _passes.VersionOf(kind)))).ToList();
            var results = new List<AnalysisRecord>();
            string? confined = ConfinedRegularFile(project.Path, file.RelPath);
            FileIdentity? identityBefore = confined is null ? null : Identity(confined);
            foreach (var kind in missing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await RunPassAsync(project, file, kind, cancellationToken).ConfigureAwait(false) is not { } record)
                {
                    return 0;
                }

                results.Add(record);
            }

            if (results.Count > 0)
            {
                if (await HashIfUnchangedAsync(project, file, cancellationToken).ConfigureAwait(false) is not { } hash)
                {
                    return 0;
                }

                if (!string.Equals(hash, file.Sha256, StringComparison.Ordinal))
                {
                    if (attempt == 1)
                    {
                        return 0;
                    }

                    file = file with { Sha256 = hash, State = FileStates.Changed };
                    _store.UpdateFile(file);
                    continue;
                }

                if (identityBefore is { } expectedIdentity && Identity(confined!) != expectedIdentity)
                {
                    return 0;
                }
            }

            foreach (var record in results)
            {
                _store.SaveAnalysis(record);
            }

            if (file.State != FileStates.Indexed)
            {
                _store.SetFileState(file.Id, FileStates.Indexed);
            }

            return results.Count;
        }

        return 0;
    }

    private void RecordUnreadableProbe(FileRecord file)
    {
        _store.SaveAnalysis(new AnalysisRecord(file.Sha256, FootageProbeRow.Kind, FootageProbeRow.Version, string.Empty, FootageErrorCodes.ProbeUnreadable, DateTimeOffset.UtcNow));
        _store.SetFileState(file.Id, FileStates.ProbeFailed);
    }

    private async Task<AnalysisRecord?> RunPassAsync(ProjectRecord project, FileRecord file, string kind, CancellationToken cancellationToken)
    {
        var path = ConfinedRegularFile(project.Path, file.RelPath);
        if (path is null || Fingerprint(path) != (file.Size, file.MtimeTicks))
        {
            return null;
        }

        var version = _passes.VersionOf(kind);
        FootagePassOutcome outcome;
        try
        {
            outcome = await _passes.RunAsync(path, file.ProbeJson ?? "{}", kind, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            outcome = new FootagePassOutcome(kind, version, null, FootageErrorCodes.PassFailed);
        }

        if (Fingerprint(path) != (file.Size, file.MtimeTicks))
        {
            return null;
        }

        var (json, error) = Validated(outcome);
        return new AnalysisRecord(file.Sha256, kind, version, json, error, DateTimeOffset.UtcNow);
    }

    private async Task<string?> HashIfUnchangedAsync(ProjectRecord project, FileRecord file, CancellationToken cancellationToken)
    {
        if (!ProjectFolders.IsAcceptable(_store.Root, project.Path) || ConfinedRegularFile(project.Path, file.RelPath) is not { } path)
        {
            return null;
        }

        try
        {
            if (Fingerprint(path) != (file.Size, file.MtimeTicks))
            {
                return null;
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (string Json, string? Error) Validated(FootagePassOutcome outcome)
    {
        if (outcome.ErrorCode is not null)
        {
            return (string.Empty, outcome.ErrorCode);
        }

        if (outcome.Json is null || outcome.Json.Length > MaxPassJsonChars)
        {
            return (string.Empty, FootageErrorCodes.OutputTooLarge);
        }

        try
        {
            using var document = JsonDocument.Parse(outcome.Json);
            return (outcome.Json, null);
        }
        catch (JsonException)
        {
            return (string.Empty, FootageErrorCodes.OutputInvalid);
        }
    }

    private static (long Size, long MtimeTicks) Fingerprint(string path)
    {
        var info = new FileInfo(path);
        return (info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static FileIdentity? Identity(string path)
    {
        using FileStream? stream = RegularFile.OpenRead(path);
        return stream is null ? null : RegularFile.IdentityOf(stream);
    }

    private static string? ConfinedRegularFile(string projectFolder, string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath) || Path.IsPathRooted(relPath) || relPath.Split('/', '\\').Any(segment => segment == ".."))
        {
            return null;
        }

        var combined = Path.Combine(projectFolder, relPath);
        var real = ResolvedPath.TryOf(combined);
        return real is not null && ResolvedPath.IsInside(projectFolder, real) && File.Exists(real) && RegularFile.Is(real) ? real : null;
    }

    /// <summary>The analysis kinds the indexer produces for a file, from its kind and its stored probe; empty when the probe cannot be read.</summary>
    public static IReadOnlyList<string> PlannedKinds(FileRecord file)
    {
        try
        {
            return [.. ExpectedKinds(file)];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<string> ExpectedKinds(FileRecord file)
    {
        var hasAudio = ReadHasAudio(file.ProbeJson);
        if (file.Kind == FileKinds.Video)
        {
            if (hasAudio)
            {
                yield return FootageKinds.Silence;
            }

            yield return FootageKinds.Shots;
            yield return FootageKinds.Motion;
            yield return FootageKinds.Events;
        }
        else if (file.Kind == FileKinds.Audio && hasAudio)
        {
            yield return FootageKinds.Silence;
            yield return FootageKinds.Beats;
        }
    }

    private static bool ReadHasAudio(string? probeJson)
    {
        if (string.IsNullOrWhiteSpace(probeJson))
        {
            return false;
        }

        if (probeJson.Length > MaxProbeJsonChars)
        {
            throw new JsonException("The stored probe is too large.");
        }

        using var document = JsonDocument.Parse(probeJson);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("hasAudio", out var value)
            && value.ValueKind == JsonValueKind.True;
    }
}
