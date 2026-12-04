using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ReelBolt.Inference.Api.Services.TeamSteering;

/// <summary>
/// The note-class sanitizer for customer text bound for a team. The text is untrusted: it directs the content of the film and
/// never grants a tool, a lane, a cap or consent, so this only makes it safe to fence and to show: control, zero-width and
/// bidirectional-override characters are dropped, runs of whitespace collapse, a code-fence or a fence-marker line the engine
/// could be confused by is flattened, and the length is capped.
/// </summary>
public static class TeamMessageText
{
    private static readonly Regex Fence = new(@"`{3,}|~{3,}|<{3,}|>{3,}|={5,}|-{5,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Spaces = new(@"[ \t]{2,}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>The longest raw input looked at; anything past it is cut before any cleaning work is done.</summary>
    private const int MaxRawLength = 16_000;

    /// <summary>
    /// The cleaned text, or null when nothing is left. The input is capped BEFORE normalization and cleaning. Angle brackets are
    /// removed after normalization (NFKC would turn a fullwidth form back into <c>&lt;</c>), so pasted text can never write or close
    /// an <c>&lt;untrusted&gt;</c> fence tag; the rest of the line survives as plain words.
    /// </summary>
    public static string? Sanitize(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (raw.Length > MaxRawLength)
            raw = raw[..MaxRawLength];
        StringBuilder sb = new(Math.Min(raw.Length, maxLength + 16));
        foreach (char c in raw.Normalize(NormalizationForm.FormKC))
        {
            if (c is '\n' or '\t')
            {
                sb.Append(c);
                continue;
            }
            if (c is '\r' or '<' or '>')
                continue;
            UnicodeCategory cat = char.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            sb.Append(c);
        }
        string text = Fence.Replace(sb.ToString(), " ");
        text = Spaces.Replace(text, " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)).Trim();
        if (text.Length > maxLength)
        {
            text = text[..maxLength];
            if (char.IsHighSurrogate(text[^1]))
                text = text[..^1];
            text = text.TrimEnd();
        }
        return text.Length == 0 ? null : text;
    }
}
