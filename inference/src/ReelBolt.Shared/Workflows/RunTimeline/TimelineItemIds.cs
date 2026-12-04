namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The document item id of a content key (<see cref="TimelineItemKeys"/>). A document item id is a Guid, so the id is the
/// key's 16 hex digits followed by a 16-digit ordinal (0 for the item itself, 1 and up for companions such as a cut's
/// linked sound). The id carries the key, is stable across refolds, and <see cref="KeyOf"/> reads the key back, so a later
/// slice finds an item in the folded document by its key without a side table.
/// </summary>
public static class TimelineItemIds
{
    public const int KeyLength = 16;

    /// <summary>The item id of <paramref name="key"/>; <paramref name="companion"/> 0 is the item itself.</summary>
    public static Guid ItemIdOf(string key, int companion = 0) => Guid.ParseExact(key + companion.ToString("x16"), "N");

    /// <summary>The content key an item id carries (the inverse of <see cref="ItemIdOf"/>).</summary>
    public static string KeyOf(Guid itemId) => itemId.ToString("N")[..KeyLength];

    /// <summary>The companion ordinal an item id carries (0 for the item itself).</summary>
    public static int CompanionOf(Guid itemId) => int.Parse(itemId.ToString("N")[KeyLength..], System.Globalization.NumberStyles.HexNumber);
}
