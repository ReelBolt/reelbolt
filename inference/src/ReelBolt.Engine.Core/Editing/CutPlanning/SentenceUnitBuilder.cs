using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing.CutPlanning;

/// <summary>
/// Builds the speech units of each source from a loaded analysis artifact: from the artifact's words when it has them,
/// else from its transcript segments split at measured pauses. Pure: it reads no storage and does no I/O.
/// </summary>
public static class SentenceUnitBuilder
{
    public const string UnitSourceWords = "words";
    public const string UnitSourceSegmentsAndPauses = "segments+pauses";
    public const string UnitSourceSegmentWords = "segment_words";
    public const string UnitSourceNone = "none";

    private static bool IsSingleToken(string? text) => !string.IsNullOrWhiteSpace(text) && !text.Trim().Contains(' ');

    private static VideoAnalysisMedia GetSourceMedia(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.Media ?? artifact.Media;

    /// <summary>
    /// The speech units of each source: from the artifact's words when it has them, else from its transcript segments
    /// split at measured pauses of at least <see cref="SentenceBoundaries.PauseOnlySec"/> (the provider returned no word
    /// timings). A source with no transcript, a composition or a generated clip has no units, so its spans are never touched.
    /// <paramref name="report"/>, when given, receives one entry per considered source naming where its units came from.
    /// </summary>
    public static Dictionary<int, IReadOnlyList<SpeechUnit>> Build(
        VideoAnalysisArtifact artifact, IEnumerable<int> sourceIndexes, ISet<int> skip, IDictionary<int, (string Source, string? Reason)>? report = null)
    {
        Dictionary<int, IReadOnlyList<SpeechUnit>> units = [];
        foreach (int source in sourceIndexes.Where(i => !skip.Contains(i)))
        {
            List<SentenceSilence> silences = [.. artifact.SilenceSpans.Where(s => s.SourceIndex == source).Select(s => new SentenceSilence(s.StartSec, s.EndSec))];
            List<SentenceWord> words = [.. artifact.Words.Where(w => w.SourceIndex == source).Select(w => new SentenceWord(w.StartSec, w.EndSec, w.Text ?? string.Empty))];
            string unitSource = UnitSourceWords;
            string? reason = null;
            if (words.Count == 0)
            {
                List<VideoAnalysisSegment> sourceSegments = [.. artifact.Segments.Where(sg => sg.SourceIndex == source && sg.EndSec > sg.StartSec)];
                bool singleWords = sourceSegments.Count > 0
                    && sourceSegments.Count(sg => IsSingleToken(sg.Text)) * 10 >= sourceSegments.Count * 8;
                words = singleWords
                    ? [.. sourceSegments.OrderBy(sg => sg.StartSec).Select(sg => new SentenceWord(sg.StartSec, sg.EndSec, sg.Text ?? string.Empty))]
                    : SegmentPauseTokens(sourceSegments, silences);
                if (words.Count == 0)
                {
                    if (report is not null) report[source] = (UnitSourceNone, "no_transcript");
                    continue;
                }

                unitSource = singleWords ? UnitSourceSegmentWords : UnitSourceSegmentsAndPauses;
                reason = "no_word_timings";
            }

            IReadOnlyList<SpeechUnit> resolved = SentenceBoundaries.Resolve(words, silences, GetSourceMedia(artifact, source).DurationSec);
            if (report is not null) report[source] = (resolved.Count > 0 ? unitSource : UnitSourceNone, resolved.Count > 0 ? reason : "no_usable_timings");
            if (resolved.Count > 0) units[source] = resolved;
        }

        return units;
    }

    /// <summary>
    /// Stand-ins for words when the provider gave segments only: each segment cut at the measured pauses inside it, the
    /// segment's text on its last piece so its punctuation still ends a sentence. Only the segment and silence edges are used.
    /// </summary>
    public static List<SentenceWord> SegmentPauseTokens(IEnumerable<VideoAnalysisSegment> segments, IReadOnlyList<SentenceSilence> silences)
    {
        List<SentenceWord> tokens = [];
        List<SentenceSilence> pauses = [.. silences.Where(s => s.EndSec - s.StartSec >= SentenceBoundaries.PauseOnlySec).OrderBy(s => s.StartSec)];
        foreach (VideoAnalysisSegment seg in segments.Where(sg => sg.EndSec > sg.StartSec).OrderBy(sg => sg.StartSec))
        {
            double cursor = seg.StartSec;
            foreach (SentenceSilence p in pauses.Where(p => p.EndSec > seg.StartSec && p.StartSec < seg.EndSec))
            {
                if (p.StartSec > cursor + 0.001) tokens.Add(new SentenceWord(cursor, p.StartSec, string.Empty));
                cursor = Math.Max(cursor, p.EndSec);
            }

            if (seg.EndSec > cursor) tokens.Add(new SentenceWord(cursor, seg.EndSec, seg.Text ?? string.Empty));
            else if (tokens.Count > 0 && !string.IsNullOrEmpty(seg.Text))
            {
                SentenceWord last = tokens[^1];
                tokens[^1] = last with { Text = seg.Text };
            }
        }

        return tokens;
    }

    /// <summary>Per source, where its speech units came from (words, or segments plus pauses with the reason) or why it has none; never silent.</summary>
    public static JsonObject? ToNode(IDictionary<int, (string Source, string? Reason)> report)
    {
        if (report.Count == 0) return null;
        JsonObject sources = [];
        foreach ((int index, (string source, string? reason)) in report.OrderBy(kv => kv.Key))
        {
            JsonObject entry = new() { ["unitSource"] = source };
            if (reason is not null) entry["reason"] = reason;
            sources[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = entry;
        }

        return new JsonObject { ["sources"] = sources };
    }
}
