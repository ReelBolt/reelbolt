using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReelBolt.Inference.Api.Services.Assistant.McpListings;

/// <summary>
/// The name shown for the assistant that staged a change set over MCP ("ChatGPT via MCP"). Display only: it is never read for
/// authority, ownership, rate limits or billing; the token's user stays the actor. The client's own title or name wins, then the
/// directory listing's display name, then "Assistant".
/// </summary>
public static class McpClientLabel
{
    /// <summary>Header the MCP bridge sends with the connected client's name (a hint; the API re-sanitizes it).</summary>
    public const string TitleHeaderName = "X-ReelBolt-Mcp-Client-Title";

    /// <summary>Header carrying the client's <c>name</c> (used when there is no title).</summary>
    public const string NameHeaderName = "X-ReelBolt-Mcp-Client-Name";

    public const string Fallback = "Assistant";
    public const int MaxLength = 40;

    private static readonly IReadOnlyDictionary<string, string> ListingNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["claude"] = "Claude",
        ["chatgpt"] = "ChatGPT",
        ["microsoft"] = "Microsoft Copilot",
        ["gemini"] = "Gemini",
        ["cursor"] = "Cursor",
        ["vscode"] = "VS Code",
        ["community"] = "Community"
    };

    private static readonly Regex IdShaped = new(@"^[A-Za-z0-9_\-]{16,}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    public static string Resolve(string? clientTitle, string? clientName, string? listing) =>
        Sanitize(clientTitle)
        ?? Sanitize(clientName)
        ?? (listing is not null && ListingNames.TryGetValue(listing, out string? listed) ? listed : null)
        ?? Fallback;

    /// <summary>The clean label, or null when nothing usable is left.</summary>
    public static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        // Invalid UTF-16 (a lone surrogate) is dropped by the rune walk below, before normalization sees it.
        string text = raw.Length > 4096 ? raw[..4096] : raw;

        StringBuilder sb = new(text.Length);
        bool lastSpace = true;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune == Rune.ReplacementChar)
                continue;
            UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
            // Control (Cc), format (Cf: bidi marks and overrides, zero-width), line/paragraph separators, unpaired surrogates, private use.
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned)
            {
                if (Rune.IsWhiteSpace(rune) && !lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }

                continue;
            }

            if (rune.Value is '<' or '>' or '&' or '"' or '`' or '{' or '}')
                continue;
            if (Rune.IsWhiteSpace(rune))
            {
                if (!lastSpace)
                    sb.Append(' ');
                lastSpace = true;
                continue;
            }

            sb.Append(rune.ToString());
            lastSpace = false;
        }

        string name = sb.ToString().Normalize(NormalizationForm.FormC).Trim();

        // The assistant's own name rule, on the whole name before it is capped (a cap must not hide an identifier): a name that
        // holds an identifier is not a name.
        if (name.Length == 0 || AssistantReplySanitizer.CleanName(name) is null)
            return null;
        if (name.Length > MaxLength)
        {
            name = name[..MaxLength];
            if (char.IsHighSurrogate(name[^1]))
                name = name[..^1];
            name = name.TrimEnd();
        }

        if (name.Length == 0)
            return null;
        try
        {
            if (IdShaped.IsMatch(name) && name.Any(char.IsDigit))
                return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }

        return name;
    }
}
