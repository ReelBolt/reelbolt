using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Rpc;

internal sealed record WindowsRootPath(string Full, string Drive, string[] Parts);

[SupportedOSPlatform("windows")]
internal static class WindowsAncestors
{
    private const uint AncestorAccess = WindowsNative.ListDirectory | WindowsNative.Traverse | WindowsNative.ReadAttributes | WindowsNative.ReadControl | WindowsNative.Synchronize;
    private const uint AncestorOptions = WindowsNative.DirectoryFile | WindowsNative.OpenReparsePoint | WindowsNative.SynchronousIo;

    public static WindowsRootPath Split(string field, string path)
    {
        var normalized = WindowsPaths.StripExtendedPrefix(WindowsPaths.NormalizeSeparators(path));
        if (WindowsPaths.Refusal(normalized) is { } refusal)
        {
            throw Refused(field, $"must be a local drive path without devices, streams or reserved names ({refusal})", refusal);
        }

        var absolute = Path.GetFullPath(normalized);
        var drive = absolute[..3];
        if (WindowsNative.IsRemoteDrive(drive))
        {
            throw Refused(field, "must be on a local drive, not a network drive", WindowsPaths.UncUnsupported);
        }

        var parts = absolute[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return new WindowsRootPath(drive + string.Join('\\', parts), drive, parts);
    }

    public static void CheckParents(string path)
    {
        var split = Split("scratchRoot", path);
        using var parent = Walk(split.Drive, split.Parts.AsSpan(0, Math.Max(0, split.Parts.Length - 1)));
    }

    public static SafeFileHandle Walk(string drive, ReadOnlySpan<string> ancestors)
    {
        var principals = WindowsNative.CurrentPrincipals();
        var current = WindowsNative.OpenByPath(drive, AncestorAccess);
        if (current.IsInvalid)
        {
            current.Dispose();
            throw Untrusted(drive, "cannot be opened");
        }

        try
        {
            CheckTrusted(current, drive, principals);
            var walked = drive.TrimEnd('\\');
            foreach (var part in ancestors)
            {
                walked = walked + "\\" + part;
                var status = WindowsNative.OpenRelative(current, part, AncestorAccess, WindowsNative.ShareAll, WindowsNative.DispositionOpen, AncestorOptions, null, out var next);
                if (status < 0)
                {
                    next.Dispose();
                    throw Untrusted(walked, Explain(status));
                }

                current.Dispose();
                current = next;
                CheckTrusted(current, walked, principals);
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    public static RpcException Untrusted(string folder, string reason) =>
        new(
            RpcErrorCodes.EngineError,
            $"'{folder}' above the scratch root {reason}",
            EngineErrorNames.ScratchParentUntrusted,
            new JsonObject { ["field"] = "scratchRoot", ["folder"] = folder, ["reason"] = reason });

    public static RpcException Refused(string field, string reason, string? code = null)
    {
        var data = new JsonObject { ["field"] = field, ["reason"] = reason };
        if (code is not null)
        {
            data["pathCode"] = code;
        }

        return new RpcException(RpcErrorCodes.InvalidParams, $"params.{field} {reason}", EngineErrorNames.InvalidParams, data);
    }

    private static string Explain(int status) => status switch
    {
        WindowsNative.StatusNameNotFound or WindowsNative.StatusPathNotFound => "does not exist, and the engine does not create parent folders",
        WindowsNative.StatusNotADirectory or WindowsNative.StatusFileIsADirectory => "is a symbolic link or not a directory",
        _ => $"cannot be opened (status 0x{status:X8})",
    };

    private static void CheckTrusted(SafeFileHandle handle, string label, WindowsPrincipals principals)
    {
        var facts = WindowsNative.Facts(handle) ?? throw Untrusted(label, "cannot be inspected");
        if (facts.IsReparsePoint)
        {
            throw Untrusted(label, "is a symbolic link or junction");
        }

        if (!facts.IsDirectory)
        {
            throw Untrusted(label, "is a symbolic link or not a directory");
        }

        var snapshot = WindowsNative.Snapshot(handle) ?? throw Untrusted(label, "has an owner and access list that cannot be read, so it cannot be trusted");
        if (WindowsAclRules.AncestorRefusal(snapshot, principals) is { } reason)
        {
            throw Untrusted(label, reason);
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsScratchRootClaim : ScratchRootClaim
{
    private const uint RootAccess = WindowsNative.ListDirectory | WindowsNative.AddFile | WindowsNative.AddSubdirectory | WindowsNative.Traverse
        | WindowsNative.DeleteChild | WindowsNative.ReadAttributes | WindowsNative.WriteAttributes | WindowsNative.ReadControl | WindowsNative.Synchronize;
    private const uint RootShare = WindowsNative.ShareRead | WindowsNative.ShareWrite;
    private const uint RootOptions = WindowsNative.DirectoryFile | WindowsNative.OpenReparsePoint | WindowsNative.SynchronousIo;
    private const uint MarkerAccess = WindowsNative.ReadData | WindowsNative.WriteData | WindowsNative.ReadAttributes | WindowsNative.Synchronize;
    private const uint MarkerOptions = WindowsNative.NonDirectoryFile | WindowsNative.OpenReparsePoint | WindowsNative.SynchronousIo;
    private const uint ProbeAccess = WindowsNative.ReadAttributes | WindowsNative.Synchronize;
    private const uint WorkAccess = WindowsNative.DeleteAccess | WindowsNative.ListDirectory | WindowsNative.ReadAttributes | WindowsNative.WriteAttributes | WindowsNative.Synchronize;

    private readonly SafeFileHandle rootHandle;
    private readonly FileStream marker;
    private readonly WindowsFileKey rootKey;
    private readonly WindowsFileKey markerKey;
    private readonly string fullRoot;

    private WindowsScratchRootClaim(string root, string fullRoot, SafeFileHandle rootHandle, FileStream marker, string engineId, WindowsFileKey rootKey, WindowsFileKey markerKey)
    {
        Root = root;
        this.fullRoot = fullRoot;
        this.rootHandle = rootHandle;
        this.marker = marker;
        EngineId = engineId;
        this.rootKey = rootKey;
        this.markerKey = markerKey;
    }

    public override string Root { get; }

    public override string EngineId { get; }

    public override bool BridgeClearsWork => false;

    public static ScratchRootClaim AcquireAt(string root)
    {
        var split = WindowsAncestors.Split("scratchRoot", root);
        if (split.Parts.Length == 0)
        {
            throw WindowsAncestors.Refused("scratchRoot", "must not be the filesystem root");
        }

        using var parent = WindowsAncestors.Walk(split.Drive, split.Parts.AsSpan(0, split.Parts.Length - 1));
        return Open(root, split.Full, parent, split.Parts[^1]);
    }

    public override void EnsureIntact()
    {
        using var onDisk = WindowsNative.OpenByPath(fullRoot, WindowsNative.ReadAttributes);
        var rootNow = onDisk.IsInvalid ? null : WindowsNative.Facts(onDisk);
        var markerNow = ProbeMarker();
        if (rootNow is not { IsReparsePoint: false } || rootNow.Value.Key != rootKey
            || markerNow is not { IsReparsePoint: false } || markerNow.Value.Key != markerKey)
        {
            throw ScratchErrors.Refuse(EngineErrorNames.ScratchLost, "the scratch root or its engine marker is no longer the one the engine claimed, so nothing will be cleared");
        }
    }

    public override string PrepareWorkDirectory()
    {
        EnsureIntact();
        var status = WindowsNative.OpenRelative(rootHandle, WorkName, WorkAccess, WindowsNative.ShareAll, WindowsNative.DispositionOpen, WindowsNative.OpenReparsePoint | WindowsNative.SynchronousIo, null, out var work);
        using (work)
        {
            if (status >= 0)
            {
                var facts = WindowsNative.Facts(work) ?? throw new IOException("could not inspect the work folder");
                if (facts.IsDirectory && !facts.IsReparsePoint)
                {
                    WindowsNative.ClearContents(work);
                    return WorkDirectory;
                }

                WindowsNative.MarkDeleted(work, WorkName);
            }
            else if (status is not (WindowsNative.StatusNameNotFound or WindowsNative.StatusPathNotFound))
            {
                throw new IOException($"could not open the work folder (status 0x{status:X8})");
            }
        }

        var descriptor = PrivateDirectory.OwnerOnlySecurity(new SecurityIdentifier(WindowsNative.CurrentPrincipals().UserSid)).GetSecurityDescriptorBinaryForm();
        var created = WindowsNative.OpenRelative(rootHandle, WorkName, WindowsNative.ReadAttributes | WindowsNative.Synchronize, WindowsNative.ShareAll, WindowsNative.DispositionCreate, WindowsNative.DirectoryFile | WindowsNative.OpenReparsePoint | WindowsNative.SynchronousIo, descriptor, out var fresh);
        fresh.Dispose();
        if (created < 0)
        {
            throw new IOException($"could not create the work folder (status 0x{created:X8})");
        }

        return WorkDirectory;
    }

    public override void Dispose()
    {
        marker.Dispose();
        rootHandle.Dispose();
    }

    private static ScratchRootClaim Open(string root, string fullRoot, SafeFileHandle parent, string leaf)
    {
        var principals = WindowsNative.CurrentPrincipals();
        var created = false;
        var status = WindowsNative.OpenRelative(parent, leaf, RootAccess, RootShare, WindowsNative.DispositionOpen, RootOptions, null, out var handle);
        if (status == WindowsNative.StatusNameNotFound)
        {
            handle.Dispose();
            var descriptor = PrivateDirectory.OwnerOnlySecurity(new SecurityIdentifier(principals.UserSid)).GetSecurityDescriptorBinaryForm();
            status = WindowsNative.OpenRelative(parent, leaf, RootAccess, RootShare, WindowsNative.DispositionCreate, RootOptions, descriptor, out handle);
            if (status >= 0)
            {
                created = true;
            }
            else if (status == WindowsNative.StatusNameCollision)
            {
                status = WindowsNative.OpenRelative(parent, leaf, RootAccess, RootShare, WindowsNative.DispositionOpen, RootOptions, null, out handle);
            }
            else
            {
                throw RpcException.InvalidParams($"params.scratchRoot could not be created (status 0x{status:X8})");
            }
        }

        if (status < 0)
        {
            handle.Dispose();
            throw WindowsAncestors.Refused("scratchRoot", status is WindowsNative.StatusNotADirectory or WindowsNative.StatusFileIsADirectory
                ? "must be a directory"
                : $"cannot be opened (status 0x{status:X8})");
        }

        try
        {
            var facts = WindowsNative.Facts(handle) ?? throw WindowsAncestors.Refused("scratchRoot", "must be a directory");
            if (facts.IsReparsePoint)
            {
                throw WindowsAncestors.Refused("scratchRoot", "must not be a symbolic link or junction");
            }

            if (!facts.IsDirectory)
            {
                throw WindowsAncestors.Refused("scratchRoot", "must be a directory");
            }

            var snapshot = WindowsNative.Snapshot(handle) ?? throw WindowsAncestors.Refused("scratchRoot", "has an owner and access list that cannot be read");
            if (WindowsAclRules.RootRefusal(snapshot, principals, created) is { } reason)
            {
                throw WindowsAncestors.Refused("scratchRoot", reason);
            }

            return Claim(root, fullRoot, handle, facts.Key);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static ScratchRootClaim Claim(string root, string fullRoot, SafeFileHandle rootHandle, WindowsFileKey rootKey)
    {
        var status = WindowsNative.OpenRelative(rootHandle, MarkerName, MarkerAccess, 0, WindowsNative.DispositionOpen, MarkerOptions, null, out var markerHandle);
        var fresh = false;
        if (status == WindowsNative.StatusNameNotFound)
        {
            markerHandle.Dispose();
            if (WindowsNative.ListNames(rootHandle).Count > 0)
            {
                throw ScratchErrors.Refuse(EngineErrorNames.ScratchNotEmpty, "the scratch root has files in it and no engine marker, so the engine will not use or clear it");
            }

            status = WindowsNative.OpenRelative(rootHandle, MarkerName, MarkerAccess, 0, WindowsNative.DispositionCreate, MarkerOptions, null, out markerHandle);
            fresh = true;
        }

        if (status < 0)
        {
            markerHandle.Dispose();
            throw status == WindowsNative.StatusSharingViolation
                ? ScratchErrors.Refuse(EngineErrorNames.ScratchInUse, "another engine is using this scratch root")
                : ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, $"the engine marker in the scratch root cannot be opened (status 0x{status:X8})");
        }

        FileStream? stream = null;
        try
        {
            var facts = WindowsNative.Facts(markerHandle) ?? throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker cannot be read");
            if (facts.IsReparsePoint)
            {
                throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root is a link");
            }

            stream = new FileStream(markerHandle, FileAccess.ReadWrite, bufferSize: 1, isAsync: false);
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

            return new WindowsScratchRootClaim(root, fullRoot, rootHandle, stream, engineId, rootKey, facts.Key);
        }
        catch
        {
            if (stream is not null)
            {
                stream.Dispose();
            }
            else
            {
                markerHandle.Dispose();
            }

            throw;
        }
    }

    private WindowsFileFacts? ProbeMarker()
    {
        var status = WindowsNative.OpenRelative(rootHandle, MarkerName, ProbeAccess, WindowsNative.ShareAll, WindowsNative.DispositionOpen, MarkerOptions, null, out var probe);
        using (probe)
        {
            return status >= 0 ? WindowsNative.Facts(probe) : null;
        }
    }
}
