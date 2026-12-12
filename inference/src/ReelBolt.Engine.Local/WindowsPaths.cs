namespace ReelBolt.Engine.Local;

/// <summary>How a Windows path string is anchored.</summary>
public enum WindowsPathKind
{
    Relative,
    RootRelative,
    DriveRelative,
    DriveAbsolute,
    Unc,
    Device,
}

/// <summary>
/// Rules for Windows path text that hold on every platform, so they are tested where the code is written:
/// prefix stripping, kinds of path, names Windows treats as devices or streams, and case-folded containment.
/// </summary>
public static class WindowsPaths
{
    public const string DeviceUnsupported = "WINDOWS_DEVICE_PATH_UNSUPPORTED";
    public const string UncUnsupported = "WINDOWS_UNC_PATH_UNSUPPORTED";
    public const string DriveRelativeUnsupported = "WINDOWS_DRIVE_RELATIVE_PATH_UNSUPPORTED";
    public const string RootRelativeUnsupported = "WINDOWS_ROOT_RELATIVE_PATH_UNSUPPORTED";
    public const string NotAbsolute = "WINDOWS_PATH_NOT_ABSOLUTE";
    public const string StreamUnsupported = "WINDOWS_ALTERNATE_STREAM_UNSUPPORTED";
    public const string TrailingDotOrSpace = "WINDOWS_TRAILING_DOT_OR_SPACE";
    public const string ReservedName = "WINDOWS_RESERVED_NAME";
    public const string InvalidCharacter = "WINDOWS_INVALID_CHARACTER";
    public const string DotSegmentInExtendedPath = "WINDOWS_DOT_SEGMENT_IN_EXTENDED_PATH";
    public const string Invalid = "WINDOWS_PATH_INVALID";
    public const string CaseVariantPath = "WINDOWS_CASE_VARIANT_PATH";
    public const string LinkedRoot = "WINDOWS_LINKED_ROOT";

    private const string ExtendedPrefix = @"\\?\";
    private const string NtPrefix = @"\??\";
    private const string UncSegment = @"UNC\";
    private const int LongPathThreshold = 240;

    private static readonly System.Buffers.SearchValues<char> InvalidCharacters = System.Buffers.SearchValues.Create("<>\"|?*");

    public static bool HostIsCaseInsensitive => OperatingSystem.IsWindows();

    public static StringComparison HostComparison => HostIsCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer HostComparer => HostIsCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string NormalizeSeparators(string path) => path.Replace('/', '\\');

    public static bool HasExtendedPrefix(string path)
    {
        var normalized = NormalizeSeparators(path);
        return normalized.StartsWith(ExtendedPrefix, StringComparison.Ordinal) || normalized.StartsWith(NtPrefix, StringComparison.Ordinal);
    }

    /// <summary>Turns <c>\\?\C:\x</c> and <c>\??\C:\x</c> into <c>C:\x</c> and the UNC forms into <c>\\server\share</c>; any other path comes back with its separators normalised.</summary>
    public static string StripExtendedPrefix(string path)
    {
        var normalized = NormalizeSeparators(path);
        foreach (var prefix in new[] { ExtendedPrefix, NtPrefix })
        {
            if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = normalized[prefix.Length..];
            if (rest.StartsWith(UncSegment, StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + rest[UncSegment.Length..];
            }

            return IsDriveLetter(rest, 0) && rest.Length >= 2 && rest[1] == ':' ? rest : normalized;
        }

        return normalized;
    }

    public static WindowsPathKind Classify(string path)
    {
        var p = StripExtendedPrefix(path);
        if (p.StartsWith(@"\\.\", StringComparison.Ordinal) || p.StartsWith(ExtendedPrefix, StringComparison.Ordinal) || p.StartsWith(NtPrefix, StringComparison.Ordinal))
        {
            return WindowsPathKind.Device;
        }

        if (p.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return WindowsPathKind.Unc;
        }

        if (p.StartsWith('\\'))
        {
            return WindowsPathKind.RootRelative;
        }

        if (p.Length >= 2 && IsDriveLetter(p, 0) && p[1] == ':')
        {
            return p.Length > 2 && p[2] == '\\' ? WindowsPathKind.DriveAbsolute : WindowsPathKind.DriveRelative;
        }

        return WindowsPathKind.Relative;
    }

    /// <summary>The named code for why a path cannot be used as a local absolute drive path, or null when it can; refused kinds are never guessed at.</summary>
    public static string? Refusal(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0'))
        {
            return Invalid;
        }

        var extended = HasExtendedPrefix(path);
        var stripped = StripExtendedPrefix(path);
        switch (Classify(path))
        {
            case WindowsPathKind.Device:
                return DeviceUnsupported;
            case WindowsPathKind.Unc:
                return UncUnsupported;
            case WindowsPathKind.DriveRelative:
                return DriveRelativeUnsupported;
            case WindowsPathKind.RootRelative:
                return RootRelativeUnsupported;
            case WindowsPathKind.Relative:
                return NotAbsolute;
        }

        foreach (var part in stripped[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or "..")
            {
                if (extended)
                {
                    return DotSegmentInExtendedPath;
                }

                continue;
            }

            if (part.Contains(':'))
            {
                return StreamUnsupported;
            }

            if (part[^1] is '.' or ' ')
            {
                return TrailingDotOrSpace;
            }

            if (part.AsSpan().IndexOfAny(InvalidCharacters) >= 0 || part.Any(char.IsControl))
            {
                return InvalidCharacter;
            }

            if (WindowsNames.IsReservedDevice(part))
            {
                return ReservedName;
            }
        }

        return null;
    }

    /// <summary>The refusal code on a Windows host, and null elsewhere where the same text is an ordinary name.</summary>
    public static string? HostRefusal(string? path) => OperatingSystem.IsWindows() ? Refusal(path) : null;

    /// <summary>Gives a drive path the <c>\\?\</c> form that lifts the 260 character limit once it is fully normalised; shorter and other paths are returned unchanged.</summary>
    public static string ToExtendedForm(string fullPath)
    {
        var normalized = NormalizeSeparators(fullPath);
        return normalized.Length >= LongPathThreshold && Classify(normalized) == WindowsPathKind.DriveAbsolute && !HasExtendedPrefix(normalized)
            ? ExtendedPrefix + normalized
            : normalized;
    }

    /// <summary>True when the candidate is a strict descendant of the root under the given comparison, both being already-resolved paths.</summary>
    public static bool IsUnder(string root, string candidate, StringComparison comparison) =>
        candidate.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison);

    public static bool IsUnderOrSame(string root, string candidate, StringComparison comparison) =>
        IsSame(root, candidate, comparison) || IsUnder(root, candidate, comparison);

    public static bool IsSame(string left, string right, StringComparison comparison) =>
        string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);

    /// <summary>True when a path relative to a root leaves that root: it is a real <c>..</c> segment or it is rooted. A name such as <c>..hidden</c> stays inside.</summary>
    public static bool LeavesRoot(string relative) =>
        Path.IsPathRooted(relative)
        || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part => part == "..");

    /// <summary>Converts a Windows FILETIME (100 ns ticks since 1601) to nanoseconds since 1970 without overflowing.</summary>
    public static long FileTimeToUnixNanoseconds(long fileTime) => (fileTime - 116_444_736_000_000_000L) * 100;

    private static bool IsDriveLetter(string text, int index) => index < text.Length && char.IsAsciiLetter(text[index]);
}
