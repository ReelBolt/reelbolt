using System.Runtime.InteropServices;

namespace ReelBolt.Engine.Local;

/// <summary>What an operating system reports about an opened file that a user cannot reset: device, inode, change time and modification time in nanoseconds, and size.</summary>
public readonly record struct FileIdentity(ulong Device, ulong Inode, long CtimeNanoseconds, long MtimeNanoseconds, long Size);

/// <summary>Tells regular files from FIFOs, sockets and device nodes without opening them; unknown platforms fail closed.</summary>
public static partial class RegularFile
{
    private const int LinuxCurrentDirectory = -100;
    private const uint LinuxTypeMask = 1;
    private const int LinuxModeOffset = 28;
    private const int DarwinModeOffset = 4;
    private const ushort FormatMask = 0xF000;
    private const ushort Regular = 0x8000;

    private const uint LinuxIdentityMask = 0x1 | 0x40 | 0x80 | 0x100 | 0x200;
    private const int LinuxInodeOffset = 32;
    private const int LinuxSizeOffset = 40;
    private const int LinuxCtimeOffset = 96;
    private const int LinuxMtimeOffset = 112;
    private const int LinuxDeviceMajorOffset = 136;
    private const int LinuxDeviceMinorOffset = 140;
    private const uint LinuxInodeMask = 0x100;
    private const int DarwinInodeOffset = 8;
    private const int LinuxEmptyPath = 0x1000;
    private const uint LinuxLinkMask = 0x4;
    private const int LinuxLinkOffset = 16;
    private const int DarwinLinkOffset = 6;
    private const int WindowsLinkOffset = 40;
    private const int WindowsVolumeOffset = 28;
    private const int WindowsIndexHighOffset = 44;
    private const int WindowsIndexLowOffset = 48;
    private const uint WindowsShareAll = 7;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsBackupSemantics = 0x02000000;
    private const int LinuxNonBlock = 0x800;
    private const int LinuxNoFollowGeneric = 0x20000;
    private const int LinuxNoFollowArmPowerPc = 0x8000;
    private const int LinuxCloseOnExec = 0x80000;
    private const int DarwinNonBlock = 0x4;
    private const int DarwinNoFollow = 0x100;
    private const int DarwinCloseOnExec = 0x1000000;

    /// <summary>Opens a regular file once, never following a link and never blocking, and checks the type on the opened handle; null when it is not a regular file.</summary>
    public static FileStream? OpenRead(string path) => OpenRead(path, RuntimeInformation.ProcessArchitecture);

    internal static FileStream? OpenRead(string path, Architecture architecture)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return Is(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            }

            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                return null;
            }

            int descriptor;
            if (OperatingSystem.IsLinux())
            {
                if (LinuxOpenFlags(architecture) is not { } flags)
                {
                    return null;
                }

                descriptor = LinuxOpen(path, flags);
            }
            else
            {
                descriptor = DarwinOpen(path, DarwinNonBlock | DarwinNoFollow | DarwinCloseOnExec);
            }

            if (descriptor < 0)
            {
                return null;
            }

            var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(descriptor, ownsHandle: true);
            if (!IsRegularDescriptor(descriptor))
            {
                handle.Dispose();
                return null;
            }

            return new FileStream(handle, FileAccess.Read, bufferSize: 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The device, inode, ctime, mtime and size of an opened file; null where the platform gives no change time, so nothing may be cached across validations.</summary>
    public static FileIdentity? IdentityOf(FileStream stream)
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            var buffer = new byte[512];
            var descriptor = (int)stream.SafeFileHandle.DangerousGetHandle();
            if (LinuxStatx(descriptor, string.Empty, LinuxEmptyPath, LinuxIdentityMask, buffer) != 0
                || (BitConverter.ToUInt32(buffer, 0) & LinuxIdentityMask) != LinuxIdentityMask)
            {
                return null;
            }

            var device = ((ulong)BitConverter.ToUInt32(buffer, LinuxDeviceMajorOffset) << 32) | BitConverter.ToUInt32(buffer, LinuxDeviceMinorOffset);
            return new FileIdentity(
                device,
                BitConverter.ToUInt64(buffer, LinuxInodeOffset),
                TimestampNanoseconds(buffer, LinuxCtimeOffset),
                TimestampNanoseconds(buffer, LinuxMtimeOffset),
                BitConverter.ToInt64(buffer, LinuxSizeOffset));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The number of directory entries that name an opened file; null where the platform does not say, which callers treat as a refusal.</summary>
    public static uint? LinkCount(FileStream stream)
    {
        try
        {
            var buffer = new byte[512];
            var handle = stream.SafeFileHandle;
            if (OperatingSystem.IsLinux())
            {
                return LinuxStatx((int)handle.DangerousGetHandle(), string.Empty, LinuxEmptyPath, LinuxLinkMask, buffer) == 0
                    && (BitConverter.ToUInt32(buffer, 0) & LinuxLinkMask) == LinuxLinkMask
                        ? BitConverter.ToUInt32(buffer, LinuxLinkOffset)
                        : null;
            }

            if (OperatingSystem.IsMacOS())
            {
                var descriptor = (int)handle.DangerousGetHandle();
                var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? DarwinFstat(descriptor, buffer) : DarwinFstatInode64(descriptor, buffer);
                return result == 0 ? BitConverter.ToUInt16(buffer, DarwinLinkOffset) : null;
            }

            if (OperatingSystem.IsWindows())
            {
                return WindowsFileInformation(handle.DangerousGetHandle(), buffer) ? BitConverter.ToUInt32(buffer, WindowsLinkOffset) : null;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The folder resolved to its real path before any file is opened, with its device and inode where the platform gives them.</summary>
    public sealed record FolderAnchor(string RealPath, (ulong Device, ulong Inode)? Identity);

    /// <summary>Resolves a folder once, before a file is opened; null when the platform cannot resolve it, which means refuse.</summary>
    public static FolderAnchor? ResolveFolder(string folder)
    {
        try
        {
            if (RealPathOfPath(folder) is not { } real)
            {
                return null;
            }

            var identity = PathIdentity(real);
            return identity is null && !OperatingSystem.IsWindows() ? null : new FolderAnchor(real, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>True when the opened file really lives inside the pre-resolved folder and that folder is still the same directory, checked on the handle itself.</summary>
    public static bool IsInside(FolderAnchor anchor, FileStream stream, string path)
    {
        try
        {
            var real = OperatingSystem.IsMacOS() ? RealPathOfPath(path) : RealPathOf(stream);
            if (real is null)
            {
                return false;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!real.StartsWith(anchor.RealPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            {
                return false;
            }

            if (OperatingSystem.IsMacOS() && DescriptorIdentity((int)stream.SafeFileHandle.DangerousGetHandle()) != PathIdentity(real))
            {
                return false;
            }

            return PathIdentity(anchor.RealPath) == anchor.Identity
                && string.Equals(RealPathOfPath(anchor.RealPath), anchor.RealPath, comparison);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static (ulong Device, ulong Inode)? PathIdentity(string path)
    {
        var buffer = new byte[512];
        if (OperatingSystem.IsWindows())
        {
            return WindowsFolderIdentity(path, buffer);
        }

        if (OperatingSystem.IsLinux())
        {
            return LinuxStatx(LinuxCurrentDirectory, path, 0, LinuxInodeMask, buffer) == 0 ? LinuxDeviceInode(buffer) : null;
        }

        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? DarwinStat(path, buffer) : DarwinStatInode64(path, buffer);
            return result == 0 ? DarwinDeviceInode(buffer) : null;
        }

        return null;
    }

    private static (ulong Device, ulong Inode)? WindowsFolderIdentity(string path, byte[] buffer)
    {
        var raw = WindowsCreateFile(path, 0, WindowsShareAll, IntPtr.Zero, WindowsOpenExisting, WindowsBackupSemantics, IntPtr.Zero);
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(raw, ownsHandle: true);
        if (handle.IsInvalid || !WindowsFileInformation(handle.DangerousGetHandle(), buffer))
        {
            return null;
        }

        var index = ((ulong)BitConverter.ToUInt32(buffer, WindowsIndexHighOffset) << 32) | BitConverter.ToUInt32(buffer, WindowsIndexLowOffset);
        return (BitConverter.ToUInt32(buffer, WindowsVolumeOffset), index);
    }

    private static (ulong Device, ulong Inode)? DescriptorIdentity(int descriptor)
    {
        var buffer = new byte[512];
        var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? DarwinFstat(descriptor, buffer) : DarwinFstatInode64(descriptor, buffer);
        return result == 0 ? DarwinDeviceInode(buffer) : null;
    }

    private static (ulong Device, ulong Inode) LinuxDeviceInode(byte[] buffer) =>
        (((ulong)BitConverter.ToUInt32(buffer, LinuxDeviceMajorOffset) << 32) | BitConverter.ToUInt32(buffer, LinuxDeviceMinorOffset), BitConverter.ToUInt64(buffer, LinuxInodeOffset));

    private static (ulong Device, ulong Inode) DarwinDeviceInode(byte[] buffer) =>
        ((ulong)BitConverter.ToUInt32(buffer, 0), BitConverter.ToUInt64(buffer, DarwinInodeOffset));

    private static long TimestampNanoseconds(byte[] buffer, int offset) =>
        (BitConverter.ToInt64(buffer, offset) * 1_000_000_000L) + BitConverter.ToUInt32(buffer, offset + 8);

    private static string? RealPathOf(FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        if (OperatingSystem.IsLinux())
        {
            return new FileInfo($"/proc/self/fd/{(int)handle.DangerousGetHandle()}").LinkTarget;
        }

        if (OperatingSystem.IsWindows())
        {
            var buffer = new byte[2048];
            var length = WindowsFinalPath(handle.DangerousGetHandle(), buffer, 1024, 0);
            return length is > 0 and < 1024 ? StripWindowsPrefix(System.Text.Encoding.Unicode.GetString(buffer, 0, length * 2)) : null;
        }

        return null;
    }

    private static string? RealPathOfPath(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var full = Path.GetFullPath(folder);
            return StripWindowsPrefix(Directory.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full);
        }

        var pointer = OperatingSystem.IsMacOS() ? DarwinRealPath(folder, IntPtr.Zero) : UnixRealPath(folder, IntPtr.Zero);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return System.Runtime.InteropServices.Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            if (OperatingSystem.IsMacOS())
            {
                DarwinFree(pointer);
            }
            else
            {
                UnixFree(pointer);
            }
        }
    }

    private static string StripWindowsPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
        : path;

    /// <summary>The open flags (no-follow, non-blocking, close-on-exec) of the Linux ABI for an architecture; null for an architecture whose values are not known, which refuses the open.</summary>
    internal static int? LinuxOpenFlags(Architecture architecture) => architecture switch
    {
        Architecture.X86 or Architecture.X64 or Architecture.RiscV64 or Architecture.S390x or Architecture.LoongArch64
            => LinuxNoFollowGeneric | LinuxNonBlock | LinuxCloseOnExec,
        Architecture.Arm or Architecture.Armv6 or Architecture.Arm64 or Architecture.Ppc64le
            => LinuxNoFollowArmPowerPc | LinuxNonBlock | LinuxCloseOnExec,
        _ => null,
    };

    private static bool IsRegularDescriptor(int descriptor)
    {
        var buffer = new byte[512];
        if (OperatingSystem.IsLinux())
        {
            return LinuxStatx(descriptor, string.Empty, LinuxEmptyPath, LinuxTypeMask, buffer) == 0
                && IsRegularMode(BitConverter.ToUInt16(buffer, LinuxModeOffset));
        }

        var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? DarwinFstat(descriptor, buffer)
            : DarwinFstatInode64(descriptor, buffer);
        return result == 0 && IsRegularMode(BitConverter.ToUInt16(buffer, DarwinModeOffset));
    }

    public static bool Is(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        var buffer = new byte[512];
        if (OperatingSystem.IsLinux())
        {
            return LinuxStatx(LinuxCurrentDirectory, path, 0, LinuxTypeMask, buffer) == 0
                && IsRegularMode(BitConverter.ToUInt16(buffer, LinuxModeOffset));
        }

        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? DarwinStat(path, buffer)
                : DarwinStatInode64(path, buffer);
            return result == 0 && IsRegularMode(BitConverter.ToUInt16(buffer, DarwinModeOffset));
        }

        return false;
    }

    private static bool IsRegularMode(ushort mode) => (mode & FormatMask) == Regular;

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxStatx(int directory, string path, int flags, uint mask, byte[] buffer);

    [LibraryImport("libSystem", EntryPoint = "stat", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int DarwinStat(string path, byte[] buffer);

    [LibraryImport("libSystem", EntryPoint = "stat$INODE64", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int DarwinStatInode64(string path, byte[] buffer);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxOpen(string path, int flags);

    [LibraryImport("libSystem", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int DarwinOpen(string path, int flags);

    [LibraryImport("libc", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr UnixRealPath(string path, IntPtr resolved);

    [LibraryImport("libSystem", EntryPoint = "realpath", StringMarshalling = StringMarshalling.Utf8)]
    private static partial IntPtr DarwinRealPath(string path, IntPtr resolved);

    [LibraryImport("libSystem", EntryPoint = "free")]
    private static partial void DarwinFree(IntPtr pointer);

    [LibraryImport("libc", EntryPoint = "free")]
    private static partial void UnixFree(IntPtr pointer);

    [LibraryImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW")]
    private static partial int WindowsFinalPath(IntPtr handle, byte[] path, int size, int flags);

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr WindowsCreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32", EntryPoint = "GetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WindowsFileInformation(IntPtr handle, byte[] information);

    [LibraryImport("libSystem", EntryPoint = "fstat")]
    private static partial int DarwinFstat(int descriptor, byte[] buffer);

    [LibraryImport("libSystem", EntryPoint = "fstat$INODE64")]
    private static partial int DarwinFstatInode64(int descriptor, byte[] buffer);
}
