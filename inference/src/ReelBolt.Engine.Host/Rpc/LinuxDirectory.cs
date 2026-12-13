using System.Runtime.InteropServices;
using System.Text;

namespace ReelBolt.Engine.Host.Rpc;

internal static partial class LinuxDirectory
{
    public const int ENOENT = 2;
    public const int EEXIST = 17;
    public const int ELOOP = 40;
    public const int EISDIR = 21;
    public const int EWOULDBLOCK = 11;

    private const int ReadOnly = 0;
    private const int ReadWrite = 2;
    private const int Create = 0x40;
    private const int Exclusive = 0x80;
    private const int CloseOnExec = 0x80000;
    private const int RemoveDirectory = 0x200;
    private const int EmptyPath = 0x1000;
    private const int NoFollowLink = 0x100;
    private const uint BasicStats = 0x7ff;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private const int LockRelease = 8;
    private const int DirentNameOffset = 19;

    private static readonly bool ArmFlags = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm or Architecture.Armv6;

    private static int DirectoryFlag => ArmFlags ? 0x4000 : 0x10000;

    private static int NoFollow => ArmFlags ? 0x8000 : 0x20000;

    public readonly record struct Identity(ulong Device, ulong Inode, uint Owner, ushort Mode, uint Links);

    public static int OpenDirectory(string path, out int errno)
    {
        var fd = Open(path, ReadOnly | DirectoryFlag | NoFollow | CloseOnExec, 0);
        errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
        return fd;
    }

    public static int OpenDirectoryAt(int parent, string name, out int errno)
    {
        var fd = OpenAt(parent, name, ReadOnly | DirectoryFlag | NoFollow | CloseOnExec, 0);
        errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
        return fd;
    }

    public static int OpenFileAt(int parent, string name, bool create, out int errno)
    {
        var flags = ReadWrite | NoFollow | CloseOnExec | (create ? Create | Exclusive : 0);
        var fd = OpenAt(parent, name, flags, 0x180);
        errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
        return fd;
    }

    public static bool MakeDirectoryAt(int parent, string name, out int errno)
    {
        var rc = MkDirAt(parent, name, 0x1C0);
        errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
        return rc == 0;
    }

    public static bool TryLock(int fd, out int errno)
    {
        var rc = Flock(fd, LockExclusive | LockNonBlocking);
        errno = rc < 0 ? Marshal.GetLastPInvokeError() : 0;
        return rc == 0;
    }

    public static void Unlock(int fd) => _ = Flock(fd, LockRelease);

    public static void Close(int fd) => CloseFd(fd);

    public static Identity? Stat(int fd) => Statx(fd, string.Empty, EmptyPath, out var identity) ? identity : null;

    public static Identity? StatNoFollow(string path) => Statx(-100, path, NoFollowLink, out var identity) ? identity : null;

    public static Identity? StatAtNoFollow(int parent, string name) => Statx(parent, name, NoFollowLink, out var identity) ? identity : null;

    public static List<string> Entries(int directoryFd)
    {
        var duplicate = Dup(directoryFd);
        if (duplicate < 0)
        {
            throw new IOException("could not duplicate the directory handle");
        }

        var stream = FdOpenDir(duplicate);
        if (stream == IntPtr.Zero)
        {
            CloseFd(duplicate);
            throw new IOException("could not list the directory");
        }

        try
        {
            var names = new List<string>();
            while (ReadDir(stream) is var entry && entry != IntPtr.Zero)
            {
                var length = 0;
                while (Marshal.ReadByte(entry, DirentNameOffset + length) != 0)
                {
                    length++;
                }

                var bytes = new byte[length];
                Marshal.Copy(entry + DirentNameOffset, bytes, 0, length);
                var name = Encoding.UTF8.GetString(bytes);
                if (name is not "." and not "..")
                {
                    names.Add(name);
                }
            }

            return names;
        }
        finally
        {
            CloseDir(stream);
        }
    }

    public static void ClearContents(int directoryFd)
    {
        foreach (var name in Entries(directoryFd))
        {
            if (UnlinkAt(directoryFd, name, 0) == 0)
            {
                continue;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno == ENOENT)
            {
                continue;
            }

            if (errno != EISDIR)
            {
                throw new IOException($"could not remove '{name}' (error {errno})");
            }

            var child = OpenDirectoryAt(directoryFd, name, out var openError);
            if (child < 0)
            {
                throw new IOException($"could not open '{name}' (error {openError})");
            }

            try
            {
                ClearContents(child);
            }
            finally
            {
                CloseFd(child);
            }

            if (UnlinkAt(directoryFd, name, RemoveDirectory) != 0)
            {
                throw new IOException($"could not remove directory '{name}' (error {Marshal.GetLastPInvokeError()})");
            }
        }
    }

    public static bool Remove(int parent, string name) => UnlinkAt(parent, name, 0) == 0;

    private static bool Statx(int directory, string path, int flags, out Identity identity)
    {
        var buffer = new byte[256];
        if (StatxCall(directory, path, flags, BasicStats, buffer) != 0)
        {
            identity = default;
            return false;
        }

        var device = ((ulong)BitConverter.ToUInt32(buffer, 136) << 32) | BitConverter.ToUInt32(buffer, 140);
        identity = new Identity(device, BitConverter.ToUInt64(buffer, 32), BitConverter.ToUInt32(buffer, 20), BitConverter.ToUInt16(buffer, 28), BitConverter.ToUInt32(buffer, 16));
        return true;
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAt(int directory, string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "mkdirat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MkDirAt(int directory, string path, uint mode);

    [LibraryImport("libc", EntryPoint = "unlinkat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnlinkAt(int directory, string path, int flags);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int CloseFd(int fd);

    [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static partial int Dup(int fd);

    [LibraryImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    private static partial IntPtr FdOpenDir(int fd);

    [LibraryImport("libc", EntryPoint = "readdir")]
    private static partial IntPtr ReadDir(IntPtr stream);

    [LibraryImport("libc", EntryPoint = "closedir")]
    private static partial int CloseDir(IntPtr stream);

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatxCall(int directory, string path, int flags, uint mask, [Out] byte[] buffer);
}
