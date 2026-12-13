using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed class FdScratchRootClaim : ScratchRootClaim
{
    private readonly int rootFd;
    private readonly FileStream marker;
    private readonly LinuxDirectory.Identity rootIdentity;
    private readonly LinuxDirectory.Identity markerIdentity;

    private FdScratchRootClaim(string root, int rootFd, FileStream marker, string engineId, LinuxDirectory.Identity rootIdentity, LinuxDirectory.Identity markerIdentity)
    {
        Root = root;
        this.rootFd = rootFd;
        this.marker = marker;
        EngineId = engineId;
        this.rootIdentity = rootIdentity;
        this.markerIdentity = markerIdentity;
    }

    public override string Root { get; }

    public override string EngineId { get; }

    public override bool BridgeClearsWork => false;

    public static ScratchRootClaim AcquireAt(string root)
    {
        var parts = root.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var walked = "/";
        var parentFd = LinuxDirectory.OpenDirectory("/", out _);
        if (parentFd < 0)
        {
            throw Untrusted("/", "cannot be opened");
        }

        try
        {
            CheckTrusted(parentFd, walked);
            for (var i = 0; i < parts.Length - 1; i++)
            {
                walked = walked == "/" ? "/" + parts[i] : walked + "/" + parts[i];
                var next = LinuxDirectory.OpenDirectoryAt(parentFd, parts[i], out var errno);
                if (next < 0)
                {
                    throw Untrusted(walked, errno == LinuxDirectory.ENOENT ? "does not exist, and the engine does not create parent folders" : "is a symbolic link or not a directory");
                }

                LinuxDirectory.Close(parentFd);
                parentFd = next;
                CheckTrusted(parentFd, walked);
            }

            return Open(root, parentFd, parts[^1]);
        }
        finally
        {
            LinuxDirectory.Close(parentFd);
        }
    }

    private static ScratchRootClaim Open(string root, int parentFd, string leaf)
    {
        var created = false;
        var fd = LinuxDirectory.OpenDirectoryAt(parentFd, leaf, out var errno);
        if (fd < 0 && errno == LinuxDirectory.ENOENT)
        {
            if (LinuxDirectory.MakeDirectoryAt(parentFd, leaf, out var makeError))
            {
                created = true;
            }
            else if (makeError != LinuxDirectory.EEXIST)
            {
                throw RpcException.InvalidParams($"params.scratchRoot could not be created (error {makeError})");
            }

            fd = LinuxDirectory.OpenDirectoryAt(parentFd, leaf, out errno);
        }

        if (fd < 0)
        {
            throw RootRefused(errno);
        }

        try
        {
            var identity = LinuxDirectory.Stat(fd) ?? throw RootRefused(0);
            if (identity.Owner != HostPathRules.Geteuid())
            {
                throw RootRefused(0, "must be owned by the user running the engine");
            }

            var mode = identity.Mode & 0x1FF;
            if (created ? mode != 0x1C0 : (mode & 0x12) != 0)
            {
                throw RootRefused(0, created ? "was created with unexpected permissions" : "must not be writable by group or others");
            }

            return Claim(root, fd, created, identity);
        }
        catch
        {
            LinuxDirectory.Close(fd);
            throw;
        }
    }

    private static void CheckTrusted(int fd, string label)
    {
        var identity = LinuxDirectory.Stat(fd) ?? throw Untrusted(label, "cannot be inspected");
        if (identity.Owner != 0 && identity.Owner != HostPathRules.Geteuid())
        {
            throw Untrusted(label, "is owned by neither root nor the user running the engine");
        }

        if ((identity.Mode & 0x12) != 0 && (identity.Mode & 0x200) == 0)
        {
            throw Untrusted(label, "can be written to by group or others and is not sticky");
        }
    }

    private static RpcException Untrusted(string folder, string reason) =>
        new(
            RpcErrorCodes.EngineError,
            $"'{folder}' above the scratch root {reason}",
            EngineErrorNames.ScratchParentUntrusted,
            new System.Text.Json.Nodes.JsonObject { ["field"] = "scratchRoot", ["folder"] = folder, ["reason"] = reason });

    public override void EnsureIntact()
    {
        var onDisk = LinuxDirectory.StatNoFollow(Root);
        var markerOnDisk = LinuxDirectory.StatAtNoFollow(rootFd, MarkerName);
        var held = LinuxDirectory.Stat(rootFd);
        if (onDisk is null || markerOnDisk is null || held is null
            || onDisk.Value.Inode != rootIdentity.Inode || onDisk.Value.Device != rootIdentity.Device
            || markerOnDisk.Value.Inode != markerIdentity.Inode || markerOnDisk.Value.Device != markerIdentity.Device)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchLost, "the scratch root or its engine marker is no longer the one the engine claimed, so nothing will be cleared");
        }
    }

    public override string PrepareWorkDirectory()
    {
        EnsureIntact();
        var work = LinuxDirectory.OpenDirectoryAt(rootFd, WorkName, out var errno);
        if (work < 0 && errno != LinuxDirectory.ENOENT)
        {
            LinuxDirectory.Remove(rootFd, WorkName);
            work = -1;
        }

        if (work < 0)
        {
            if (!LinuxDirectory.MakeDirectoryAt(rootFd, WorkName, out var makeError))
            {
                throw new IOException($"could not create the work folder (error {makeError})");
            }

            return WorkDirectory;
        }

        try
        {
            LinuxDirectory.ClearContents(work);
        }
        finally
        {
            LinuxDirectory.Close(work);
        }

        return WorkDirectory;
    }

    public override void Dispose()
    {
        if (marker.CanRead)
        {
            LinuxDirectory.Unlock((int)marker.SafeFileHandle.DangerousGetHandle());
        }

        marker.Dispose();
        LinuxDirectory.Close(rootFd);
    }

    private static FdScratchRootClaim Claim(string root, int rootFd, bool created, LinuxDirectory.Identity rootIdentity)
    {
        var markerFd = LinuxDirectory.OpenFileAt(rootFd, MarkerName, create: false, out var errno);
        var fresh = false;
        if (markerFd < 0 && errno == LinuxDirectory.ENOENT)
        {
            if (LinuxDirectory.Entries(rootFd).Count > 0)
            {
                throw ScratchErrors.Refuse(EngineErrorNames.ScratchNotEmpty, "the scratch root has files in it and no engine marker, so the engine will not use or clear it");
            }

            markerFd = LinuxDirectory.OpenFileAt(rootFd, MarkerName, create: true, out errno);
            fresh = true;
        }

        if (markerFd < 0)
        {
            throw errno == LinuxDirectory.ELOOP
                ? ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root is a link")
                : ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, $"the engine marker in the scratch root cannot be opened (error {errno})");
        }

        FileStream? stream = null;
        try
        {
            if (!LinuxDirectory.TryLock(markerFd, out var lockError))
            {
                throw ScratchErrors.Refuse(
                    lockError == LinuxDirectory.EWOULDBLOCK ? EngineErrorNames.ScratchInUse : EngineErrorNames.ScratchMarkerInvalid,
                    lockError == LinuxDirectory.EWOULDBLOCK ? "another engine is using this scratch root" : $"the engine marker cannot be locked (error {lockError})");
            }

            stream = new FileStream(new SafeFileHandle(markerFd, ownsHandle: true), FileAccess.ReadWrite);
            string engineId;
            if (fresh)
            {
                engineId = Guid.NewGuid().ToString("N");
                stream.Write(NewMarker(engineId));
                stream.Flush();
            }
            else
            {
                if (stream.Length is 0 or > 4096)
                {
                    throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root is not valid");
                }

                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                engineId = ParseMarker(bytes);
            }

            var markerIdentity = LinuxDirectory.Stat(markerFd) ?? throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker cannot be read");
            return new FdScratchRootClaim(root, rootFd, stream, engineId, rootIdentity, markerIdentity);
        }
        catch
        {
            LinuxDirectory.Unlock(markerFd);
            if (stream is not null)
            {
                stream.Dispose();
            }
            else
            {
                LinuxDirectory.Close(markerFd);
            }

            throw;
        }
    }

    private static RpcException RootRefused(int errno, string? reason = null)
    {
        var text = reason ?? (errno == LinuxDirectory.ELOOP ? "must not be a symbolic link" : "must be a directory");
        return new RpcException(
            RpcErrorCodes.InvalidParams,
            $"params.scratchRoot {text}",
            EngineErrorNames.InvalidParams,
            new System.Text.Json.Nodes.JsonObject { ["field"] = "scratchRoot", ["reason"] = text });
    }
}
