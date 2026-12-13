namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// A drive-letter or UNC path inside a single-quoted filter option. The filtergraph parser takes the quotes off and
/// the option parser then reads backslash escapes, so backslash and colon are escaped, and an apostrophe leaves the
/// quoted run to be escaped for both parsers.
/// </summary>
internal static class WindowsFilterPath
{
    public static bool Matches(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    public static string Escape(string path) =>
        path.Replace(@"\", @"\\").Replace(":", @"\:").Replace("'", @"'\\\''");
}
