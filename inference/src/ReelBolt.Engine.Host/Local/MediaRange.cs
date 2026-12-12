using System.Globalization;

namespace ReelBolt.Engine.Host.Local;

/// <summary>What a request asks of a file: all of it, one slice, or something that cannot be served.</summary>
public enum MediaRangeKind
{
    Whole,
    Partial,
    Unsatisfiable,
}

/// <summary>The slice to serve: <see cref="Start"/> and <see cref="Length"/> in bytes.</summary>
public readonly record struct MediaRangeResult(MediaRangeKind Kind, long Start, long Length);

/// <summary>The one byte-range rule of the local engine, used by the public files route and the editor media routes alike.</summary>
public static class MediaRange
{
    private const string Prefix = "bytes=";

    /// <summary>
    /// Resolves the <c>Range</c> header values against a file size. No header, or a unit other than bytes, serves the whole file.
    /// <c>a-b</c>, <c>a-</c> and <c>-n</c> give a slice clamped to the file. A start at or past the end, an inverted or malformed
    /// spec, two header lines and a list of ranges are all unsatisfiable.
    /// </summary>
    public static MediaRangeResult Resolve(IReadOnlyList<string?> headers, long size)
    {
        var whole = new MediaRangeResult(MediaRangeKind.Whole, 0, size);
        var unsatisfiable = new MediaRangeResult(MediaRangeKind.Unsatisfiable, 0, 0);
        if (headers.Count == 0)
        {
            return whole;
        }

        if (headers.Count > 1)
        {
            return unsatisfiable;
        }

        var value = headers[0]?.Trim() ?? string.Empty;
        if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return whole;
        }

        var spec = value[Prefix.Length..];
        var dash = spec.IndexOf('-');
        if (dash < 0 || dash != spec.LastIndexOf('-'))
        {
            return unsatisfiable;
        }

        var first = Number(spec[..dash]);
        var last = Number(spec[(dash + 1)..]);
        if (first == Malformed || last == Malformed || (first == Absent && last == Absent) || size == 0)
        {
            return unsatisfiable;
        }

        if (first == Absent)
        {
            if (last == 0)
            {
                return unsatisfiable;
            }

            var start = Math.Max(0, size - last);
            return new MediaRangeResult(MediaRangeKind.Partial, start, size - start);
        }

        if (first >= size || (last != Absent && last < first))
        {
            return unsatisfiable;
        }

        var end = last == Absent ? size - 1 : Math.Min(last, size - 1);
        return new MediaRangeResult(MediaRangeKind.Partial, first, end - first + 1);
    }

    private const long Absent = -1;
    private const long Malformed = -2;

    private static long Number(string text)
    {
        if (text.Length == 0)
        {
            return Absent;
        }

        if (!text.All(char.IsAsciiDigit))
        {
            return Malformed;
        }

        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : long.MaxValue;
    }
}
