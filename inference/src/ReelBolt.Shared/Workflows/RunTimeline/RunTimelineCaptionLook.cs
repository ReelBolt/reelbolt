using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// How a timeline-edition compile laid its burned captions, kept in the compile's own output so every later fold draws them the same way.
/// Written only by a timeline-edition compile that burns captions.
/// </summary>
public static class RunTimelineCaptionLook
{
    /// <summary>The compile output member holding the caption look.</summary>
    public const string Member = "captionLook";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>; nothing when the compile burned no caption.</summary>
    public static void Write(JsonObject output, AnchorCaptionLook look) =>
        output[Member] = JsonSerializer.SerializeToNode(look, Options);

    /// <summary>The kept caption look of a compile output, or null when it has no such member or it is unreadable. A negative size or band is refused whole.</summary>
    public static AnchorCaptionLook? Read(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return null;
        try
        {
            if (JsonNode.Parse(outputJson) is not JsonObject o || o[Member] is not JsonObject node) return null;
            AnchorCaptionLook? look = node.Deserialize<AnchorCaptionLook>(Options);
            return look is { FontSizePx: > 0, BoxW: > 0, BoxH: > 0, BoxX: >= 0, BoxY: >= 0, TextPadX: >= 0 }
                && !string.IsNullOrWhiteSpace(look.Style) && !string.IsNullOrWhiteSpace(look.FontColor)
                && !string.IsNullOrWhiteSpace(look.BoxColor) && look.Position is not null
                ? look : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
