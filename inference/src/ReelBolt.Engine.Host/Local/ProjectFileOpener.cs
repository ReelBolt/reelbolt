using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal enum OpenFailure
{
    None,
    ProjectFolderRefused,
    EscapesProject,
    NotRegularFile,
    NotFound,
}

internal readonly record struct OpenedFile(FileStream? Stream, OpenFailure Failure);

internal static class ProjectFileOpener
{
    public static OpenedFile Open(LocalStore store, ProjectRecord project, FileRecord file)
    {
        if (!ProjectFolders.IsAcceptable(store.Root, project.Path))
        {
            return Refused(OpenFailure.ProjectFolderRefused);
        }

        if (file.RelPath.Length == 0 || Path.IsPathRooted(file.RelPath) || file.RelPath.Split('/', '\\').Any(segment => segment == ".."))
        {
            return Refused(OpenFailure.EscapesProject);
        }

        var combined = Path.Combine(project.Path, file.RelPath);
        var real = ResolvedPath.TryOf(combined);
        if (real is null)
        {
            return Refused(OpenFailure.NotFound);
        }

        if (!ResolvedPath.IsInside(project.Path, real))
        {
            return Refused(OpenFailure.EscapesProject);
        }

        if (!File.Exists(real))
        {
            return Refused(OpenFailure.NotFound);
        }

        if (RegularFile.ResolveFolder(project.Path) is not { } anchor)
        {
            return Refused(OpenFailure.ProjectFolderRefused);
        }

        var stream = RegularFile.OpenRead(real);
        if (stream is null)
        {
            return Refused(OpenFailure.NotRegularFile);
        }

        if (!RegularFile.IsInside(anchor, stream, real))
        {
            stream.Dispose();
            return Refused(OpenFailure.EscapesProject);
        }

        return new OpenedFile(stream, OpenFailure.None);
    }

    private static OpenedFile Refused(OpenFailure failure) => new(null, failure);
}
