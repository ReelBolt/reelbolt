using System.Security.Cryptography;

namespace ReelBolt.Engine.Local;

/// <summary>A path the scanner refused, with its stable error code.</summary>
public sealed record RefusedPath(string RelPath, string Code);

/// <summary>Result of scanning one project folder.</summary>
public sealed record ProjectScanResult(
    ProjectRecord Project,
    IReadOnlyList<FileRecord> Files,
    IReadOnlyList<RefusedPath> Refused,
    IReadOnlyDictionary<string, string> ErrorCodes);

/// <summary>Treats each non-dot folder under the root as a project and indexes its media files without copying them.</summary>
public sealed class ProjectScanner
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v", ".mts", ".m2ts", ".mxf", ".ts", ".flv", ".wmv" };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg", ".opus", ".aiff", ".aif" };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".avif", ".heic", ".tif", ".tiff" };

    private readonly LocalStore _store;
    private readonly IFootageProbe _probe;

    public ProjectScanner(LocalStore store, IFootageProbe probe)
    {
        _store = store;
        _probe = probe;
    }

    public async Task<IReadOnlyList<ProjectScanResult>> ScanRootAsync(CancellationToken cancellationToken = default, Action<string, string>? onProjectFailed = null)
    {
        var results = new List<ProjectScanResult>();
        foreach (var directory in new DirectoryInfo(_store.Root).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (!ProjectFolders.IsAcceptable(_store.Root, directory.FullName))
            {
                continue;
            }

            try
            {
                results.Add(await ScanProjectAsync(directory.FullName, cancellationToken).ConfigureAwait(false));
            }
            catch (ProjectRefusedException ex)
            {
                onProjectFailed?.Invoke(directory.Name, ex.Code);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onProjectFailed?.Invoke(directory.Name, LocalErrorCodes.ScanFailed);
            }
        }

        return results;
    }

    public async Task<ProjectScanResult> ScanProjectAsync(string projectFolder, CancellationToken cancellationToken = default)
    {
        var folder = Path.GetFullPath(projectFolder);
        if (!ProjectFolders.IsAcceptable(_store.Root, folder))
        {
            throw new ProjectRefusedException(LocalErrorCodes.ProjectFolderRefused);
        }

        var project = _store.UpsertProject(Path.GetFileName(folder), folder);
        var existing = _store.ListFiles(project.Id).ToDictionary(f => f.RelPath, StringComparer.Ordinal);
        var refused = new List<RefusedPath>();
        var discovered = new List<string>();
        Enumerate(folder, folder, refused, discovered, WindowsPaths.HostIsCaseInsensitive);

        var seen = new HashSet<string>(discovered, StringComparer.Ordinal);
        var orphans = existing.Values.Where(f => !seen.Contains(f.RelPath)).ToList();
        var files = new List<FileRecord>();
        var errorCodes = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var rel in discovered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var linkPath = Path.Combine(folder, rel);
            if (ResolvedPath.TryOf(linkPath) is not { } realPath || !IsInside(folder, realPath))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.PathOutsideProject));
                continue;
            }

            if (!RegularFile.Is(realPath))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.NotRegularFile));
                continue;
            }

            var info = new FileInfo(realPath);
            var size = info.Length;
            var mtime = info.LastWriteTimeUtc.Ticks;
            var extension = Path.GetExtension(rel);

            if (existing.TryGetValue(rel, out var current)
                && current.Size == size
                && current.MtimeTicks == mtime
                && current.State != FileStates.ProbeUnavailable)
            {
                files.Add(current);
                continue;
            }

            var sha = await HashAsync(realPath, cancellationToken).ConfigureAwait(false);
            var previous = current ?? orphans.FirstOrDefault(o => o.Sha256 == sha);
            var sameContent = previous is not null && previous.Sha256 == sha && previous.State != FileStates.ProbeUnavailable;
            var record = sameContent
                ? previous! with { RelPath = rel, Size = size, MtimeTicks = mtime, IndexedAt = DateTimeOffset.UtcNow }
                : await IndexAsync(previous?.Id ?? Guid.NewGuid(), project.Id, rel, realPath, extension, size, mtime, sha, previous is not null, errorCodes, cancellationToken).ConfigureAwait(false);

            if (previous is null)
            {
                _store.InsertFile(record);
            }
            else
            {
                orphans.Remove(previous);
                _store.UpdateFile(record);
            }

            files.Add(record);
        }

        foreach (var orphan in orphans)
        {
            _store.DeleteFile(orphan.Id);
        }

        return new ProjectScanResult(project, files.OrderBy(f => f.RelPath, StringComparer.Ordinal).ToList(), refused, errorCodes);
    }

    private async Task<FileRecord> IndexAsync(
        Guid id,
        Guid projectId,
        string rel,
        string realPath,
        string extension,
        long size,
        long mtime,
        string sha,
        bool changed,
        Dictionary<string, string> errorCodes,
        CancellationToken cancellationToken)
    {
        var kind = ImageExtensions.Contains(extension) ? FileKinds.Image : FileKinds.Other;
        string? probeJson = null;
        var state = FileStates.Indexed;

        if (kind != FileKinds.Image && (VideoExtensions.Contains(extension) || AudioExtensions.Contains(extension)))
        {
            var outcome = await _probe.ProbeAsync(realPath, cancellationToken).ConfigureAwait(false);
            if (outcome.Available)
            {
                probeJson = outcome.ProbeJson;
                kind = outcome.HasVideo ? FileKinds.Video : outcome.HasAudio ? FileKinds.Audio : FileKinds.Other;
                state = kind is FileKinds.Video or FileKinds.Audio ? (changed ? FileStates.Changed : FileStates.New) : FileStates.Indexed;
            }
            else
            {
                var code = outcome.ErrorCode ?? LocalErrorCodes.FfprobeFailed;
                kind = VideoExtensions.Contains(extension) ? FileKinds.Video : FileKinds.Audio;
                state = code == LocalErrorCodes.FfprobeNotFound ? FileStates.ProbeUnavailable : FileStates.ProbeFailed;
                probeJson = $"{{\"error\":\"{code}\"}}";
                errorCodes[rel] = code;
            }
        }

        return new FileRecord(id, projectId, rel, size, mtime, sha, kind, probeJson, state, DateTimeOffset.UtcNow);
    }

    internal static bool IsOpaqueReparsePoint(string? linkTarget, FileAttributes attributes) =>
        linkTarget is null && attributes.HasFlag(FileAttributes.ReparsePoint);

    internal static HashSet<string> CaseDuplicates(IEnumerable<string> orderedNames)
    {
        var groups = orderedNames.GroupBy(name => name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1);
        return new HashSet<string>(groups.SelectMany(group => group), StringComparer.Ordinal);
    }

    internal static void Enumerate(string projectFolder, string directory, List<RefusedPath> refused, List<string> discovered, bool caseInsensitive)
    {
        var root = new DirectoryInfo(directory);
        var entries = root.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        var duplicates = caseInsensitive ? CaseDuplicates(entries.Where(e => !e.Name.StartsWith('.')).Select(e => e.Name)) : [];
        foreach (var entry in entries)
        {
            var rel = Path.GetRelativePath(projectFolder, entry.FullName).Replace('\\', '/');
            rel = rel[..(rel.LastIndexOf('/') + 1)] + entry.Name;
            if (entry.Name.StartsWith('.'))
            {
                continue;
            }

            if (duplicates.Contains(entry.Name))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.PathCaseDuplicate));
                continue;
            }

            if (!WindowsNames.IsPortablePart(entry.Name))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.NotRegularFile));
                continue;
            }
            if (IsOpaqueReparsePoint(entry.LinkTarget, entry.Attributes))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.NotRegularFile));
                continue;
            }

            if (entry.LinkTarget is not null)
            {
                var real = ResolvedPath.TryOf(entry.FullName);
                if (real is null || !IsInside(projectFolder, real))
                {
                    refused.Add(new RefusedPath(rel, LocalErrorCodes.PathOutsideProject));
                    continue;
                }

                if (Directory.Exists(real))
                {
                    continue;
                }
            }

            if (entry is DirectoryInfo subdirectory)
            {
                Enumerate(projectFolder, subdirectory.FullName, refused, discovered, caseInsensitive);
            }
            else if (!RegularFile.Is(entry.FullName))
            {
                refused.Add(new RefusedPath(rel, LocalErrorCodes.NotRegularFile));
            }
            else
            {
                discovered.Add(rel);
            }
        }
    }

    private static bool IsInside(string folder, string candidate) => ResolvedPath.IsInside(folder, candidate);

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }
}
