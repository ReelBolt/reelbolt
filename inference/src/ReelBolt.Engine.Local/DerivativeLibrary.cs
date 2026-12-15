using System.Text.Json;

namespace ReelBolt.Engine.Local;

/// <summary>The derivative files and per-source manifests under <c>&lt;root&gt;/.reelbolt/derivatives</c>; a manifest is only written once a state is settled.</summary>
public sealed class DerivativeLibrary(string directory)
{
    public const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Root { get; } = Path.GetFullPath(directory);

    public string DirectoryOf(Guid projectId, Guid fileId) =>
        Path.Combine(Root, projectId.ToString("N"), fileId.ToString("N"));

    public string EnsureDirectoryOf(Guid projectId, Guid fileId)
    {
        var path = DirectoryOf(projectId, fileId);
        PrivateFolders.Create(path);
        return path;
    }

    public DerivativeManifest? Read(Guid projectId, Guid fileId)
    {
        var path = Path.Combine(DirectoryOf(projectId, fileId), ManifestFileName);
        try
        {
            using var stream = File.OpenRead(path);
            var manifest = JsonSerializer.Deserialize<DerivativeManifest>(stream, Json);
            return manifest is { Kinds: not null, Sha256: not null } ? manifest : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Write(Guid projectId, Guid fileId, DerivativeManifest manifest)
    {
        var folder = EnsureDirectoryOf(projectId, fileId);
        var temporary = Path.Combine(folder, ManifestFileName + ".tmp");
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        File.Move(temporary, Path.Combine(folder, ManifestFileName), overwrite: true);
    }

    public void Delete(Guid projectId, Guid fileId) => TryDelete(DirectoryOf(projectId, fileId));

    public string? PathOf(Guid projectId, Guid fileId, string fileName)
    {
        if (fileName.Length == 0 || fileName != Path.GetFileName(fileName) || fileName == ManifestFileName)
        {
            return null;
        }

        var path = Path.Combine(DirectoryOf(projectId, fileId), fileName);
        return File.Exists(path) ? path : null;
    }

    public int Sweep(IReadOnlySet<(Guid ProjectId, Guid FileId)> live)
    {
        var removed = 0;
        if (!Directory.Exists(Root))
        {
            return removed;
        }

        foreach (var projectFolder in new DirectoryInfo(Root).EnumerateDirectories())
        {
            var projectKnown = Guid.TryParseExact(projectFolder.Name, "N", out var projectId);
            foreach (var fileFolder in projectFolder.EnumerateDirectories())
            {
                if (projectKnown && Guid.TryParseExact(fileFolder.Name, "N", out var fileId) && live.Contains((projectId, fileId)))
                {
                    continue;
                }

                TryDelete(fileFolder.FullName);
                removed++;
            }

            if (!projectFolder.EnumerateFileSystemInfos().Any())
            {
                TryDelete(projectFolder.FullName);
            }
        }

        return removed;
    }

    private static void TryDelete(string path)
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
}

internal static class PrivateFolders
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public static void Create(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(path))
            {
                PrivateDirectory.CreateOwnerOnly(path);
            }

            return;
        }

        Directory.CreateDirectory(path, OwnerOnly);
    }
}
