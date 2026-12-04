using System.Globalization;
using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Workflows.VideoEvents;

/// <summary>
/// What the consumers of a <c>VideoAnalyze</c> output that check ids need from a receipt run. A receipt has no ids, so a Receipt
/// step also writes <c>meta.receipt</c>: the ids the full view would have offered, as ranges (shots, silences, transcript rows)
/// and short lists, plus the sources. <see cref="Normalize"/> turns an output carrying it into an envelope whose <c>view</c> has
/// the rows those consumers read (<c>id</c>, <c>src</c>, <c>clipId</c>), so a room, the interleave guard and the id checks work
/// on a receipt exactly as they do on the full view. The receipt a model reads is unchanged: this lives in meta.
/// </summary>
public static class ReceiptOffers
{
    /// <summary>The meta key.</summary>
    public const string MetaKey = "receipt";

    /// <summary>The offered ids of an analysis, as the meta node.</summary>
    public static JsonObject Build(VideoAnalysisArtifact artifact)
    {
        JsonArray ranges = [];
        AddRanges(ranges, "shots", VideoAnalysisReader.OfferedShots(artifact).Select(s => (s.Id, s.SourceIndex)));
        HashSet<string> offered = new(artifact.OfferedIds ?? [], StringComparer.Ordinal);
        AddRanges(ranges, "silences", artifact.SilenceSpans.Where(s => offered.Contains(s.Id)).Select(s => (s.Id, s.SourceIndex)));
        AddRanges(ranges, "segments", VideoAnalysisReader.OfferedSegments(artifact).Select(s => (s.Id, s.SourceIndex)));

        JsonObject node = new() { ["ranges"] = ranges };
        void List(string key, IEnumerable<string> ids)
        {
            string[] list = [.. ids];
            if (list.Length > 0)
                node[key] = new JsonArray([.. list.Select(i => (JsonNode)i)]);
        }

        List("placements", VideoAnalysisReader.OfferedPlacements(artifact).Select(p => p.Id));
        List("insertRegions", VideoAnalysisReader.OfferedInsertRegions(artifact).Select(r => r.Id));
        List("music", VideoAnalysisReader.OfferedMusic(artifact).Select(m => m.Id));
        List("sfx", VideoAnalysisReader.OfferedSfx(artifact).Select(s => s.Id));
        List("overlayMedia", VideoAnalysisReader.OfferedOverlayMedia(artifact).Select(m => m.Id));
        List("overlayWindows", VideoAnalysisReader.OfferedOverlayWindows(artifact).Select(w => w.Id));
        List("tracks", (artifact.SegmentationTracks ?? []).Select(t => t.Id));
        // The moments the full view lists (view.events): the Graphics room anchors an overlay to one of these and drops any other.
        List("events", artifact.OfferedEventIds ?? []);

        bool anyClip = (artifact.Sources ?? []).Any(s => s.ClipId is not null);
        if ((artifact.Sources?.Count ?? 0) > 1 || anyClip)
            node["sources"] = new JsonArray([.. (artifact.Sources ?? []).Select(VideoViewNodes.SourceViewNode)]);
        else if (artifact.Sources is { Count: 1 } one && one[0].IsComposition)
            node["compositionOnly"] = true;
        node["multiSource"] = (artifact.Sources?.Count ?? 0) > 1;
        return node;
    }

    private static void AddRanges(JsonArray target, string kind, IEnumerable<(string Id, int Src)> ids)
    {
        foreach (IGrouping<int, (string Id, int Src)> source in ids.GroupBy(x => x.Src).OrderBy(g => g.Key))
        {
            List<(int N, string Id)> ordered = [.. source.Select(x => (VideoEventOutline.IdNumber(x.Id), x.Id)).OrderBy(x => x.Item1).ThenBy(x => x.Id, StringComparer.Ordinal)];
            int from = 0;
            for (int i = 1; i <= ordered.Count; i++)
            {
                if (i < ordered.Count && ordered[i].N != int.MaxValue && ordered[i - 1].N != int.MaxValue && ordered[i].N == ordered[i - 1].N + 1)
                    continue;
                target.Add(new JsonObject
                {
                    ["kind"] = kind,
                    ["src"] = source.Key,
                    ["ids"] = ordered[from].Id == ordered[i - 1].Id ? ordered[from].Id : ordered[from].Id + "-" + ordered[i - 1].Id
                });
                from = i;
            }
        }
    }

    /// <summary>
    /// <paramref name="output"/> without <c>meta.receipt</c>, for an agent's input: that node holds the sources' raw names and
    /// lengths in seconds, which only the code that checks ids needs. The very same string when the output has no such node, and
    /// for any output that cannot be read as JSON; it never throws.
    /// </summary>
    public static string WithoutOffers(string output)
    {
        if (string.IsNullOrEmpty(output) || !output.Contains("\"receipt\"", StringComparison.Ordinal))
            return output;
        try
        {
            if (JsonNode.Parse(output) is JsonObject root && root["meta"] is JsonObject meta && meta.Remove(MetaKey))
                return root.ToJsonString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not JSON, or JSON the parser refuses (a repeated key throws ArgumentException): left exactly as it is. This runs on
            // every output on its way into a prompt, so it must never throw.
        }

        return output;
    }

    /// <summary>True when the output envelope is a receipt that carries its offered ids.</summary>
    public static bool IsReceiptEnvelope(JsonNode? root) => root?["meta"]?[MetaKey] is JsonObject;

    /// <summary>
    /// <paramref name="root"/> unchanged unless it is a receipt envelope; then a copy whose <c>view</c> holds the offered rows.
    /// Never throws: a malformed meta node contributes nothing.
    /// </summary>
    public static JsonNode? Normalize(JsonNode? root)
    {
        if (root is not JsonObject envelope || envelope["meta"]?[MetaKey] is not JsonObject offers)
            return root;
        bool multi = offers["multiSource"] is JsonValue m && m.TryGetValue(out bool isMulti) && isMulti;
        JsonArray shots = [], silences = [], segments = [];
        try
        {
            if (offers["ranges"] is JsonArray ranges)
            {
                foreach (JsonNode? range in ranges)
                {
                    string? kind = range?["kind"]?.GetValue<string>();
                    string? ids = range?["ids"]?.GetValue<string>();
                    int src = range?["src"]?.GetValue<int>() ?? 0;
                    if (kind is null || ids is null)
                        continue;
                    JsonArray target = kind == "shots" ? shots : kind == "silences" ? silences : segments;
                    foreach (string id in Expand(ids))
                    {
                        JsonObject row = new() { ["id"] = id };
                        if (multi)
                            row["src"] = src;
                        target.Add(row);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            // A malformed range node: keep what was read before it.
        }

        JsonObject view = new() { ["shots"] = shots, ["silences"] = silences, ["segments"] = segments };
        JsonArray Rows(string key) => offers[key] is JsonArray a ? new JsonArray([.. a.Select(i => (JsonNode)new JsonObject { ["id"] = i?.DeepClone() })]) : [];
        if (Rows("placements") is { Count: > 0 } placements) view["placements"] = placements;
        if (Rows("insertRegions") is { Count: > 0 } regions) view["insertRegions"] = regions;
        if (Rows("music") is { Count: > 0 } music) view["musicTracks"] = music;
        if (Rows("sfx") is { Count: > 0 } sfx) view["sfxClips"] = sfx;
        if (Rows("overlayMedia") is { Count: > 0 } media) view["overlayMedia"] = media;
        if (Rows("overlayWindows") is { Count: > 0 } windows) view["overlayWindows"] = windows;
        if (Rows("tracks") is { Count: > 0 } tracks) view["segmentationTracks"] = tracks;
        if (Rows("events") is { Count: > 0 } events) view["events"] = events;
        if (offers["sources"] is JsonArray sources)
            view["sources"] = sources.DeepClone();
        if (offers["compositionOnly"] is not null)
            view["media"] = new JsonObject { ["composition"] = true };

        JsonObject copy = new() { ["view"] = view };
        foreach (KeyValuePair<string, JsonNode?> property in envelope)
        {
            if (property.Key != "view")
                copy[property.Key] = property.Value?.DeepClone();
        }

        return copy;
    }

    private static IEnumerable<string> Expand(string ids)
    {
        int dash = ids.IndexOf('-', StringComparison.Ordinal);
        if (dash < 0)
        {
            yield return ids;
            yield break;
        }

        string from = ids[..dash], to = ids[(dash + 1)..];
        int a = VideoEventOutline.IdNumber(from), b = VideoEventOutline.IdNumber(to);
        if (a == int.MaxValue || b == int.MaxValue || b < a || b - a > OutlineViewIds.MaxExpandedIds)
        {
            yield return from;
            yield return to;
            yield break;
        }

        for (int n = a; n <= b; n++)
            yield return from[0].ToString() + n.ToString(CultureInfo.InvariantCulture);
    }
}
