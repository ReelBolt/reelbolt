using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed partial class PathScratchRootClaim : ScratchRootClaim
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly FileStream marker;
    private readonly long markerLength;

    private PathScratchRootClaim(string root, FileStream marker, string engineId)
    {
        Root = root;
        this.marker = marker;
        markerLength = marker.Length;
        EngineId = engineId;
    }

    public override string Root { get; }

    public override string EngineId { get; }

    public override bool BridgeClearsWork => true;

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public static ScratchRootClaim AcquireAt(string root)
    {
        var created = !Directory.Exists(root);
        if (created)
        {
            CreatePrivate(root);
            VerifyCreated(root);
        }
        else
        {
            VerifyExisting(root);
        }

        var markerPath = Path.Combine(root, MarkerName);
        if (File.Exists(markerPath) || new FileInfo(markerPath).LinkTarget is not null)
        {
            return Adopt(root, markerPath);
        }

        if (!created && Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchNotEmpty, "the scratch root has files in it and no engine marker, so the engine will not use or clear it");
        }

        var engineId = Guid.NewGuid().ToString("N");
        FileStream stream;
        try
        {
            stream = OpenMarker(markerPath, FileMode.CreateNew);
        }
        catch (IOException) when (File.Exists(markerPath))
        {
            return Adopt(root, markerPath);
        }

        var content = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["layout"] = MarkerLayout,
            ["engineId"] = engineId,
            ["created"] = DateTimeOffset.UtcNow.ToString("O"),
        });
        stream.Write(content);
        stream.Flush();
        return new PathScratchRootClaim(root, stream, engineId);
    }

    public override void EnsureIntact()
    {
        var markerPath = Path.Combine(Root, MarkerName);
        var info = new FileInfo(markerPath);
        if (!info.Exists || info.LinkTarget is not null || info.Length != markerLength)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchLost, "the scratch root lost its engine marker, so the engine will not clear anything in it");
        }
    }

    public override string PrepareWorkDirectory()
    {
        EnsureIntact();
        var work = new DirectoryInfo(WorkDirectory);
        if (work.LinkTarget is not null)
        {
            work.Delete();
        }

        return WorkDirectory;
    }

    public override void Dispose() => marker.Dispose();

    private static PathScratchRootClaim Adopt(string root, string markerPath)
    {
        if (new FileInfo(markerPath).LinkTarget is not null)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root is a link");
        }

        FileStream stream;
        try
        {
            stream = OpenMarker(markerPath, FileMode.Open);
        }
        catch (IOException)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchInUse, "another engine is using this scratch root");
        }

        try
        {
            var engineId = ReadMarker(stream);
            return new PathScratchRootClaim(root, stream, engineId);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string ReadMarker(FileStream stream)
    {
        if (stream.Length is 0 or > 4096)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root is not valid");
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return ParseMarker(bytes);
    }

    private static FileStream OpenMarker(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (mode == FileMode.CreateNew && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    private static void CreatePrivate(string directory)
    {
        if (MakeDirectory(directory, 0x1C0) != 0)
        {
            throw RpcException.InvalidParams("params.scratchRoot could not be created, or already exists");
        }
    }

    /// <summary>
    /// An EXISTING root the engine adopts is held to the same rules as one it creates: a real directory (not a link),
    /// owned by the user running the engine, and not writable by group or others. Without this, a root another user
    /// prepared could be adopted and then cleared.
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void VerifyExisting(string root)
    {
        var info = new DirectoryInfo(root);
        if (info.LinkTarget is not null)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchParentUntrusted, $"the existing scratch root '{root}' is a symbolic link");
        }

        if (HostPathRules.OwnerOf(root) is not { } owner || owner != HostPathRules.Geteuid())
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchParentUntrusted, $"the existing scratch root '{root}' is not owned by the user running the engine");
        }

        var mode = File.GetUnixFileMode(root);
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchParentUntrusted, $"the existing scratch root '{root}' is writable by group or others");
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void VerifyCreated(string root)
    {
        var info = new DirectoryInfo(root);
        if (info.LinkTarget is not null
            || HostPathRules.OwnerOf(root) is not { } owner || owner != HostPathRules.Geteuid()
            || File.GetUnixFileMode(root) != OwnerOnly
            || Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw RpcException.InvalidParams("params.scratchRoot was not created as an empty private directory owned by the caller");
        }
    }

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "mkdir", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf8)]
    private static partial int MakeDirectory(string path, uint mode);

}
