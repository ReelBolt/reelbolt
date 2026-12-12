using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ReelBolt.Engine.Local;

public static partial class RegularFile
{
    private const uint WindowsGenericRead = 0x80000000;
    private const uint WindowsShareRead = 1;
    private const uint WindowsShareAll = 7;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsBackupSemantics = 0x02000000;
    private const uint WindowsOpenReparsePoint = 0x00200000;
    private const uint WindowsDirectoryAttribute = 0x10;
    private const uint WindowsDeviceAttribute = 0x40;
    private const uint WindowsReparseAttribute = 0x400;
    private const uint WindowsDiskFileType = 1;
    private const int WindowsFileNotFound = 2;
    private const int WindowsPathNotFound = 3;
    private const int WindowsBasicInformationClass = 0;
    private const int WindowsBasicInformationBytes = 40;
    private const int WindowsInformationBytes = 64;
    private const int WindowsLastWriteOffset = 20;
    private const int WindowsSizeHighOffset = 32;
    private const int WindowsSizeLowOffset = 36;
    private const int WindowsChangeTimeOffset = 24;
    private const int WindowsFinalPathLimit = 32768;

    /// <summary>True for a plain file on a local disk: not a directory, not a reparse point such as a symbolic link or junction, not a device and not a pipe.</summary>
    internal static bool IsPlainDiskFile(uint attributes, uint fileType) =>
        fileType == WindowsDiskFileType
        && (attributes & (WindowsDirectoryAttribute | WindowsDeviceAttribute | WindowsReparseAttribute)) == 0;

    /// <summary>Builds the identity of an opened Windows file from its by-handle information and its basic information.</summary>
    internal static FileIdentity WindowsIdentityFrom(byte[] information, byte[] basic)
    {
        var index = ((ulong)BitConverter.ToUInt32(information, WindowsIndexHighOffset) << 32) | BitConverter.ToUInt32(information, WindowsIndexLowOffset);
        var size = ((long)BitConverter.ToUInt32(information, WindowsSizeHighOffset) << 32) | BitConverter.ToUInt32(information, WindowsSizeLowOffset);
        return new FileIdentity(
            BitConverter.ToUInt32(information, WindowsVolumeOffset),
            index,
            WindowsPaths.FileTimeToUnixNanoseconds(BitConverter.ToInt64(basic, WindowsChangeTimeOffset)),
            WindowsPaths.FileTimeToUnixNanoseconds(BitConverter.ToInt64(information, WindowsLastWriteOffset)),
            size);
    }

    private sealed record WindowsOpened(SafeFileHandle Handle, byte[] Information);

    private static FileStream? WindowsOpenRead(string path)
    {
        if (WindowsOpenFile(path, WindowsGenericRead, WindowsShareRead) is not { } opened)
        {
            return null;
        }

        try
        {
            return new FileStream(opened.Handle, FileAccess.Read, bufferSize: 1);
        }
        catch
        {
            opened.Handle.Dispose();
            throw;
        }
    }

    private static bool WindowsIsPlainDiskFile(string path)
    {
        if (WindowsOpenFile(path, 0, WindowsShareAll, followLinks: true) is not { } opened)
        {
            return false;
        }

        opened.Handle.Dispose();
        return true;
    }

    private static WindowsOpened? WindowsOpenFile(string path, uint access, uint share, bool followLinks = false)
    {
        var absolute = WindowsAbsolute(path);
        if (WindowsPaths.Refusal(absolute) is not null)
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(WindowsPaths.StripExtendedPrefix(absolute));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }

        var handle = WindowsCreateFile(WindowsPaths.ToExtendedForm(full), access, share, IntPtr.Zero, WindowsOpenExisting, followLinks ? 0 : WindowsOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        var information = new byte[WindowsInformationBytes];
        if (!WindowsFileInformation(handle, information)
            || !IsPlainDiskFile(BitConverter.ToUInt32(information, 0), WindowsGetFileType(handle))
            || WindowsFinalPath(handle) is not { } final
            || WindowsPaths.Classify(final) != WindowsPathKind.DriveAbsolute)
        {
            handle.Dispose();
            return null;
        }

        return new WindowsOpened(handle, information);
    }

    private static string WindowsAbsolute(string path) =>
        WindowsPaths.Classify(path) == WindowsPathKind.Relative ? Path.Combine(Directory.GetCurrentDirectory(), path) : path;

    private static FileIdentity? WindowsIdentityOf(FileStream stream)
    {
        try
        {
            var handle = stream.SafeFileHandle;
            var information = new byte[WindowsInformationBytes];
            var basic = new byte[WindowsBasicInformationBytes];
            return WindowsFileInformation(handle, information) && WindowsFileInformationEx(handle, WindowsBasicInformationClass, basic, WindowsBasicInformationBytes)
                ? WindowsIdentityFrom(information, basic)
                : null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static (ulong Device, ulong Inode)? WindowsFolderIdentity(string path)
    {
        using var handle = WindowsCreateFile(WindowsPaths.ToExtendedForm(path), 0, WindowsShareAll, IntPtr.Zero, WindowsOpenExisting, WindowsBackupSemantics, IntPtr.Zero);
        var information = new byte[WindowsInformationBytes];
        if (handle.IsInvalid || !WindowsFileInformation(handle, information))
        {
            return null;
        }

        var index = ((ulong)BitConverter.ToUInt32(information, WindowsIndexHighOffset) << 32) | BitConverter.ToUInt32(information, WindowsIndexLowOffset);
        return (BitConverter.ToUInt32(information, WindowsVolumeOffset), index);
    }

    private static string? WindowsFinalPath(SafeFileHandle handle)
    {
        var buffer = new byte[1024];
        while (true)
        {
            var length = (int)WindowsFinalPathName(handle, buffer, (uint)(buffer.Length / 2), 0);
            if (length == 0 || length > WindowsFinalPathLimit)
            {
                return null;
            }

            if (length < buffer.Length / 2)
            {
                return WindowsPaths.StripExtendedPrefix(System.Text.Encoding.Unicode.GetString(buffer, 0, length * 2));
            }

            buffer = new byte[(length + 1) * 2];
        }
    }

    /// <summary>The path a Windows path really is: every link, junction, short name and case difference resolved on the deepest part that exists, the rest appended unchanged; null when it cannot be resolved.</summary>
    internal static string? WindowsResolvedPath(string path, bool mustExist = false)
    {
        var absolute = WindowsAbsolute(path);
        if (WindowsPaths.Refusal(absolute) is not null)
        {
            return null;
        }

        string current;
        try
        {
            current = Path.GetFullPath(WindowsPaths.StripExtendedPrefix(absolute));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }

        var tail = new Stack<string>();
        while (true)
        {
            using var handle = WindowsCreateFile(WindowsPaths.ToExtendedForm(current), 0, WindowsShareAll, IntPtr.Zero, WindowsOpenExisting, WindowsBackupSemantics, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                return WindowsFinalPath(handle) is { } final ? tail.Aggregate(final, Path.Combine) : null;
            }

            var error = Marshal.GetLastPInvokeError();
            if (mustExist || error is not (WindowsFileNotFound or WindowsPathNotFound) || WindowsIsReparsePoint(current)
                || Path.GetDirectoryName(current) is not { } parent)
            {
                return null;
            }

            tail.Push(Path.GetFileName(current));
            current = parent;
        }
    }

    private static bool WindowsIsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>The real path of an opened file, read from its handle; null where the platform gives none.</summary>
    public static string? PathOf(FileStream stream) => OperatingSystem.IsWindows() ? WindowsFinalPath(stream.SafeFileHandle) : RealPathOf(stream);

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle WindowsCreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32", EntryPoint = "GetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WindowsFileInformation(SafeFileHandle handle, [Out] byte[] information);

    [LibraryImport("kernel32", EntryPoint = "GetFileInformationByHandleEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WindowsFileInformationEx(SafeFileHandle handle, int informationClass, [Out] byte[] information, uint size);

    [LibraryImport("kernel32", EntryPoint = "GetFileType")]
    private static partial uint WindowsGetFileType(SafeFileHandle handle);

    [LibraryImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW")]
    private static partial uint WindowsFinalPathName(SafeFileHandle handle, [Out] byte[] path, uint size, uint flags);
}
