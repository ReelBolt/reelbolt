namespace ReelBolt.Shared.Workflows;

/// <summary>A transcribed word on its source clip's own clock, with the text exactly as the transcript stores it (punctuation attached).</summary>
public readonly record struct SentenceWord(double StartSec, double EndSec, string Text);

/// <summary>A measured silence on the source clip's own clock.</summary>
public readonly record struct SentenceSilence(double StartSec, double EndSec);

/// <summary>How a speech unit ends.</summary>
public enum SentenceUnitKind
{
    /// <summary>A clause: ended by a comma, semicolon, colon or dash followed by a pause, or by a pause alone.</summary>
    Clause,

    /// <summary>A sentence: ended by terminal punctuation (or the last word of the transcript).</summary>
    Sentence
}

/// <summary>
/// A stretch of speech nobody may cut inside: from the first word's start to the last word's end, in source seconds.
/// The units of a source are in time order and do not overlap.
/// </summary>
public readonly record struct SpeechUnit(double StartSec, double EndSec, SentenceUnitKind EndKind);

/// <summary>
/// The shared rule behind "a cut lands on a sentence or clause boundary, never in the middle of one". Pure: no I/O, no
/// clock. Word timings are the frame source; punctuation and measured pauses say where the thoughts end.
/// <list type="bullet">
/// <item>A sentence ends at <c>. ! ? …</c> (an ellipsis, <c>…</c> or <c>...</c>, ends a sentence only before a capital or at the end of the transcript; before a lowercase word it is a hesitation, as in "I was... thinking"),
/// also when closing quotes or brackets follow it (<c>."</c>, <c>?)</c>, <c>»</c>),
/// except an abbreviation or an initial that is not followed by a pause.</item>
/// <item>A clause ends at <c>, ; :</c> or a dash, only when a pause of at least <see cref="ClausePauseSec"/> follows.</item>
/// <item>Any pause of at least <see cref="PauseOnlySec"/> is a boundary, with or without punctuation: a run-on sentence
/// is split by its breaths, and a transcript with no punctuation or no words at all is split by pauses alone.</item>
/// <item>A boundary is never inside a word: units run from a word's start to a word's end.</item>
/// </list>
/// </summary>
public static class SentenceBoundaries
{
    /// <summary>A clause punctuation mark counts only when the pause after it is at least this long (a tuned constant).</summary>
    public const double ClausePauseSec = 0.25;

    /// <summary>A pause of this length is a boundary on its own, and the only boundary when there is no punctuation.</summary>
    public const double PauseOnlySec = 0.40;

    private const double SilenceReachSec = 0.02;

    private static readonly char[] Closers = ['"', '\'', '”', '’', '»', ')', ']', '}', '›', '“'];

    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "dr", "mr", "mrs", "ms", "prof", "vs", "etc", "eg", "ie", "inc", "ltd", "jr", "sr",
        "sig", "sigg", "dott", "dr.ssa", "ing", "avv", "ecc", "pag", "art", "cap", "tel", "ca"
    };

    /// <summary>The speech units of one source: split at every sentence end, clause end and pause.</summary>
    /// <param name="words">The source's words (any order; they are sorted by start).</param>
    /// <param name="silences">The source's measured silences.</param>
    /// <param name="sourceDurationSec">The clip's length; only used when there are no words.</param>
    public static IReadOnlyList<SpeechUnit> Resolve(
        IReadOnlyList<SentenceWord> words, IReadOnlyList<SentenceSilence>? silences, double sourceDurationSec)
    {
        silences ??= [];
        if (words.Count == 0) return FromPausesOnly(silences, sourceDurationSec);

        // A word with no length (End <= Start) has no frame to cut on: if none is usable there are no boundaries, not an error.
        List<SentenceWord> usable = [.. words.Where(w => w.EndSec > w.StartSec).OrderBy(w => w.StartSec).ThenBy(w => w.EndSec)];
        return usable.Count == 0 ? [] : FromWords(usable, silences);
    }

    /// <summary>
    /// Widens <paramref name="start"/> and <paramref name="end"/> to the units they fall inside: a start inside a unit moves to
    /// that unit's start, an end inside a unit to its end. A boundary in a pause, or outside any speech, stays where it is.
    /// </summary>
    public static (double Start, double End) Widen(IReadOnlyList<SpeechUnit> units, double start, double end)
    {
        double newStart = start;
        double newEnd = end;
        foreach (SpeechUnit u in units)
        {
            if (u.StartSec + Eps < start && start < u.EndSec - Eps) newStart = Math.Min(newStart, u.StartSec);
            if (u.StartSec + Eps < end && end < u.EndSec - Eps) newEnd = Math.Max(newEnd, u.EndSec);
        }

        return (newStart, newEnd);
    }

    private const double Eps = 0.002;

    private static List<SpeechUnit> FromWords(List<SentenceWord> words, IReadOnlyList<SentenceSilence> silences)
    {
        List<SpeechUnit> units = [];
        double unitStart = words[0].StartSec;
        for (int i = 0; i < words.Count; i++)
        {
            SentenceWord w = words[i];
            bool last = i == words.Count - 1;
            double pause = last ? double.PositiveInfinity : PauseAfter(w, words[i + 1], silences);
            SentenceUnitKind? ends = EndOf(w.Text, last ? null : words[i + 1].Text, pause, last);
            if (ends is null) continue;

            units.Add(new SpeechUnit(unitStart, w.EndSec, ends.Value));
            if (!last) unitStart = words[i + 1].StartSec;
        }

        return units;
    }

    private static SentenceUnitKind? EndOf(string text, string? nextText, double pauseSec, bool last)
    {
        string core = text.TrimEnd(Closers).TrimEnd();
        if (core.Length > 0)
        {
            char c = core[^1];
            // The ellipsis rule: "\u2026" or "..." is a sentence end when a capital (or the end of the transcript) follows, and a
            // hesitation when a lowercase word follows ("I was... thinking"): then it is no boundary on its own.
            bool ellipsis = c == '\u2026' || core.EndsWith("...", StringComparison.Ordinal);
            if (ellipsis && !last && StartsLowercase(nextText))
                return pauseSec >= PauseOnlySec ? SentenceUnitKind.Clause : null;

            if (c is '.' or '!' or '?' or '…')
            {
                bool abbreviation = c == '.' && IsAbbreviationOrInitial(core);
                if (!abbreviation || pauseSec >= ClausePauseSec) return SentenceUnitKind.Sentence;
            }
            else if (c is ',' or ';' or ':' or '\u2014' or '\u2013' || (c == '-' && core.Length > 1 && core[^2] == ' '))
            {
                if (pauseSec >= ClausePauseSec) return SentenceUnitKind.Clause;
            }
        }

        if (last) return SentenceUnitKind.Sentence;
        return pauseSec >= PauseOnlySec ? SentenceUnitKind.Clause : null;
    }

    /// <summary>True when the first letter of the word is lowercase (an opening quote or bracket is skipped).</summary>
    private static bool StartsLowercase(string? word)
    {
        if (word is null) return false;
        foreach (char ch in word)
        {
            if (char.IsLetter(ch)) return char.IsLower(ch);
            if (char.IsDigit(ch)) return false;
        }

        return false;
    }

    private static bool IsAbbreviationOrInitial(string core)
    {
        string token = core.TrimEnd('.');
        int space = token.LastIndexOf(' ');
        if (space >= 0) token = token[(space + 1)..];
        token = token.Trim('(', '[', '"', '“', '\'');
        if (token.Length == 1 && char.IsLetter(token[0])) return true;
        return Abbreviations.Contains(token) || token.Contains('.');
    }

    /// <summary>The pause after a word: the gap to the next word, or the silence analysis' own measure when it saw a longer one there.</summary>
    private static double PauseAfter(SentenceWord word, SentenceWord next, IReadOnlyList<SentenceSilence> silences)
    {
        double gap = Math.Max(0, next.StartSec - word.EndSec);
        double lo = word.EndSec - SilenceReachSec;
        double hi = next.StartSec + SilenceReachSec;
        foreach (SentenceSilence s in silences)
        {
            if (s.EndSec > lo && s.StartSec < hi) gap = Math.Max(gap, s.EndSec - s.StartSec);
        }

        return gap;
    }

    /// <summary>No words: the stretches between pauses of <see cref="PauseOnlySec"/> or longer are the units.</summary>
    private static List<SpeechUnit> FromPausesOnly(IReadOnlyList<SentenceSilence> silences, double sourceDurationSec)
    {
        List<SpeechUnit> units = [];
        if (sourceDurationSec <= 0 || double.IsInfinity(sourceDurationSec)) return units;

        double cursor = 0;
        foreach (SentenceSilence s in silences.Where(s => s.EndSec - s.StartSec >= PauseOnlySec).OrderBy(s => s.StartSec))
        {
            if (s.StartSec > cursor) units.Add(new SpeechUnit(cursor, Math.Min(s.StartSec, sourceDurationSec), SentenceUnitKind.Clause));
            cursor = Math.Max(cursor, s.EndSec);
        }

        if (cursor < sourceDurationSec) units.Add(new SpeechUnit(cursor, sourceDurationSec, SentenceUnitKind.Clause));
        return units;
    }
}

/// <summary>
/// The seam other slices (the fold's KeepSpans, the CheckTimeline lint, the promo checks) consume, so there is ONE boundary source:
/// the units come back marked <see cref="SentenceUnitKind.Sentence"/> or <see cref="SentenceUnitKind.Clause"/> by how they end, and a
/// clause end a cut lands on is a complete unit.
/// </summary>
public interface ISentenceBoundaries
{
    /// <summary>The speech units of one source, in time order, each marked by how it ends.</summary>
    IReadOnlyList<SpeechUnit> Resolve(IReadOnlyList<SentenceWord> words, IReadOnlyList<SentenceSilence>? silences, double sourceDurationSec);

    /// <summary>Widens a span to the units its edges fall inside.</summary>
    (double Start, double End) Widen(IReadOnlyList<SpeechUnit> units, double start, double end);
}

/// <summary>The one <see cref="ISentenceBoundaries"/>: the static rule, as an injectable service.</summary>
public sealed class SentenceBoundariesService : ISentenceBoundaries
{
    public IReadOnlyList<SpeechUnit> Resolve(IReadOnlyList<SentenceWord> words, IReadOnlyList<SentenceSilence>? silences, double sourceDurationSec) =>
        SentenceBoundaries.Resolve(words, silences, sourceDurationSec);

    public (double Start, double End) Widen(IReadOnlyList<SpeechUnit> units, double start, double end) =>
        SentenceBoundaries.Widen(units, start, end);
}
