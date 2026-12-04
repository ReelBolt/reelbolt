using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The region effects a compile resolved, kept in its own output so every later fold of the run (a resume, a change, a replay) lays them where and as
/// the compile drew them: the effect word, strength, mask feather and opacity, the analysis artifact and the tracks it paints through, and the optional
/// window. Written only by a timeline-edition compile that resolved any; every other compile output is unchanged.
/// </summary>
public static class RunTimelineRegionEffects
{
    /// <summary>The compile output member holding the resolved effects (distinct from the compile's own <c>regionEffects</c> EDL node).</summary>
    public const string Member = "regionEffectPlan";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the member into <paramref name="output"/>.</summary>
    public static void Write(JsonObject output, IReadOnlyList<AnchorRegionEffect> effects)
    {
        output[Member] = JsonSerializer.SerializeToNode(effects, Options);
    }

    /// <summary>The kept effects of a compile output, or null when it has no such member (or it is unreadable).</summary>
    public static IReadOnlyList<AnchorRegionEffect>? Read(string? outputJson)
    {
        if (Parse(outputJson) is not { } o || o[Member] is not JsonArray node) return null;
        try
        {
            List<AnchorRegionEffect>? effects = node.Deserialize<List<AnchorRegionEffect>>(Options);
            if (effects is null) return null;
            return [.. effects.Where(IsSane).Select(Sane)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSane(AnchorRegionEffect? e) =>
        e is { Key.Length: >= 1 and <= 64 } && EditTimelineValidator.RegionEffectWords.Contains(e.Effect)
        && double.IsFinite(e.Strength) && double.IsFinite(e.FeatherPx) && double.IsFinite(e.Opacity)
        && (!e.FromSec.HasValue || double.IsFinite(e.FromSec.Value)) && (!e.ToSec.HasValue || double.IsFinite(e.ToSec.Value));

    private static AnchorRegionEffect Sane(AnchorRegionEffect e) => e with
    {
        Tracks = [.. (e.Tracks ?? []).Where(t => t is not null && t.TrackIds is { Count: > 0 }).Select(t => t with
        {
            TrackIds = [.. t.TrackIds.Where(id => !string.IsNullOrWhiteSpace(id))],
            Windows = [.. (t.Windows ?? []).Where(w => w is not null && double.IsFinite(w.StartSec) && double.IsFinite(w.EndSec))]
        }).Where(t => t.TrackIds.Count > 0)]
    };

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
