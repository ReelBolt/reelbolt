using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Local;

/// <summary>What the registry resolved for the analysis results a document's masks name.</summary>
public sealed record SegmentationResolution(
    IReadOnlyDictionary<Guid, IReadOnlySet<string>> TrackIds,
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, SegmentationTrackFacts>> Facts,
    IReadOnlyList<Guid> Unverified,
    IReadOnlyDictionary<Guid, string>? Refused = null);

/// <summary>One verified mask file of a track: where it is and the lower-case SHA-256 it must have.</summary>
public sealed record VerifiedMaskFile(string LocalPath, string Sha256);

/// <summary>The masks a render may read, verified again at render time, per analysis and track.</summary>
public sealed record SegmentationRenderResolution(
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, SegmentationTrackFacts>> Facts,
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, VerifiedMaskFile>> Files,
    IReadOnlyList<Guid> Unverified,
    IReadOnlyDictionary<Guid, string>? Refused = null);

/// <summary>
/// Segmentation masks made in the cloud, registered per project from <c>&lt;project&gt;/.reelbolt/segmentation/manifest.json</c>
/// and keyed by the analysis step result id the timeline names. A mask is usable only while its files are regular files
/// inside the segmentation folder whose SHA-256 equals the recorded one; anything else is absent and reported unverified.
/// </summary>
public sealed partial class SegmentationRegistry(LocalStore store)
{
    public const string FolderName = "segmentation";
    public const string ManifestFileName = "manifest.json";
    public const int MaxManifestBytes = 1024 * 1024;
    public const int MaxEntries = 256;

    internal Action<string>? AfterManifestSizeCheck { get; init; }

    internal Action<string>? BeforeOpen { get; init; }

    internal Func<FileStream, FileIdentity?> IdentityOf { get; init; } = RegularFile.IdentityOf;
    public const long MaxMaskBytes = 2L * 1024 * 1024 * 1024;

    public const long MaxTotalHashBytes = 4L * 1024 * 1024 * 1024;

    private const int MaxCachedHashes = 1024;

    internal long TotalHashBudget { get; init; } = MaxTotalHashBytes;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Path, FileIdentity Identity), string> _knownHashes = new();
    private int _hashesComputed;

    public int HashesComputed => Volatile.Read(ref _hashesComputed);
    public const int MaxTracksPerEntry = 64;

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex("^g[0-9]+$")]
    private static partial Regex TrackIdPattern();

    public static string FolderOf(string projectPath) =>
        Path.Combine(projectPath, LocalStore.StateDirectoryName, FolderName);

    public const string ArtifactRequiredReason = "the manifest entry names no artifactFile and artifactSha256, which every mask needs";

    public int ImportManifest(Guid projectId) => Import(projectId).Entries.Count;

    private ManifestRead Import(Guid projectId)
    {
        if (ProjectPath(projectId) is not { } projectPath)
        {
            return ManifestRead.Empty;
        }

        var read = ReadManifest(projectPath);
        var entries = read.Entries;
        using var connection = store.Open();
        if (SameAsStored(connection, projectId, entries))
        {
            return read;
        }

        using var transaction = connection.BeginTransaction();
        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM segmentation_masks WHERE project_id = $project";
            clear.Parameters.AddWithValue("$project", projectId.ToString());
            clear.ExecuteNonQuery();
        }

        foreach (var entry in entries)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO segmentation_masks (project_id, step_result_id, track_ids_json, file, sha256, track_files_json, artifact_file, artifact_sha256, registered_at)
                VALUES ($project, $step, $tracks, $file, $sha, $trackFiles, $artifact, $artifactSha, $now)
                ON CONFLICT (project_id, step_result_id) DO UPDATE SET
                    track_ids_json = excluded.track_ids_json, file = excluded.file, sha256 = excluded.sha256,
                    track_files_json = excluded.track_files_json,
                    artifact_file = excluded.artifact_file, artifact_sha256 = excluded.artifact_sha256, registered_at = excluded.registered_at
                """;
            command.Parameters.AddWithValue("$project", projectId.ToString());
            command.Parameters.AddWithValue("$step", entry.StepResultId.ToString());
            command.Parameters.AddWithValue("$tracks", JsonSerializer.Serialize(entry.TrackIds));
            command.Parameters.AddWithValue("$file", entry.File);
            command.Parameters.AddWithValue("$sha", entry.Sha256.ToLowerInvariant());
            command.Parameters.AddWithValue("$trackFiles", (object?)TrackFilesJson(entry) ?? DBNull.Value);
            command.Parameters.AddWithValue("$artifact", (object?)entry.ArtifactFile ?? DBNull.Value);
            command.Parameters.AddWithValue("$artifactSha", (object?)entry.ArtifactSha256?.ToLowerInvariant() ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return read;
    }

    private static bool SameAsStored(Microsoft.Data.Sqlite.SqliteConnection connection, Guid projectId, List<ManifestEntry> entries)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT step_result_id, track_ids_json, file, sha256, track_files_json, artifact_file, artifact_sha256 FROM segmentation_masks WHERE project_id = $project";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        var stored = new Dictionary<string, (string Tracks, string File, string Sha, string? TrackFiles, string? Artifact, string? ArtifactSha)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                stored[reader.GetString(0)] = (
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6));
            }
        }

        return stored.Count == entries.Count && entries.All(entry =>
            stored.TryGetValue(entry.StepResultId.ToString(), out var row)
            && row.Tracks == JsonSerializer.Serialize(entry.TrackIds)
            && row.File == entry.File
            && row.Sha == entry.Sha256.ToLowerInvariant()
            && row.TrackFiles == TrackFilesJson(entry)
            && row.Artifact == entry.ArtifactFile
            && row.ArtifactSha == entry.ArtifactSha256?.ToLowerInvariant());
    }

    public SegmentationResolution Resolve(Guid projectId, IReadOnlyCollection<Guid> stepResultIds)
    {
        var trackIds = new Dictionary<Guid, IReadOnlySet<string>>();
        var facts = new Dictionary<Guid, IReadOnlyDictionary<string, SegmentationTrackFacts>>();
        var unverified = new List<Guid>();
        if (stepResultIds.Count == 0)
        {
            return new SegmentationResolution(trackIds, facts, unverified);
        }

        var refused = new Dictionary<Guid, string>();
        var imported = Import(projectId);
        var projectPath = ProjectPath(projectId);
        var cache = new ResolveCache();
        foreach (var id in stepResultIds.Distinct().Take(SegmentationTrackIdLookup.MaxStepResults))
        {
            if (Row(projectId, id) is not { } row)
            {
                if (imported.Refused.TryGetValue(id, out var reason))
                {
                    refused[id] = reason;
                }

                continue;
            }

            if (projectPath is null || Verify(projectPath, row, cache, useCrossValidationCache: true) is not { } verified)
            {
                unverified.Add(id);
                continue;
            }

            trackIds[id] = row.TrackIds.ToHashSet(StringComparer.Ordinal);
            if (verified.Facts.Count > 0)
            {
                facts[id] = verified.Facts;
            }
        }

        return new SegmentationResolution(trackIds, facts, unverified, refused);
    }

    /// <summary>
    /// Resolves the masks a render may read, per analysis and track. Unlike <see cref="Resolve"/> the files are
    /// hashed again in this one resolve (a tamper after a validation is caught) and no cross-validation hash cache
    /// is consulted.
    /// </summary>
    public SegmentationRenderResolution ResolveForRender(Guid projectId, IReadOnlyCollection<Guid> stepResultIds)
    {
        var facts = new Dictionary<Guid, IReadOnlyDictionary<string, SegmentationTrackFacts>>();
        var files = new Dictionary<Guid, IReadOnlyDictionary<string, VerifiedMaskFile>>();
        var unverified = new List<Guid>();
        if (stepResultIds.Count == 0)
        {
            return new SegmentationRenderResolution(facts, files, unverified);
        }

        var refused = new Dictionary<Guid, string>();
        var imported = Import(projectId);
        var projectPath = ProjectPath(projectId);
        var cache = new ResolveCache();
        foreach (var id in stepResultIds.Distinct().Take(SegmentationTrackIdLookup.MaxStepResults))
        {
            if (Row(projectId, id) is not { } row)
            {
                if (imported.Refused.TryGetValue(id, out var reason))
                {
                    refused[id] = reason;
                }

                continue;
            }

            if (projectPath is null || Verify(projectPath, row, cache, useCrossValidationCache: false) is not { } verified)
            {
                unverified.Add(id);
                continue;
            }

            facts[id] = verified.Facts;
            files[id] = verified.Files;
        }

        return new SegmentationRenderResolution(facts, files, unverified, refused);
    }

    private ManifestRead ReadManifest(string projectPath)
    {
        var folder = FolderOf(projectPath);
        var manifest = Path.Combine(folder, ManifestFileName);
        try
        {
            if (!IsConfinedRegularFile(projectPath, folder, manifest) || new FileInfo(manifest).Length > MaxManifestBytes)
            {
                return ManifestRead.Empty;
            }

            AfterManifestSizeCheck?.Invoke(manifest);
            using var stream = OpenConfined(projectPath, folder, manifest, hook: false);
            if (stream is null)
            {
                return ManifestRead.Empty;
            }

            var bytes = new byte[MaxManifestBytes + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length > MaxManifestBytes)
            {
                return ManifestRead.Empty;
            }

            using var document = JsonDocument.Parse(bytes.AsMemory(0, length));
            return ReadEntries(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return ManifestRead.Empty;
        }
    }

    private VerifiedEntry? Verify(string projectPath, ManifestEntry row, ResolveCache cache, bool useCrossValidationCache)
    {
        var folder = FolderOf(projectPath);
        var files = new Dictionary<string, VerifiedMaskFile>(StringComparer.Ordinal);
        var verifiedFiles = new Dictionary<(string File, string Sha256), bool>();
        foreach (var trackId in row.TrackIds)
        {
            if (TrackFileOf(row, trackId) is not { } track)
            {
                return null;
            }

            var key = (track.File, track.Sha256);
            if (!verifiedFiles.TryGetValue(key, out var verified))
            {
                verified = IsVerified(projectPath, folder, track.File, track.Sha256, MaxMaskBytes, cache, useCrossValidationCache);
                verifiedFiles[key] = verified;
            }

            if (!verified)
            {
                return null;
            }

            files[trackId] = new VerifiedMaskFile(Path.Combine(folder, track.File), track.Sha256.ToLowerInvariant());
        }

        if (row.ArtifactFile is null)
        {
            return new VerifiedEntry(new Dictionary<string, SegmentationTrackFacts>(), files);
        }

        var artifactPath = Path.Combine(folder, row.ArtifactFile);
        if (!IsConfinedRegularFile(projectPath, folder, artifactPath))
        {
            return null;
        }

        try
        {
            using var stream = OpenConfined(projectPath, folder, artifactPath);
            if (stream is null || stream.Length > SegmentationTrackIdLookup.MaxArtifactBytes)
            {
                return null;
            }

            var identity = IdentityOf(stream);
            var key = (artifactPath, stream.Length, File.GetLastWriteTimeUtc(artifactPath).Ticks, identity);
            if (!cache.Artifacts.TryGetValue(key, out var known))
            {
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                Interlocked.Increment(ref _hashesComputed);
                var sha = Convert.ToHexString(SHA256.HashData(bytes));
                var artifact = SegmentationTrackIdLookup.ParseAsync(new MemoryStream(bytes), CancellationToken.None).GetAwaiter().GetResult();
                known = (sha, SegmentationTrackFacts.FromArtifact(artifact));
                cache.Artifacts[key] = known;
            }

            if (!string.Equals(known.Sha, row.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return row.TrackIds.All(known.Parsed.ContainsKey)
                ? new VerifiedEntry(known.Parsed, files)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static (string File, string Sha256)? TrackFileOf(ManifestEntry row, string trackId) =>
        row.Tracks is null
            ? (row.File, row.Sha256)
            : row.Tracks.FirstOrDefault(track => string.Equals(track.Id, trackId, StringComparison.Ordinal)) is { } own
                ? (own.File, own.Sha256)
                : null;

    private static string? TrackFilesJson(ManifestEntry entry) =>
        entry.Tracks is null ? null : JsonSerializer.Serialize(entry.Tracks);

    private bool IsVerified(
        string projectPath, string folder, string file, string sha256, long maxBytes, ResolveCache cache, bool useCrossValidationCache)
    {
        var path = Path.Combine(folder, file);
        if (!IsConfinedRegularFile(projectPath, folder, path))
        {
            return false;
        }

        try
        {
            using var stream = OpenConfined(projectPath, folder, path);
            if (stream is null || stream.Length > maxBytes)
            {
                return false;
            }

            var identity = IdentityOf(stream);
            var key = (path, stream.Length, File.GetLastWriteTimeUtc(path).Ticks, identity);
            string? actual = null;
            if (useCrossValidationCache && identity is { } known)
            {
                _knownHashes.TryGetValue((path, known), out actual);
            }

            if (actual is null && !cache.Hashes.TryGetValue(key, out actual))
            {
                if (cache.HashedBytes + stream.Length > TotalHashBudget)
                {
                    return false;
                }

                cache.HashedBytes += stream.Length;
                actual = Convert.ToHexString(SHA256.HashData(stream));
                Interlocked.Increment(ref _hashesComputed);
                if (identity is not null && IdentityOf(stream) != identity)
                {
                    return false;
                }

                cache.Hashes[key] = actual;
                if (useCrossValidationCache && identity is { } stored)
                {
                    RememberHash(path, stored, actual);
                }
            }

            return string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RememberHash(string path, FileIdentity identity, string hash)
    {
        if (_knownHashes.Count >= MaxCachedHashes)
        {
            _knownHashes.Clear();
        }

        _knownHashes[(path, identity)] = hash;
    }

    internal int CachedHashes => _knownHashes.Count;

    private FileStream? OpenConfined(string projectPath, string folder, string path, bool hook = true)
    {
        if (RegularFile.ResolveFolder(folder) is not { } anchor || RegularFile.ResolveFolder(projectPath) is not { } project
            || !anchor.RealPath.StartsWith(project.RealPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return null;
        }

        if (hook)
        {
            BeforeOpen?.Invoke(path);
        }

        var stream = RegularFile.OpenRead(path);
        if (stream is null || RegularFile.IsInside(anchor, stream, path))
        {
            return stream;
        }

        stream.Dispose();
        return null;
    }

    private static bool IsConfinedRegularFile(string projectPath, string folder, string path)
    {
        if (!ResolvedPath.IsInside(projectPath, folder) || !ResolvedPath.IsInside(folder, path))
        {
            return false;
        }

        var info = new FileInfo(path);
        return info.Exists && info.LinkTarget is null && RegularFile.Is(path);
    }

    private static ManifestRead ReadEntries(JsonElement root)
    {
        var entries = new List<ManifestEntry>();
        var refused = new Dictionary<Guid, string>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("entries", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return ManifestRead.Empty;
        }

        if (array.GetArrayLength() > MaxEntries)
        {
            return ManifestRead.Empty;
        }

        foreach (var element in array.EnumerateArray())
        {
            if (TryReadEntry(element, out var withoutArtifact) is { } entry)
            {
                entries.Add(entry);
            }
            else if (withoutArtifact is { } step)
            {
                refused[step] = ArtifactRequiredReason;
            }
        }

        var duplicated = entries.GroupBy(e => e.StepResultId).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        entries.RemoveAll(e => duplicated.Contains(e.StepResultId));
        return new ManifestRead(entries, refused);
    }

    private static ManifestEntry? TryReadEntry(JsonElement element, out Guid? withoutArtifact)
    {
        withoutArtifact = null;
        if (element.ValueKind != JsonValueKind.Object
            || Text(element, "analysisStepResultId") is not { } stepText || !Guid.TryParse(stepText, out var step) || step == Guid.Empty
            || Text(element, "file") is not { } file || !IsRelative(file)
            || Text(element, "sha256") is not { } sha || !Sha256Pattern().IsMatch(sha)
            || !element.TryGetProperty("trackIds", out var tracks) || tracks.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var trackIds = new List<string>();
        foreach (var track in tracks.EnumerateArray())
        {
            if (track.ValueKind != JsonValueKind.String || track.GetString() is not { } id || !TrackIdPattern().IsMatch(id))
            {
                return null;
            }

            trackIds.Add(id);
        }

        if (trackIds.Count is 0 or > MaxTracksPerEntry || trackIds.Distinct(StringComparer.Ordinal).Count() != trackIds.Count)
        {
            return null;
        }

        List<ManifestTrack>? trackFiles = null;
        if (element.TryGetProperty("tracks", out var tracksElement))
        {
            if (tracksElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var byId = new Dictionary<string, ManifestTrack>(StringComparer.Ordinal);
            foreach (var track in tracksElement.EnumerateArray())
            {
                if (track.ValueKind != JsonValueKind.Object
                    || Text(track, "id") is not { } id || !TrackIdPattern().IsMatch(id)
                    || Text(track, "file") is not { } trackFile || !IsRelative(trackFile)
                    || Text(track, "sha256") is not { } trackSha || !Sha256Pattern().IsMatch(trackSha)
                    || !byId.TryAdd(id, new ManifestTrack(id, trackFile, trackSha)))
                {
                    return null;
                }
            }

            if (byId.Count != trackIds.Count || !trackIds.All(byId.ContainsKey))
            {
                return null;
            }

            trackFiles = [.. trackIds.Select(id => byId[id])];
        }

        var artifactFile = Text(element, "artifactFile");
        var artifactSha = Text(element, "artifactSha256");
        if (artifactFile is null || artifactSha is null)
        {
            withoutArtifact = step;
            return null;
        }

        if (!IsRelative(artifactFile) || !Sha256Pattern().IsMatch(artifactSha))
        {
            return null;
        }

        return new ManifestEntry(step, trackIds, file, sha, artifactFile, artifactSha, trackFiles);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsRelative(string file) =>
        file.Length is > 0 and <= 260 && !Path.IsPathRooted(file) && !file.Contains('\0')
        && file.Split('/', '\\').All(part => part is not ("" or "." or "..") && WindowsNames.IsPortablePart(part));

    private string? ProjectPath(Guid projectId) =>
        store.ListProjects().FirstOrDefault(project => project.Id == projectId)?.Path;

    private ManifestEntry? Row(Guid projectId, Guid stepResultId)
    {
        using var connection = store.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT track_ids_json, file, sha256, track_files_json, artifact_file, artifact_sha256 FROM segmentation_masks WHERE project_id = $project AND step_result_id = $step";
        command.Parameters.AddWithValue("$project", projectId.ToString());
        command.Parameters.AddWithValue("$step", stepResultId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var tracks = JsonSerializer.Deserialize<List<string>>(reader.GetString(0)) ?? [];
        var trackFiles = reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<List<ManifestTrack>>(reader.GetString(3));
        return new ManifestEntry(
            stepResultId,
            tracks,
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            trackFiles);
    }

    private sealed class ResolveCache
    {
        public long HashedBytes { get; set; }

        public Dictionary<(string Path, long Size, long MtimeTicks, FileIdentity? Identity), string> Hashes { get; } = [];

        public Dictionary<(string Path, long Size, long MtimeTicks, FileIdentity? Identity), (string Sha, IReadOnlyDictionary<string, SegmentationTrackFacts> Parsed)> Artifacts { get; } = [];
    }

    private sealed record ManifestRead(List<ManifestEntry> Entries, IReadOnlyDictionary<Guid, string> Refused)
    {
        public static ManifestRead Empty { get; } = new([], new Dictionary<Guid, string>());
    }

    private sealed record ManifestEntry(
        Guid StepResultId,
        IReadOnlyList<string> TrackIds,
        string File,
        string Sha256,
        string? ArtifactFile,
        string? ArtifactSha256,
        IReadOnlyList<ManifestTrack>? Tracks = null);

    private sealed record ManifestTrack(string Id, string File, string Sha256);

    private sealed record VerifiedEntry(
        IReadOnlyDictionary<string, SegmentationTrackFacts> Facts,
        IReadOnlyDictionary<string, VerifiedMaskFile> Files);
}
