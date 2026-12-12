using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Rpc;

internal readonly record struct WindowsFileKey(uint Volume, ulong Index);

internal readonly record struct WindowsFileFacts(uint Attributes, WindowsFileKey Key)
{
    private const uint DirectoryAttribute = 0x10;
    private const uint ReparseAttribute = 0x400;

    public bool IsReparsePoint => (Attributes & ReparseAttribute) != 0;

    public bool IsDirectory => (Attributes & DirectoryAttribute) != 0;
}

[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsNative
{
    public const uint ReadData = 0x1;
    public const uint WriteData = 0x2;
    public const uint ListDirectory = 0x1;
    public const uint AddFile = 0x2;
    public const uint AddSubdirectory = 0x4;
    public const uint Traverse = 0x20;
    public const uint DeleteChild = 0x40;
    public const uint ReadAttributes = 0x80;
    public const uint WriteAttributes = 0x100;
    public const uint DeleteAccess = 0x10000;
    public const uint ReadControl = 0x20000;
    public const uint Synchronize = 0x100000;
    public const uint ShareRead = 1;
    public const uint ShareWrite = 2;
    public const uint ShareDelete = 4;
    public const uint ShareAll = 7;
    public const uint DispositionOpen = 1;
    public const uint DispositionCreate = 2;
    public const uint DirectoryFile = 0x1;
    public const uint SynchronousIo = 0x20;
    public const uint NonDirectoryFile = 0x40;
    public const uint OpenReparsePoint = 0x00200000;
    public const int StatusNameNotFound = unchecked((int)0xC0000034);
    public const int StatusPathNotFound = unchecked((int)0xC000003A);
    public const int StatusNameCollision = unchecked((int)0xC0000035);
    public const int StatusNotADirectory = unchecked((int)0xC0000103);
    public const int StatusFileIsADirectory = unchecked((int)0xC00000BA);
    public const int StatusSharingViolation = unchecked((int)0xC0000043);
    public const int StatusNoMoreFiles = unchecked((int)0x80000006);
    public const int StatusNoSuchFile = unchecked((int)0xC000000F);
    public const uint DriveRemote = 4;

    private const uint CaseInsensitive = 0x40;
    private const uint NormalAttributes = 0x80;
    private const uint DispositionClassic = 13;
    private const uint DispositionEx = 64;
    private const uint DispositionExDeleteForcePosixIgnoreReadOnly = 0x13;
    private const uint FileNamesClass = 12;
    private const int DirectoryBufferBytes = 64 * 1024;
    private const int InformationBytes = 52;
    private const int VolumeOffset = 28;
    private const int IndexHighOffset = 44;
    private const int IndexLowOffset = 48;
    private const uint FileObject = 1;
    private const uint OwnerAndDacl = 1 | 4;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenExisting = 3;
    private const int MaximumDepth = 64;

    public static WindowsPrincipals CurrentPrincipals()
    {
        if (HostPathRules.WindowsUserOverride.Value is { } overridden)
        {
            return new WindowsPrincipals(overridden, overridden);
        }

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw new IOException("the current user has no security identifier");
        return new WindowsPrincipals(user, identity.Owner?.Value ?? user);
    }

    public static bool IsRemoteDrive(string driveRoot) => GetDriveTypeW(driveRoot) == DriveRemote;

    public static SafeFileHandle OpenByPath(string fullPath, uint access) =>
        CreateFileW(WindowsPaths.ToExtendedForm(fullPath), access, ShareAll, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);

    public static int OpenRelative(SafeFileHandle? parent, string name, uint access, uint share, uint disposition, uint options, byte[]? descriptor, out SafeFileHandle handle)
    {
        var length = checked((ushort)(name.Length * sizeof(char)));
        fixed (char* chars = name)
        fixed (byte* security = descriptor)
        {
            var text = new UnicodeString { Length = length, MaximumLength = length, Buffer = (nint)chars };
            var attributes = new ObjectAttributes
            {
                Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = parent?.DangerousGetHandle() ?? 0,
                ObjectName = &text,
                Attributes = CaseInsensitive,
                SecurityDescriptor = (nint)security,
            };
            var status = NtCreateFile(out var raw, access, &attributes, out _, null, NormalAttributes, share, disposition, options, 0, 0);
            GC.KeepAlive(parent);
            handle = new SafeFileHandle(status >= 0 ? raw : 0, ownsHandle: true);
            return status;
        }
    }

    public static WindowsFileFacts? Facts(SafeFileHandle handle)
    {
        var information = stackalloc byte[InformationBytes];
        if (!GetFileInformationByHandle(handle, information))
        {
            return null;
        }

        var span = new ReadOnlySpan<byte>(information, InformationBytes);
        var index = ((ulong)BitConverter.ToUInt32(span.Slice(IndexHighOffset, 4)) << 32) | BitConverter.ToUInt32(span.Slice(IndexLowOffset, 4));
        return new WindowsFileFacts(BitConverter.ToUInt32(span[..4]), new WindowsFileKey(BitConverter.ToUInt32(span.Slice(VolumeOffset, 4)), index));
    }

    public static AclSnapshot? Snapshot(SafeFileHandle handle)
    {
        nint descriptor = 0;
        if (GetSecurityInfo(handle, FileObject, OwnerAndDacl, null, null, null, null, &descriptor) != 0 || descriptor == 0)
        {
            return null;
        }

        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            return WindowsAclSnapshots.From(bytes);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    public static List<string> ListNames(SafeFileHandle directory)
    {
        var names = new List<string>();
        var buffer = new byte[DirectoryBufferBytes];
        var restart = (byte)1;
        fixed (byte* start = buffer)
        {
            while (true)
            {
                var status = NtQueryDirectoryFile(directory, 0, 0, 0, out _, start, DirectoryBufferBytes, FileNamesClass, 0, null, restart);
                restart = 0;
                if (status is StatusNoMoreFiles or StatusNoSuchFile)
                {
                    return names;
                }

                if (status < 0)
                {
                    throw new IOException($"could not list the folder (status 0x{status:X8})");
                }

                var offset = 0;
                while (true)
                {
                    var nameLength = BitConverter.ToInt32(buffer, offset + 8);
                    var name = Encoding.Unicode.GetString(buffer, offset + 12, nameLength);
                    if (name is not ("." or ".."))
                    {
                        names.Add(name);
                    }

                    var next = BitConverter.ToInt32(buffer, offset);
                    if (next == 0)
                    {
                        break;
                    }

                    offset += next;
                }
            }
        }
    }

    public static void ClearContents(SafeFileHandle directory, int depth = 0)
    {
        if (depth > MaximumDepth)
        {
            throw new IOException("the folder is nested too deeply to clear");
        }

        const uint access = DeleteAccess | ListDirectory | ReadAttributes | WriteAttributes | Synchronize;
        foreach (var name in ListNames(directory))
        {
            var status = OpenRelative(directory, name, access, ShareAll, DispositionOpen, OpenReparsePoint | SynchronousIo, null, out var child);
            using (child)
            {
                if (status is StatusNameNotFound or StatusPathNotFound)
                {
                    continue;
                }

                if (status < 0)
                {
                    throw new IOException($"could not open '{name}' to remove it (status 0x{status:X8})");
                }

                var facts = Facts(child) ?? throw new IOException($"could not inspect '{name}'");
                if (facts.IsDirectory && !facts.IsReparsePoint)
                {
                    ClearContents(child, depth + 1);
                }

                MarkDeleted(child, name);
            }
        }
    }

    public static void MarkDeleted(SafeFileHandle handle, string name)
    {
        var flags = DispositionExDeleteForcePosixIgnoreReadOnly;
        var status = NtSetInformationFile(handle, out _, &flags, sizeof(uint), DispositionEx);
        if (status < 0)
        {
            byte remove = 1;
            status = NtSetInformationFile(handle, out _, &remove, sizeof(byte), DispositionClassic);
        }

        if (status < 0)
        {
            throw new IOException($"could not remove '{name}' (status 0x{status:X8})");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtCreateFile(out nint handle, uint access, ObjectAttributes* attributes, out IoStatusBlock status, long* allocationSize, uint fileAttributes, uint share, uint disposition, uint options, nint eaBuffer, uint eaLength);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryDirectoryFile(SafeFileHandle handle, nint @event, nint apcRoutine, nint apcContext, out IoStatusBlock status, byte* buffer, uint length, uint informationClass, byte returnSingleEntry, UnicodeString* fileName, byte restartScan);

    [LibraryImport("ntdll.dll")]
    private static partial int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock status, void* information, uint length, uint informationClass);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, byte* information);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information, nint* owner, nint* group, nint* dacl, nint* sacl, nint* descriptor);

    [LibraryImport("advapi32.dll")]
    private static partial uint GetSecurityDescriptorLength(nint descriptor);
}
