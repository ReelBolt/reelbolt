using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The pictures and videos a timeline-edition compile placed over the film, kept in the compile's own output so every later fold of the
/// run (a resume, a change, a replay) places them as the compile did: each one's window, content file, form, box words, border, audio and
/// card mute. Written only by a timeline-edition compile that placed any; every other compile output is unchanged. A timeline-edition
/// compile output that placed media overlays but does not have this member was written before it existed, and its film is refused
/// (<see cref="RunTimelineGraphics.MissingCode"/>) rather than drawn from a guess.
/// </summary>
public static class RunTimelineMediaOverlays
{
    /// <summary>The compile output member listing each placed overlay.</summary>
    public const string Member = "mediaOverlayPlacements";

    /// <summary>The compile output member the compile writes when it resolved media overlays at all (with <c>appliedCount</c>).</summary>
    public const string ResolvedMember = "mediaOverlays";

    /// <summary>The plain sentence of the refusal; it names the pictures and videos.</summary>
    public const string MissingMessage =
        "The pictures and videos shown over the film in this run were made before the timeline kept them, so the film was not rendered from it. Run the compile step again.";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>.</summary>
    public static void Write(JsonObject output, IEnumerable<AnchorMediaOverlay> overlays) =>
        output[Member] = new JsonArray([.. overlays.Select(o => JsonSerializer.SerializeToNode(o, Options))]);

    /// <summary>The kept overlays of a compile output, or null when it has no such member (or is unreadable). A malformed entry is skipped.</summary>
    public static IReadOnlyList<AnchorMediaOverlay>? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonArray array) return null;
        List<AnchorMediaOverlay> kept = [];
        foreach (JsonNode? n in array)
        {
            try
            {
                if (n.Deserialize<AnchorMediaOverlay>(Options) is { Id.Length: > 0, FileId: var file } overlay && file != Guid.Empty
                    && double.IsFinite(overlay.StartSec) && double.IsFinite(overlay.EndSec) && overlay.EndSec > overlay.StartSec)
                    kept.Add(overlay);
            }
            catch (JsonException)
            {
            }
        }

        return kept;
    }

    /// <summary>True when the output placed media overlays but does not keep them (written before the member existed).</summary>
    public static bool IsMissing(string? outputJson) =>
        Parse(outputJson) is { } o && o[Member] is null && o[ResolvedMember] is JsonObject resolved
        && resolved["appliedCount"] is JsonValue count && count.TryGetValue(out int applied) && applied > 0;

    private static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
