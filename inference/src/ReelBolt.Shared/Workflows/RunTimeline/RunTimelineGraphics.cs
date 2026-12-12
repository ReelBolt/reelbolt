using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>A rendered graphic the compile composited: the placement it answers, its project file, and the rectangle of the canvas it was drawn into.</summary>
public sealed record GraphicAssetPlacement(string Id, Guid FileId, OverlayBox Box);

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

    /// <summary>The compile output member listing each rendered graphic's project file: <c>[{id, fileId, x, y, width, height}]</c>.</summary>
    public const string AssetsMember = "graphicAssets";

    /// <summary>The compile output member the compile writes when it drew graphics at all.</summary>
    public const string GraphicsMember = "graphics";

    /// <summary>
    /// The render's failure when a compile output has graphics but not their windows and looks. A stored output made before those members existed
    /// is refused with the outdated-output code, and the customer is told to run the video step again.
    /// </summary>
    public const string MissingCode = RenderInputRefusals.OutputOutdated;

    /// <summary>The plain sentence of that refusal; it names the graphics.</summary>
    public const string MissingMessage =
        "The graphics (titles and lower thirds) of this run were made before the timeline kept them, so the film was not rendered from it. Run the video step again.";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes both members (possibly empty) into <paramref name="output"/>.</summary>
    public static void Write(
        JsonObject output, IEnumerable<(string Id, double StartSec, double EndSec)> windows, IEnumerable<(string Id, AnchorTitleLook Look)> looks,
        IEnumerable<GraphicAssetPlacement>? assets = null)
    {
        output[AssetsMember] = new JsonArray([.. (assets ?? []).Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["fileId"] = a.FileId.ToString(), ["x"] = a.Box.X, ["y"] = a.Box.Y, ["width"] = a.Box.Width, ["height"] = a.Box.Height })]);
        output[WindowsMember] = new JsonArray([.. windows.Select(w => (JsonNode)new JsonObject { ["id"] = w.Id, ["startSec"] = w.StartSec, ["endSec"] = w.EndSec })]);
        output[LooksMember] = new JsonArray([.. looks.Select(l => (JsonNode)new JsonObject { ["id"] = l.Id, ["look"] = JsonSerializer.SerializeToNode(l.Look, Options) })]);
    }

    /// <summary>What a compile output keeps: the windows and looks, or null when it has neither member (or is unreadable).</summary>
    public sealed record Kept(IReadOnlyList<(string Id, double StartSec, double EndSec)> Windows, IReadOnlyList<(string Id, AnchorTitleLook Look)> Looks)
    {
        public IReadOnlyList<GraphicAssetPlacement> Assets { get; init; } = [];
    }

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

        List<GraphicAssetPlacement> a = [];
        if (o[AssetsMember] is JsonArray assets)
        {
            foreach (JsonNode? n in assets)
            {
                if (n is JsonObject e && IdOf(e) is { Length: > 0 } id && e["fileId"] is JsonValue f && f.TryGetValue(out string? text)
                    && Guid.TryParse(text, out Guid fileId) && fileId != Guid.Empty
                    && Fraction(e, "x") is { } x && Fraction(e, "y") is { } y && Fraction(e, "width") is { } boxW && Fraction(e, "height") is { } boxH
                    && boxW > 0 && boxH > 0 && x + boxW <= 1 + 1e-9 && y + boxH <= 1 + 1e-9)
                    a.Add(new GraphicAssetPlacement(id, fileId, new OverlayBox(x, y, boxW, boxH)));
            }
        }

        return new Kept(w, l) { Assets = a };
    }

    private static double? Fraction(JsonObject e, string name) =>
        e[name] is JsonValue v && v.TryGetValue(out double value) && double.IsFinite(value) && value is >= 0 and <= 1 ? value : null;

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
