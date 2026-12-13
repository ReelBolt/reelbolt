using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Rpc;

internal static partial class HostPathRules
{
    private const int LinuxNoFollow = 0x100;
    private const uint LinuxUidMask = 0x8;
    private const int LinuxUidOffset = 20;
    private const int DarwinUidOffset = 16;
    private const int StatBufferBytes = 512;

    public static string ScratchRoot(string field, string path)
    {
        var full = Absolute(field, path);
        if (full.Split('/', '\\').Any(part => part is ".." or "."))
        {
            throw Refuse(field, "must not contain . or .. components");
        }

        var trimmed = full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        if (trimmed.Length == 0 || Path.GetPathRoot(trimmed) == trimmed)
        {
            throw Refuse(field, "must not be the filesystem root");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            var normalizedHome = Comparable(field, home).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparableRoot = Comparable(field, trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (WindowsPaths.IsSame(comparableRoot, normalizedHome, WindowsPaths.HostComparison)
                || WindowsPaths.IsUnder(comparableRoot, normalizedHome, WindowsPaths.HostComparison))
            {
                throw Refuse(field, "must not be a home folder or a folder that contains one");
            }
        }

        var directory = new DirectoryInfo(trimmed);
        if (!directory.Exists)
        {
            if (File.Exists(trimmed))
            {
                throw Refuse(field, "must be a directory");
            }

            return trimmed;
        }

        if (directory.LinkTarget is not null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw Refuse(field, "must not be a symbolic link");
        }

        if (OperatingSystem.IsWindows())
        {
            RequireWindowsPrivateDirectory(field, trimmed);
        }
        else
        {
            if (OwnerOf(trimmed) is not { } owner || owner != Geteuid())
            {
                throw Refuse(field, "must be owned by the user running the engine");
            }

            if ((File.GetUnixFileMode(trimmed) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw Refuse(field, "must not be writable by group or others");
            }
        }

        return trimmed;
    }

    public static string OutputRoot(string field, string path)
    {
        var full = Absolute(field, path);
        if (full.Split('/', '\\').Any(part => part is ".." or "."))
        {
            throw Refuse(field, "must not contain . or .. components");
        }

        var trimmed = full.Length > 1 ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        if (Path.GetPathRoot(trimmed) == trimmed)
        {
            throw Refuse(field, "must not be the filesystem root");
        }

        var directory = new DirectoryInfo(trimmed);
        if (!directory.Exists)
        {
            throw Refuse(field, "must be an existing directory");
        }

        if (directory.LinkTarget is not null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw Refuse(field, "must not be a symbolic link");
        }

        if (OperatingSystem.IsWindows())
        {
            RequireWindowsPrivateDirectory(field, trimmed);
        }
        else
        {
            if (OwnerOf(trimmed) is not { } owner || owner != Geteuid())
            {
                throw Refuse(field, "must be owned by the user running the engine");
            }

            if ((File.GetUnixFileMode(trimmed) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw Refuse(field, "must not be writable by group or others");
            }
        }

        AncestorTrust.Check(trimmed);
        return trimmed;
    }

    public static string Executable(string field, string path)
    {
        var full = Absolute(field, path);
        if (!IsRegularFile(full))
        {
            throw Refuse(field, "must be a regular file");
        }

        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(full) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
        {
            throw Refuse(field, "must be executable");
        }

        if (OperatingSystem.IsWindows() && !string.Equals(Path.GetExtension(full), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw Refuse(field, "must be an .exe program");
        }

        RequireTrusted(field, full);
        if (Path.GetDirectoryName(full) is { } parent)
        {
            RequireTrusted(field, parent, "the folder it is in ");
        }

        return full;
    }

    public static string ExistingFile(string field, string path)
    {
        var full = Absolute(field, path);
        if (!IsRegularFile(full))
        {
            throw Refuse(field, "must be an existing regular file");
        }

        RequireTrusted(field, full);
        return full;
    }

    public static string ExistingDirectory(string field, string path)
    {
        var full = Absolute(field, path);
        if (!Directory.Exists(full))
        {
            throw Refuse(field, "must be an existing directory");
        }

        RequireTrusted(field, full);
        return full;
    }

    public static string MediaInput(string field, string path)
    {
        var full = Absolute(field, path);
        using var stream = RegularFile.OpenRead(full);
        if (stream is null)
        {
            throw Refuse(field, "must be an absolute path to a regular file, not a link, device, pipe or socket");
        }

        return full;
    }

    internal static void RequireTrusted(string field, string path, string what = "")
    {
        if (OperatingSystem.IsWindows())
        {
            RequireWindowsTrusted(field, path, what);
            return;
        }

        if (OwnerOf(path) is not { } owner || (owner != 0 && owner != Geteuid()))
        {
            throw Refuse(field, $"{what}must be owned by root or the user running the engine");
        }

        var mode = File.GetUnixFileMode(path);
        var writable = (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
        var sticky = Directory.Exists(path) && (mode & UnixFileMode.StickyBit) != 0;
        if (writable && !sticky)
        {
            throw Refuse(field, $"{what}must not be writable by group or others");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static AclSnapshot WindowsSnapshot(string field, string path, string what, out bool directory)
    {
        using var handle = WindowsNative.OpenByPath(Path.GetFullPath(path), WindowsNative.ReadAttributes | WindowsNative.ReadControl);
        var facts = handle.IsInvalid ? null : WindowsNative.Facts(handle);
        var snapshot = facts is null ? null : WindowsNative.Snapshot(handle);
        if (facts is null || snapshot is null)
        {
            throw Refuse(field, $"{what}must have an owner and access list the engine can read");
        }

        if (facts.Value.IsReparsePoint)
        {
            throw Refuse(field, $"{what}must not be a symbolic link or junction");
        }

        directory = facts.Value.IsDirectory;
        return snapshot;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RequireWindowsPrivateDirectory(string field, string path)
    {
        var snapshot = WindowsSnapshot(field, path, string.Empty, out _);
        var principals = WindowsNative.CurrentPrincipals();
        var details = WindowsAclRules.Describe(snapshot, principals);
        if (!WindowsAclRules.IsUser(snapshot.OwnerSid, principals))
        {
            throw Refuse(field, $"must be owned by the user running the engine ({details})");
        }

        if (WindowsAclRules.PrivateRefusal(snapshot, principals) is { } why)
        {
            throw Refuse(field, $"must be private to the user running the engine ({why}; {details})");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RequireWindowsTrusted(string field, string path, string what)
    {
        var snapshot = WindowsSnapshot(field, path, what, out var directory);
        if (WindowsAclRules.TrustedObjectRefusal(snapshot, WindowsNative.CurrentPrincipals(), directory) is { } reason)
        {
            throw Refuse(field, $"{what}{reason}");
        }
    }

    private static string Absolute(string field, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || !Path.IsPathRooted(path))
        {
            throw Refuse(field, "must be an absolute path");
        }

        if (WindowsPaths.HostRefusal(path) is { } refusal)
        {
            throw Refuse(field, $"must be a local drive path without devices, streams or reserved names ({refusal})");
        }

        return OperatingSystem.IsWindows() ? WindowsPaths.StripExtendedPrefix(path) : path;
    }

    private static string Comparable(string field, string path) =>
        !OperatingSystem.IsWindows() ? path : ResolvedPath.TryOf(path) ?? throw Refuse(field, "could not be resolved to its real path");

    private static bool IsRegularFile(string path)
    {
        using var stream = RegularFile.OpenRead(path);
        return stream is not null;
    }

    private static RpcException Refuse(string field, string reason) =>
        new(RpcErrorCodes.InvalidParams, $"params.{field} {reason}", EngineErrorNames.InvalidParams, new JsonObject { ["field"] = field, ["reason"] = reason });

    internal static uint? OwnerOf(string path)
    {
        try
        {
            var buffer = new byte[StatBufferBytes];
            if (OperatingSystem.IsLinux())
            {
                return Statx(-100, path, LinuxNoFollow, LinuxUidMask, buffer) == 0 ? BitConverter.ToUInt32(buffer, LinuxUidOffset) : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                return Lstat(path, buffer) == 0 ? BitConverter.ToUInt32(buffer, DarwinUidOffset) : null;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        return null;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directoryFd, string path, int flags, uint mask, [Out] byte[] buffer);

    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Lstat(string path, [Out] byte[] buffer);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GeteuidNative();

    internal static readonly AsyncLocal<uint?> UserOverride = new();

    internal static readonly AsyncLocal<string?> WindowsUserOverride = new();

    internal static uint Geteuid() => UserOverride.Value ?? GeteuidNative();
}
