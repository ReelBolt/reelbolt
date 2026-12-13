using System.Text;
using System.Text.RegularExpressions;

namespace ReelBolt.Engine.Agentic;

/// <summary>The one rule for a name fit to print: a single line, bounded, and never an identifier itself.</summary>
public static class AssistantNames
{
    public const int MaxNameLength = 120;

    public const string GuidPattern =
        @"(?<![0-9A-Za-z])[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}(?![0-9A-Za-z])";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly Regex GuidInName = new(GuidPattern, RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// A name fit to print: single line, no curly quotes (they are the delimiters), bounded, and never an
    /// identifier itself — a name that holds a GUID would put that GUID straight back into the reply.
    /// </summary>
    public static string? CleanName(string rawName)
    {
        var sb = new StringBuilder(Math.Min(rawName.Length, MaxNameLength + 1));
        bool lastWasSpace = true;
        foreach (char c in rawName)
        {
            char mapped = c is '“' or '”' ? '"' : c;
            if (char.IsControl(mapped) || char.IsWhiteSpace(mapped))
            {
                if (!lastWasSpace)
                    sb.Append(' ');
                lastWasSpace = true;
                continue;
            }

            sb.Append(mapped);
            lastWasSpace = false;
            if (sb.Length > MaxNameLength + 1)
                break;
        }

        string name = sb.ToString().Trim();
        if (name.Length == 0)
            return null;

        if (name.Length > MaxNameLength)
            name = name[..MaxNameLength].TrimEnd() + "…";

        try
        {
            return GuidInName.IsMatch(name) ? null : name;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }
}
