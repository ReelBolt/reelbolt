namespace ReelBolt.Engine.Local;

/// <summary>Raised when a project folder is not an ordinary folder directly under the engine root.</summary>
public sealed class ProjectRefusedException : IOException
{
    public ProjectRefusedException(string code)
        : base(code)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>
/// Compares paths by what they really are on disk. Resolution walks the components left to right the way the kernel does,
/// following each link when it is met and applying <c>..</c> to the real path built so far. A chain longer than
/// <see cref="MaxLinks"/> links, a loop or any error is unresolvable, and every check treats unresolvable as outside.
/// </summary>
public static class ResolvedPath
{
    public const int MaxLinks = 40;

    public static string? TryOf(string path)
    {
        try
        {
            return Walk(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public static bool IsLink(string path)
    {
        var info = new DirectoryInfo(Path.GetFullPath(path));
        return info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    public static bool IsInside(string root, string candidate) => IsInside(root, candidate, Comparison);

    public static bool IsInside(string root, string candidate, StringComparison comparison)
    {
        if (TryOf(root) is not { } realRoot || TryOf(candidate) is not { } realCandidate)
        {
            return false;
        }

        return realCandidate.StartsWith(realRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);
    }

    public static bool Same(string left, string right) => Same(left, right, Comparison);

    public static bool Same(string left, string right, StringComparison comparison) =>
        TryOf(left) is { } a && TryOf(right) is { } b
        && string.Equals(a.TrimEnd(Path.DirectorySeparatorChar), b.TrimEnd(Path.DirectorySeparatorChar), comparison);

    private static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string? Walk(string path)
    {
        var absolute = Path.IsPathRooted(path) ? path : Path.Combine(Directory.GetCurrentDirectory(), path);
        var root = Path.GetPathRoot(absolute)!;
        var real = root;
        var pending = new LinkedList<string>(Split(absolute[root.Length..]));
        var followed = 0;
        while (pending.First is { } head)
        {
            pending.RemoveFirst();
            var segment = head.Value;
            if (segment is "" or ".")
            {
                continue;
            }

            if (segment == "..")
            {
                real = Path.GetDirectoryName(real.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } parent ? parent : root;
                continue;
            }

            var next = Path.Combine(real, segment);
            var target = new DirectoryInfo(next).LinkTarget;
            if (target is null)
            {
                real = next;
                continue;
            }

            if (++followed > MaxLinks)
            {
                return null;
            }

            var targetRoot = Path.GetPathRoot(target);
            if (!string.IsNullOrEmpty(targetRoot) && Path.IsPathRooted(target))
            {
                real = targetRoot;
                target = target[targetRoot.Length..];
            }

            foreach (var part in Split(target).Reverse())
            {
                pending.AddFirst(part);
            }
        }

        return real;
    }

    private static IEnumerable<string> Split(string path) =>
        path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>The one rule for what may be a project: a real, non-hidden folder directly under the engine root.</summary>
public static class ProjectFolders
{
    public static bool IsAcceptable(string root, string folder)
    {
        var full = Path.GetFullPath(folder);
        var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar));
        return !string.IsNullOrEmpty(name)
            && !name.StartsWith('.')
            && WindowsNames.IsPortablePart(name)
            && parent is not null
            && Directory.Exists(full)
            && !ResolvedPath.IsLink(full)
            && ResolvedPath.Same(parent, root);
    }
}
