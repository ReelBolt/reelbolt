using System.Text.RegularExpressions;

namespace ReelBolt.Engine.Local;

/// <summary>
/// The one rule for a message a caller may see from a failed render: no absolute path. Known engine and project
/// roots are replaced by a plain word first, then any remaining absolute-looking token (a POSIX path or a Windows
/// drive path) becomes <c>[path]</c>. A relative file name such as <c>source.mp4</c> survives.
/// </summary>
public static partial class RenderErrorText
{
    public static string Scrub(string message, params (string Path, string Replacement)[] roots)
    {
        var scrubbed = message;
        if (roots is not null)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var (path, replacement) in roots)
            {
                if (!string.IsNullOrEmpty(path))
                {
                    scrubbed = scrubbed.Replace(path, replacement, comparison);
                }
            }
        }

        return AbsolutePathPattern().Replace(scrubbed, "[path]");
    }

    [GeneratedRegex("""(?<![A-Za-z0-9])(?:[A-Za-z]:[\\/]|/)[^\s"'<>|:]*""")]
    private static partial Regex AbsolutePathPattern();
}
