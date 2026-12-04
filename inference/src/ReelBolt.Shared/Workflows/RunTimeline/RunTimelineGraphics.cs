using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The drawn graphics of a timeline-edition compile, kept in the compile's own output so every later fold of the run (a resume, a
/// change, a replay) places and draws them as the compile did: each graphic's program window and its look. Written only by a
/// timeline-edition compile that drew graphics; every other compile output is unchanged. A timeline-edition compile output that
/// has graphics but not these members was written before they existed, and its film is refused (<see cref="MissingCode"/>) rather
/// than drawn from a guess.
/// </summary>
public static class RunTimelineGraphics
{
    /// <summary>The compile output member listing each graphic's program window: <c>[{id, startSec, endSec}]</c>.</summary>
    public const string WindowsMember = "graphicWindows";

    /// <summary>The compile output member listing each drawn graphic's look: <c>[{id, look}]</c>.</summary>
    public const string LooksMember = "graphicLooks";

    /// <summary>The compile output member the compile writes when it drew graphics at all.</summary>
    public const string GraphicsMember = "graphics";

    /// <summary>
    /// The render's failure when a compile output has graphics but not their windows and looks. A gap of the platform found after the run
    /// was held, not a setting of the customer's, so it is the refunded part-unsupported code.
    /// </summary>
    public const string MissingCode = "RENDER_PART_UNSUPPORTED";

    /// <summary>The plain sentence of that refusal; it names the graphics.</summary>
    public const string MissingMessage =
        "The graphics (titles and lower thirds) of this run were made before the timeline kept them, so the film was not rendered from it. Run the compile step again.";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes both members (possibly empty) into <paramref name="output"/>.</summary>
    public static void Write(
        JsonObject output, IEnumerable<(string Id, double StartSec, double EndSec)> windows, IEnumerable<(string Id, AnchorTitleLook Look)> looks)
    {
        output[WindowsMember] = new JsonArray([.. windows.Select(w => (JsonNode)new JsonObject { ["id"] = w.Id, ["startSec"] = w.StartSec, ["endSec"] = w.EndSec })]);
        output[LooksMember] = new JsonArray([.. looks.Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["look"] = JsonSerializer.SerializeToNode(l.Look, Options) })]);
    }

    /// <summary>What a compile output keeps: the windows and looks, or null when it has neither member (or is unreadable).</summary>
    public sealed record Kept(IReadOnlyList<(string Id, double StartSec, double EndSec)> Windows, IReadOnlyList<(string Id, AnchorTitleLook Look)> Looks);

    /// <summary>Reads the kept graphics of a compile output; null when the members are absent. A malformed entry is skipped.</summary>
    public static Kept? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[WindowsMember] is not JsonArray windows || o[LooksMember] is not JsonArray looks) return null;
        List<(string, double, double)> w = [];
        foreach (JsonNode? n in windows)
        {
            if (n is JsonObject e && IdOf(e) is { Length: > 0 } id
                && e["startSec"] is JsonValue s && s.TryGetValue(out double start)
                && e["endSec"] is JsonValue x && x.TryGetValue(out double end) && double.IsFinite(start) && double.IsFinite(end) && end > start)
                w.Add((id, start, end));
        }

        List<(string, AnchorTitleLook)> l = [];
        foreach (JsonNode? n in looks)
        {
            if (n is not JsonObject e || IdOf(e) is not { Length: > 0 } id) continue;
            try
            {
                if (e["look"].Deserialize<AnchorTitleLook>(Options) is { Text.Length: > 0, Band: not null, Color: not null } look) l.Add((id, look));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
        }

        return new Kept(w, l);
    }

    private static string? IdOf(JsonObject e) => e["id"] is JsonValue v && v.TryGetValue(out string? id) ? id : null;

    /// <summary>
    /// True when the output has drawn graphics but not their kept windows and looks (written before they existed). A graphics entry
    /// that records nothing drawn (not applied, no overlays) needs neither.
    /// </summary>
    public static bool IsMissing(string? outputJson) =>
        Parse(outputJson) is { } o && o[GraphicsMember] is { } g && Drew(g) && (o[WindowsMember] is null || o[LooksMember] is null);

    private static bool Drew(JsonNode g)
    {
        if (g is not JsonObject go) return true; // an entry of an unknown shape is treated as drawn: refuse rather than guess
        bool applied = go["applied"] is JsonValue a && a.TryGetValue(out bool ab) && ab;
        bool counted = go["appliedOverlayCount"] is JsonValue c && c.TryGetValue(out int n) && n > 0;
        return applied || counted;
    }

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
