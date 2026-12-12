namespace ReelBolt.Engine.Local;

/// <summary>How a media file was made visible inside a private scratch folder.</summary>
public enum ScratchPlacement
{
    Symlink,
    Copy,
}

/// <summary>
/// Puts a media file into a scratch folder so tools read it from there. Unix hosts get a symbolic link. Windows hosts get a symbolic
/// link when the user may create one and otherwise a copy of the bytes read from the opened, checked file. A hard link is never used:
/// it would change the source's link count and change time, which the indexer and the editor server read as tampering.
/// </summary>
public static class ScratchSource
{
    public static ScratchPlacement Place(string source, string destination)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(destination, Path.GetFullPath(source));
            return ScratchPlacement.Symlink;
        }

        using var input = RegularFile.OpenRead(source) ?? throw new IOException("the media file is not a regular file");
        if (RegularFile.PathOf(input) is { } checkedPath)
        {
            try
            {
                File.CreateSymbolicLink(destination, checkedPath);
                return ScratchPlacement.Symlink;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            input.CopyTo(output);
        }
        catch
        {
            output.Dispose();
            File.Delete(destination);
            throw;
        }

        return ScratchPlacement.Copy;
    }
}
