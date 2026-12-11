using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed partial class OutputPathPolicy(string scratchRoot, string? outputRoot)
{
    private readonly ConcurrentDictionary<string, byte> produced = new(StringComparer.Ordinal);

    public string Validate(string path, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathRooted(path)
            || path.Split('/', '\\').Any(part => part is ".." or "."))
        {
            throw Refuse("must be an absolute path without . or .. components");
        }

        if (!string.Equals(Path.GetExtension(path), requiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse($"must end in {requiredExtension}, the container this render writes");
        }

        var root = new[] { scratchRoot, outputRoot }
            .Where(r => r is not null)
            .Select(r => r!)
            .FirstOrDefault(r => path.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        if (root is null)
        {
            throw Refuse("must be inside the scratch root or the declared output root");
        }

        var parent = Path.GetDirectoryName(path)!;
        var current = root;
        foreach (var part in Path.GetRelativePath(root, parent).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."))
        {
            current = Path.Combine(current, part);
            var info = new DirectoryInfo(current);
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw Refuse("must be in an existing folder with no symbolic link on the way from the root");
            }

            RequireTrustedFolder(current);
        }

        var file = new FileInfo(path);
        if (file.LinkTarget is not null || Directory.Exists(path))
        {
            throw Refuse("must not be a link or a directory");
        }

        if (file.Exists && !produced.ContainsKey(path))
        {
            throw Refuse("is an existing file the engine did not write, and the engine never overwrites those");
        }

        return path;
    }

    public string TemporaryNameFor(string finalPath) =>
        Path.Combine(Path.GetDirectoryName(finalPath)!, $".engine-render-{Guid.NewGuid():N}{Path.GetExtension(finalPath)}");

    public void Commit(string temporaryPath, string finalPath)
    {
        if (!File.Exists(temporaryPath))
        {
            throw new RpcException(RpcErrorCodes.EngineError, "the render produced no output file", EngineErrorNames.RenderFailed);
        }

        if (produced.ContainsKey(finalPath) && File.Exists(finalPath))
        {
            File.Delete(finalPath);
        }

        if (OperatingSystem.IsWindows())
        {
            File.Move(temporaryPath, finalPath, overwrite: false);
        }
        else if (Link(temporaryPath, finalPath) != 0)
        {
            throw Refuse("appeared while the engine was rendering and the engine will not replace a file it did not write");
        }
        else
        {
            File.Delete(temporaryPath);
        }

        produced[finalPath] = 0;
    }

    private static void RequireTrustedFolder(string folder)
    {
        try
        {
            HostPathRules.RequireTrusted("outputPath", folder, "the folder it is in ");
        }
        catch (RpcException e)
        {
            throw Refuse(e.Details?["reason"]?.GetValue<string>() ?? "is in a folder that is not trusted");
        }
    }

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string created);

    private static RpcException Refuse(string reason) =>
        new(RpcErrorCodes.InvalidParams, $"params.outputPath {reason}", EngineErrorNames.InvalidParams, new JsonObject { ["field"] = "outputPath", ["reason"] = reason });
}
