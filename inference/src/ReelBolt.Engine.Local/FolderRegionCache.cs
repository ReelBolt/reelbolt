using System.Security.Cryptography;
using System.Text.Json;
using ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

namespace ReelBolt.Engine.Local;

/// <summary>
/// Keeps rendered region mezzanines as files under <c>&lt;root&gt;/.reelbolt/cache/regions/&lt;projectId&gt;/</c>.
/// Each mezzanine has a sidecar with its size and SHA-256: a hit is used only while the sidecar exists, the cached
/// file is a regular file inside the cache folder, and both its size and digest match. A store writes a temporary
/// file first and renames it, then writes the sidecar the same way, so a crash never leaves a half-written entry
/// that would later be rendered. Any doubt is a miss: the region is rendered again.
/// </summary>
public sealed class FolderRegionCache : IRegionCache
{
    public const string CacheFolder = "cache";
    public const string RegionsFolder = "regions";
    public const long MaxMezzanineBytes = 8L * 1024 * 1024 * 1024;

    private const int MaxEntryBytes = 4096;

    private readonly string _root;

    public FolderRegionCache(string root)
    {
        _root = Path.Combine(Path.GetFullPath(root), LocalStore.StateDirectoryName, CacheFolder, RegionsFolder);
    }

    public string DirectoryFor(Guid projectId) => Path.Combine(_root, projectId.ToString("D"));

    public string PathFor(Guid projectId, string recipeHash) => Path.Combine(DirectoryFor(projectId), recipeHash + ".mp4");

    public Task<bool> TryFetchAsync(Guid projectId, string recipeHash, string destinationPath, CancellationToken ct)
    {
        if (!IsSafeHash(recipeHash))
        {
            return Task.FromResult(false);
        }

        var source = PathFor(projectId, recipeHash);
        var entry = ReadEntry(projectId, recipeHash);
        if (entry is null || !IsConfinedRegularFile(source))
        {
            return Task.FromResult(false);
        }

        try
        {
            if (new FileInfo(source).Length != entry.SizeBytes)
            {
                return Task.FromResult(false);
            }

            File.Copy(source, destinationPath, overwrite: true);
            if (Matches(destinationPath, entry))
            {
                return Task.FromResult(true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        DeleteQuietly(destinationPath);
        return Task.FromResult(false);
    }

    public Task StoreAsync(Guid projectId, string recipeHash, string localPath, CancellationToken ct)
    {
        if (!IsSafeHash(recipeHash))
        {
            return Task.CompletedTask;
        }

        var directory = DirectoryFor(projectId);
        var final = PathFor(projectId, recipeHash);
        var entryPath = final + ".json";
        var temporary = final + ".tmp-" + Guid.NewGuid().ToString("N");
        var entryTemporary = entryPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(directory);
            File.Copy(localPath, temporary, overwrite: true);
            var entry = new CacheEntry(new FileInfo(temporary).Length, Hash(temporary));
            if (entry.SizeBytes > MaxMezzanineBytes)
            {
                DeleteQuietly(temporary);
                return Task.CompletedTask;
            }

            File.WriteAllText(entryTemporary, JsonSerializer.Serialize(entry, EntryJson));
            File.Move(temporary, final, overwrite: true);
            File.Move(entryTemporary, entryPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(temporary);
            DeleteQuietly(entryTemporary);
        }

        return Task.CompletedTask;
    }

    private CacheEntry? ReadEntry(Guid projectId, string recipeHash)
    {
        var path = PathFor(projectId, recipeHash) + ".json";
        if (!IsConfinedRegularFile(path))
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxEntryBytes)
            {
                return null;
            }

            var entry = JsonSerializer.Deserialize<CacheEntry>(File.ReadAllBytes(path), EntryJson);
            return entry is { SizeBytes: >= 0 and <= MaxMezzanineBytes } && IsSha256(entry.Sha256) ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private bool IsConfinedRegularFile(string path) =>
        ResolvedPath.IsInside(_root, path) && !ResolvedPath.IsLink(path) && File.Exists(path);

    private static bool Matches(string path, CacheEntry entry)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget is not null || info.Length != entry.SizeBytes)
        {
            return false;
        }

        return string.Equals(Hash(path), entry.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(c => char.IsAsciiHexDigit(c));

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSafeHash(string recipeHash) =>
        recipeHash.Length is > 0 and <= 128 && recipeHash.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static readonly JsonSerializerOptions EntryJson = new(JsonSerializerDefaults.Web);

    private sealed record CacheEntry(long SizeBytes, string Sha256);
}
