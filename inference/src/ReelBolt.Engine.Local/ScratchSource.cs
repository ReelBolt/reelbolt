using System.Runtime.InteropServices;

namespace ReelBolt.Engine.Local;

/// <summary>How a media file was made visible inside a private scratch folder.</summary>
public enum ScratchPlacement
{
    Symlink,
    HardLink,
    Copy,
}

/// <summary>
/// Puts a media file into a scratch folder so tools read it from there. Unix hosts get a symbolic link. Windows hosts get a hard link
/// when one can be made and otherwise a copy of the bytes read from the opened, checked file; both are plain files, so no unprivileged
/// symbolic link is needed and the scratch entry never points outside the scratch folder.
/// </summary>
public static partial class ScratchSource
{
    public static ScratchPlacement Place(string source, string destination)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(destination, Path.GetFullPath(source));
            return ScratchPlacement.Symlink;
        }

        using var input = RegularFile.OpenRead(source) ?? throw new IOException("the media file is not a regular file");
        if (RegularFile.IdentityOf(input) is { } identity && CreateHardLink(destination, Path.GetFullPath(source), IntPtr.Zero))
        {
            if (SameFile(destination, identity))
            {
                return ScratchPlacement.HardLink;
            }

            File.Delete(destination);
            throw new IOException("the scratch link does not name the file that was checked");
        }

        try
        {
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }

        return ScratchPlacement.Copy;
    }

    private static bool SameFile(string path, FileIdentity expected)
    {
        using var stream = RegularFile.OpenRead(path);
        return stream is not null && RegularFile.IdentityOf(stream) is { } actual && actual.Device == expected.Device && actual.Inode == expected.Inode;
    }

    [LibraryImport("kernel32", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string linkName, string existing, IntPtr security);
}
