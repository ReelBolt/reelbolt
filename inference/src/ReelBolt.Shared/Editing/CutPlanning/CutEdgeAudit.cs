using System.Text.Json.Nodes;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>A cut edge (span start or end) that still lands inside a spoken token, with the named reason it was left there.</summary>
public sealed record UnsafeCutEdge(int SpanIndex, string Edge, int SourceIndex, double AtSec, string Reason);

/// <summary>
/// After the last cut-moving pass: every edge still inside a spoken word, with a closed reason, so none stays unexplained.
/// Pure and deterministic.
/// </summary>
public static class CutEdgeAudit
{
    public const string NoWordTimings = "no_word_timings";
    public const string WordLongerThanMax = "word_longer_than_max";
    public const string ForcedMinSegment = "forced_min_segment";
    public const string Unexplained = "unexplained";

    public static IReadOnlyList<UnsafeCutEdge> InsideSpeech(
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        IReadOnlyList<SpeechToken> wordTokens,
        IReadOnlyList<SpeechToken> segmentOnlyTokens,
        IReadOnlySet<int> skipSources,
        double minSegmentSec = 0)
    {
        const double eps = 1e-3;
        // Tokens by source, in time order: one index, then a binary search per edge instead of a scan of every token.
        Dictionary<int, SpeechToken[]> words = wordTokens.GroupBy(t => t.SourceIndex).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Start).ToArray());
        Dictionary<int, SpeechToken[]> segments = segmentOnlyTokens.GroupBy(t => t.SourceIndex).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Start).ToArray());

        static SpeechToken? Containing(SpeechToken[]? tokens, double t)
        {
            if (tokens is null) return null;
            int lo = 0, hi = tokens.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (tokens[mid].Start + 1e-3 < t) { found = mid; lo = mid + 1; } else hi = mid - 1;
            }

            // Tokens may overlap a little: look back a few for one that still covers t.
            for (int k = found; k >= 0 && k > found - 8; k--)
                if (t < tokens[k].End - 1e-3) return tokens[k];
            return null;
        }

        var found = new List<UnsafeCutEdge>();
        for (int i = 0; i < spans.Count; i++)
        {
            if (skipSources.Contains(spans[i].SourceIndex)) continue;
            foreach ((string edge, double t) in new[] { ("start", spans[i].Start), ("end", spans[i].End) })
            {
                string reason;
                if (Containing(words.GetValueOrDefault(spans[i].SourceIndex), t) is { } w)
                {
                    if (w.End - w.Start > SpeechSafeCuts.MaxWordSec) reason = WordLongerThanMax;
                    else if (minSegmentSec > 0 && spans[i].End - spans[i].Start <= minSegmentSec + eps) reason = ForcedMinSegment;
                    else reason = Unexplained;
                }
                else if (Containing(segments.GetValueOrDefault(spans[i].SourceIndex), t) is not null)
                    reason = NoWordTimings;
                else
                    continue;
                found.Add(new UnsafeCutEdge(i, edge, spans[i].SourceIndex, t, reason));
            }
        }

        return found;
    }

    public static JsonObject ToNode(IReadOnlyList<UnsafeCutEdge> edges)
    {
        var list = new JsonArray();
        foreach (UnsafeCutEdge e in edges)
            list.Add(new JsonObject { ["span"] = e.SpanIndex, ["edge"] = e.Edge, ["source"] = e.SourceIndex, ["atSec"] = Math.Round(e.AtSec, 3), ["reason"] = e.Reason });
        return new JsonObject { ["count"] = edges.Count, ["edges"] = list };
    }
}
