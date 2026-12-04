using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// The program's stretches as a timeline-edition compile resolved them (source range, program position and what each became), kept in the
/// compile's own output so every later fold of the run (a resume, a change, a replay) lays the same clips and finds each seam on its real
/// edge. Written only by a timeline-edition compile; every other compile output is unchanged.
/// </summary>
public static class RunTimelineResolvedSpans
{
    /// <summary>The compile output member holding the spans.</summary>
    public const string Member = "resolvedSpans";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>The id of the resolved span at <paramref name="index"/> in play order.</summary>
    public static string IdOf(int index) => "rs" + index;

    /// <summary>Writes the member into <paramref name="output"/>; nothing when there are no spans.</summary>
    public static void Write(JsonObject output, IReadOnlyList<AnchorResolvedSpan> spans)
    {
        if (spans.Count == 0) return;
        output[Member] = JsonSerializer.SerializeToNode(spans, Options);
    }

    /// <summary>The kept spans of a compile output, or null when it has no such member or any of them is unreadable or cannot be laid.</summary>
    public static IReadOnlyList<AnchorResolvedSpan>? Read(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return null;
        try
        {
            if (JsonNode.Parse(outputJson) is not JsonObject o || o[Member] is not JsonArray node) return null;
            AnchorResolvedSpan[]? spans = node.Deserialize<AnchorResolvedSpan[]>(Options);
            if (spans is null || spans.Length == 0) return null;
            bool sound = spans.All(s => s is { Id.Length: > 0, Kind.Length: > 0 }
                && double.IsFinite(s.SourceStartSec) && double.IsFinite(s.SourceEndSec) && s.SourceEndSec > s.SourceStartSec && s.SourceStartSec >= 0
                && double.IsFinite(s.OutputStartSec) && s.OutputStartSec >= 0 && double.IsFinite(s.Speed) && s.Speed > 0 && s.SourceIndex >= 0
                && (s.SafePadScale is not { } pad || (double.IsFinite(pad) && pad > 0 && pad <= 1 + 1e-6))
                && (s.Flashes ?? []).All(f => f is { Frame: >= 0 } && f.Color is AnchorSpanFlash.White or AnchorSpanFlash.Black)
                && (s.Whips ?? []).All(w => w is { Frames: > 0 and <= 120 }
                    && w.Side is AnchorSpanWhip.SideIn or AnchorSpanWhip.SideOut
                    && double.IsFinite(w.FromOffset) && Math.Abs(w.FromOffset) <= 4 && double.IsFinite(w.ToOffset) && Math.Abs(w.ToOffset) <= 4
                    && double.IsFinite(w.BlurSigma) && w.BlurSigma is >= 0 and <= 128 && w.Easing == AnchorSpanWhip.EasingLinear));
            return sound && spans.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() == spans.Length
                ? spans.Select(s => s with { OriginIds = s.OriginIds ?? [] }).ToArray() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
