using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed partial class OutputPathPolicy(string scratchRoot, string? outputRoot)
{
    private const uint MoveWriteThrough = 0x8;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorAccessDenied = 5;
    private readonly ConcurrentDictionary<string, byte> produced = new(StringComparer.Ordinal);

    public string Validate(string path, string requiredExtension)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathRooted(path)
            || path.Split('/', '\\').Any(part => part is ".." or "."))
        {
            throw Refuse("must be an absolute path without . or .. components");
        }

        if (WindowsPaths.HostRefusal(path) is { } refusal)
        {
            throw Refuse($"must be a local drive path without devices, streams or reserved names ({refusal})");
        }

        if (OperatingSystem.IsWindows())
        {
            path = WindowsPaths.StripExtendedPrefix(path);
        }

        if (!string.Equals(Path.GetExtension(path), requiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse($"must end in {requiredExtension}, the container this render writes");
        }

        RequireUnlinkedParents(path);

        var file = new FileInfo(path);
        if (file.LinkTarget is not null || Directory.Exists(path) || (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw Refuse("must not be a link or a directory");
        }

        if (file.Exists && !produced.ContainsKey(path))
        {
            throw Refuse("is an existing file the engine did not write, and the engine never overwrites those");
        }

        return path;
    }

    private void RequireUnlinkedParents(string path)
    {
        var root = new[] { scratchRoot, outputRoot }
            .Where(r => r is not null)
            .Select(r => r!)
            .FirstOrDefault(r => WindowsPaths.IsUnder(r, path, WindowsPaths.HostComparison));
        if (root is null)
        {
            throw Refuse("must be inside the scratch root or the declared output root");
        }

        var parent = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
        {
            RequireRealRootAndUnlinkedAncestors(root);
        }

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

        if (OperatingSystem.IsWindows())
        {
            RequireSameRealFolder(root, parent);
        }
    }

    private static void RequireRealRootAndUnlinkedAncestors(string root)
    {
        for (var folder = new DirectoryInfo(root); folder is not null; folder = folder.Parent)
        {
            if (!folder.Exists || folder.LinkTarget is not null || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw Refuse($"must be inside a root with no symbolic link or junction in it or above it ({WindowsPaths.LinkedRoot})");
            }
        }
    }

    private static void RequireSameRealFolder(string root, string parent)
    {
        if (ResolvedPath.TryOf(root) is not { } realRoot || ResolvedPath.TryOf(parent) is not { } realParent
            || !WindowsPaths.IsUnderOrSame(realRoot, realParent, StringComparison.Ordinal))
        {
            throw Refuse($"must be inside the root by the folder's real name ({WindowsPaths.CaseVariantPath})");
        }
    }

    public string TemporaryNameFor(string finalPath) =>
        Path.Combine(Path.GetDirectoryName(finalPath)!, $".engine-render-{Guid.NewGuid():N}{Path.GetExtension(finalPath)}");

    public void Commit(string temporaryPath, string finalPath)
    {
        if (!File.Exists(temporaryPath))
        {
            throw new RpcException(RpcErrorCodes.EngineError, "the render produced no output file", EngineErrorNames.RenderFailed);
        }

        RequireUnlinkedParents(finalPath);
        if (produced.ContainsKey(finalPath) && File.Exists(finalPath))
        {
            File.Delete(finalPath);
        }

        if (OperatingSystem.IsWindows())
        {
            if (!MoveWithoutReplacing(temporaryPath, finalPath))
            {
                throw Refuse("appeared while the engine was rendering and the engine will not replace a file it did not write");
            }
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

    private static bool MoveWithoutReplacing(string temporaryPath, string finalPath)
    {
        if (MoveFileEx(WindowsPaths.ToExtendedForm(temporaryPath), WindowsPaths.ToExtendedForm(finalPath), MoveWriteThrough))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileExists or ErrorAlreadyExists or ErrorAccessDenied)
        {
            return false;
        }

        throw new IOException($"the render output could not be moved into place (error {error})");
    }

    [LibraryImport("kernel32", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existing, string created, uint flags);

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string created);

    private static RpcException Refuse(string reason) =>
        new(RpcErrorCodes.InvalidParams, $"params.outputPath {reason}", EngineErrorNames.InvalidParams, new JsonObject { ["field"] = "outputPath", ["reason"] = reason });
}
