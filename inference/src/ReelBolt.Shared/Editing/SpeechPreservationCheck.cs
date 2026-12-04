using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.Shared.Editing;

/// <summary>One transcript word of one source clip, in source time.</summary>
public sealed record SpeechWord(double StartSec, double EndSec, string Text, int SourceIndex = 0);

/// <summary>One kept program span, in source time, in program (playback) order.</summary>
public sealed record KeptSpeechSpan(double StartSec, double EndSec, int SourceIndex = 0);

/// <summary>A speech unit (S46 SentenceBoundaries: a sentence or a clause) as an inclusive word-index range into one source's word list.</summary>
public readonly record struct SentenceRange(int FirstWord, int LastWord);

/// <summary>
/// The silence analysis of one source, on that clip's own clock. Optional input: pauses make clause boundaries and
/// split a run-on stretch exactly as the shared sentence rule does for the cut planner.
/// </summary>
public readonly record struct SpeechSilence(int SourceIndex, double StartSec, double EndSec);

/// <summary>A sentence the edit kept only part of.</summary>
public sealed record IncompleteSentence(int SourceIndex, int SentenceIndex, string Text, bool StartsInside, bool EndsInside);

/// <summary>Two non-adjacent fragments that abut into one spoken sentence (program span indexes, 0-based).</summary>
public sealed record JoinedFragments(int FirstSpan, int SecondSpan, string FirstTail, string SecondHead);

/// <summary>A kept sentence that plays before one that came earlier in the same source.</summary>
public sealed record ReorderedSentence(int SourceIndex, int SentenceIndex, int PrecededBySentenceIndex);

public sealed record SpeechPreservationResult(
    int TotalSentences,
    int KeptSentences,
    int DroppedMeaningSentences,
    double DroppedMeaningShare,
    IReadOnlyList<IncompleteSentence> IncompleteSentences,
    IReadOnlyList<ReorderedSentence> Reordered,
    bool ReorderPermitted,
    IReadOnlyList<JoinedFragments> JoinedFragments,
    bool PunctuationReliable = true)
{
    /// <summary>True when the edit changes what was said: an incomplete sentence, an unpermitted reorder or a joined fragment pair.</summary>
    public bool Fails => IncompleteSentences.Count > 0 || (Reordered.Count > 0 && !ReorderPermitted) || JoinedFragments.Count > 0;

    /// <summary>The <c>speech</c> output node.</summary>
    public JsonObject ToNode()
    {
        JsonArray incomplete = new();
        foreach (IncompleteSentence s in IncompleteSentences.Take(20))
        {
            incomplete.Add(new JsonObject
            {
                ["src"] = s.SourceIndex,
                ["sentence"] = s.SentenceIndex,
                ["startsInside"] = s.StartsInside,
                ["endsInside"] = s.EndsInside
            });
        }

        JsonArray joined = new();
        foreach (JoinedFragments j in JoinedFragments.Take(20))
        {
            joined.Add(new JsonObject
            {
                ["firstSpan"] = j.FirstSpan,
                ["secondSpan"] = j.SecondSpan
            });
        }

        JsonArray reordered = new();
        foreach (ReorderedSentence r in Reordered.Take(20))
        {
            reordered.Add(new JsonObject
            {
                ["src"] = r.SourceIndex,
                ["sentence"] = r.SentenceIndex,
                ["precededBySentence"] = r.PrecededBySentenceIndex
            });
        }

        return new JsonObject
        {
            ["totalSentences"] = TotalSentences,
            ["keptSentences"] = KeptSentences,
            ["droppedMeaningSentences"] = DroppedMeaningSentences,
            ["droppedMeaningShare"] = Math.Round(DroppedMeaningShare, 3),
            ["incompleteSentences"] = incomplete,
            ["incompleteSentenceCount"] = IncompleteSentences.Count,
            ["reordered"] = reordered,
            ["reorderedCount"] = Reordered.Count,
            ["reorderPermitted"] = ReorderPermitted,
            ["joinedFragments"] = joined,
            ["joinedFragmentCount"] = JoinedFragments.Count,
            ["punctuationReliable"] = PunctuationReliable,
            ["fails"] = Fails
        };
    }

}

/// <summary>
/// "Does the edit preserve what was said": checks the kept program spans against the source transcript.
/// Pure. A word is kept when it lies inside a kept span of the same source (within EdgeToleranceSec). Facts:
/// incomplete sentences (a kept span starts or ends inside a sentence), reorders (kept sentences out of
/// source order, unless permitted), joined fragments (a span ending mid-sentence followed by a
/// non-adjacent span starting mid-sentence, which read as one new sentence) and the share of
/// meaning-bearing sentences dropped (reported, not failing).
/// </summary>
public static class SpeechPreservationCheck
{
    /// <summary>A sentence needs at least this many words to count as meaning-bearing for the dropped share.</summary>
    public const int MinMeaningWords = 3;

    /// <summary>A word that sticks out of a span by more than this (40 ms) is clipped by it, so it counts as cut, not kept.</summary>
    public const double EdgeToleranceSec = 0.04;

    /// <summary>Fewer sentence ends than one per 40 words means the transcript's punctuation cannot be trusted.</summary>
    public const double MinSentenceEndsPerWord = 1.0 / 40;

    public static SpeechPreservationResult Check(
        IReadOnlyList<SpeechWord> words,
        IReadOnlyList<KeptSpeechSpan> keptSpans,
        bool reorderPermitted = false,
        ISentenceBoundaries? boundaries = null,
        IReadOnlyList<SpeechSilence>? silences = null)
    {
        boundaries ??= new SentenceBoundariesService();
        keptSpans = MergeAbutting(keptSpans);

        // Per source: ordered words and their units (sentences and clauses, both complete places to cut).
        Dictionary<int, List<SpeechWord>> bySource = words
            .Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.EndSec > w.StartSec)
            .GroupBy(w => w.SourceIndex)
            .ToDictionary(g => g.Key, g => g.OrderBy(w => w.StartSec).ThenBy(w => w.EndSec).ToList());
        bool reliable = true;
        Dictionary<int, IReadOnlyList<SentenceRange>> sentences = [];
        Dictionary<int, int[]> sentenceOfWord = [];
        // Sentences proper (a run of units up to a Sentence-kind end), for the dropped-meaning share.
        Dictionary<int, List<(int FirstWord, int LastWord)>> trueSentences = [];
        foreach ((int src, List<SpeechWord> list) in bySource)
        {
            IReadOnlyList<SpeechUnit> units = boundaries.Resolve(
                list.Select(w => new SentenceWord(w.StartSec, w.EndSec, w.Text)).ToList(),
                silences?.Where(x => x.SourceIndex == src).Select(x => new SentenceSilence(x.StartSec, x.EndSec)).ToList(),
                list[^1].EndSec);
            // Reliability only asks whether the transcript carries terminal marks at all; where the units split is S46's rule.
            int sentenceEnds = list.Count(w => HasTerminalMark(w.Text));
            if (units.Count == 0 || sentenceEnds < Math.Max(1, list.Count * MinSentenceEndsPerWord))
            {
                reliable = false;
                continue;
            }

            int[] map = new int[list.Count];
            Array.Fill(map, -1);
            List<SentenceRange> ranges = [];
            List<(int, int)> whole = [];
            int runFirst = -1;
            foreach (SpeechUnit u in units)
            {
                int first = -1, last = -1;
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].StartSec >= u.StartSec - EdgeToleranceSec && list[i].EndSec <= u.EndSec + EdgeToleranceSec)
                    {
                        if (first < 0)
                            first = i;
                        last = i;
                        map[i] = ranges.Count;
                    }
                }

                if (first < 0)
                    continue;
                ranges.Add(new SentenceRange(first, last));
                if (runFirst < 0)
                    runFirst = first;
                if (u.EndKind == SentenceUnitKind.Sentence)
                {
                    whole.Add((runFirst, last));
                    runFirst = -1;
                }
            }

            if (runFirst >= 0 && ranges.Count > 0)
                whole.Add((runFirst, ranges[^1].LastWord));

            if (ranges.Count == 0)
            {
                reliable = false;
                continue;
            }

            // A word that lies in no unit (overlapping speakers: it starts before a sentence's last word and ends after it)
            // joins the unit nearest to it in time, so no word ever has "no sentence" and nothing indexes -1.
            if (map.Any(m => m < 0))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (map[i] >= 0)
                        continue;
                    double mid = (list[i].StartSec + list[i].EndSec) / 2;
                    int best = 0;
                    double bestDistance = double.MaxValue;
                    for (int u = 0; u < ranges.Count; u++)
                    {
                        double d = Math.Abs(mid - (list[ranges[u].FirstWord].StartSec + list[ranges[u].LastWord].EndSec) / 2);
                        if (d < bestDistance)
                        {
                            bestDistance = d;
                            best = u;
                        }
                    }

                    map[i] = best;
                    ranges[best] = new SentenceRange(Math.Min(ranges[best].FirstWord, i), Math.Max(ranges[best].LastWord, i));
                }
            }
            sentences[src] = ranges;
            sentenceOfWord[src] = map;
            trueSentences[src] = whole;
        }

        // Per kept span: the kept word index range (first, last) per source, or null when it holds no word.
        var spanWords = new List<(int Src, int First, int Last)?>();
        var keptWordCount = new Dictionary<(int Src, int Sentence), int>();
        foreach (KeptSpeechSpan span in keptSpans)
        {
            if (!sentences.ContainsKey(span.SourceIndex))
            {
                spanWords.Add(null);
                continue;
            }

            List<SpeechWord> list = bySource[span.SourceIndex];
            int first = -1, last = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].StartSec < span.StartSec - EdgeToleranceSec || list[i].EndSec > span.EndSec + EdgeToleranceSec)
                    continue;
                if (first < 0)
                    first = i;
                last = i;
                int sent = sentenceOfWord[span.SourceIndex][i];
                if (sent >= 0)
                {
                    var key = (span.SourceIndex, sent);
                    keptWordCount[key] = keptWordCount.GetValueOrDefault(key) + 1;
                }
            }

            spanWords.Add(first < 0 ? null : (span.SourceIndex, first, last));
        }

        // Spans that continue each other word for word (same source, next word follows) are one stretch of speech.
        for (int k = spanWords.Count - 1; k > 0; k--)
        {
            if (spanWords[k] is { } cur && spanWords[k - 1] is { } before && before.Src == cur.Src && cur.First == before.Last + 1)
            {
                spanWords[k - 1] = (before.Src, before.First, cur.Last);
                spanWords.RemoveAt(k);
            }
        }

        // Incomplete: a span edge that sits inside a sentence.
        var incomplete = new Dictionary<(int Src, int Sentence), (bool Starts, bool Ends)>();
        for (int k = 0; k < spanWords.Count; k++)
        {
            if (spanWords[k] is not { } sw)
                continue;
            SentenceRange head = sentences[sw.Src][sentenceOfWord[sw.Src][sw.First]];
            SentenceRange tail = sentences[sw.Src][sentenceOfWord[sw.Src][sw.Last]];
            bool startsInside = sw.First > head.FirstWord;
            bool endsInside = sw.Last < tail.LastWord;
            if (startsInside)
                Mark((sw.Src, sentenceOfWord[sw.Src][sw.First]), starts: true);
            if (endsInside)
                Mark((sw.Src, sentenceOfWord[sw.Src][sw.Last]), starts: false);
        }

        void Mark((int Src, int Sentence) key, bool starts)
        {
            incomplete.TryGetValue(key, out (bool Starts, bool Ends) cur);
            incomplete[key] = starts ? (true, cur.Ends) : (cur.Starts, true);
        }

        // A sentence kept in full across several spans (a pause cut out of its middle) is still its own words,
        // so only the edge rule above defines incompleteness.
        List<IncompleteSentence> incompleteList = incomplete
            .OrderBy(e => e.Key.Src).ThenBy(e => e.Key.Sentence)
            .Select(e => new IncompleteSentence(
                e.Key.Src, e.Key.Sentence, SentenceText(bySource[e.Key.Src], sentences[e.Key.Src][e.Key.Sentence]), e.Value.Starts, e.Value.Ends))
            .ToList();

        // Joined fragments: span k ends mid-sentence, the next span with words starts mid-sentence, not adjacent.
        List<JoinedFragments> joined = [];
        int prev = -1;
        for (int k = 0; k < spanWords.Count; k++)
        {
            if (spanWords[k] is not { } cur)
                continue;
            if (prev >= 0 && spanWords[prev] is { } p)
            {
                SentenceRange pTail = sentences[p.Src][sentenceOfWord[p.Src][p.Last]];
                SentenceRange cHead = sentences[cur.Src][sentenceOfWord[cur.Src][cur.First]];
                bool endsMid = p.Last < pTail.LastWord;
                bool startsMid = cur.First > cHead.FirstWord;
                bool adjacent = p.Src == cur.Src && cur.First == p.Last + 1;
                if (endsMid && startsMid && !adjacent)
                {
                    List<SpeechWord> pl = bySource[p.Src], cl = bySource[cur.Src];
                    joined.Add(new JoinedFragments(
                        prev, k,
                        string.Join(' ', pl.Skip(Math.Max(pTail.FirstWord, p.Last - 5)).Take(Math.Min(6, p.Last - pTail.FirstWord + 1)).Select(w => w.Text)),
                        string.Join(' ', cl.Skip(cur.First).Take(Math.Min(6, cHead.LastWord - cur.First + 1)).Select(w => w.Text))));
                }
            }

            prev = k;
        }

        // Reorder: kept sentences, in program order, that go backwards within one source.
        List<ReorderedSentence> reordered = [];
        Dictionary<int, int> highest = [];
        foreach ((int Src, int First, int Last)? sw in spanWords)
        {
            if (sw is not { } s)
                continue;
            for (int i = s.First; i <= s.Last; i++)
            {
                int sent = sentenceOfWord[s.Src][i];
                if (sent < 0)
                    continue;
                if (highest.TryGetValue(s.Src, out int h) && sent < h)
                {
                    if (!reordered.Any(r => r.SourceIndex == s.Src && r.SentenceIndex == sent))
                        reordered.Add(new ReorderedSentence(s.Src, sent, h));
                }
                else
                {
                    highest[s.Src] = sent;
                }
            }
        }

        // Dropped meaning share: sentences with no kept word, among those with enough words to carry meaning.
        int total = 0, kept = 0, meaning = 0, droppedMeaning = 0;
        foreach ((int src, List<(int FirstWord, int LastWord)> whole) in trueSentences)
        {
            foreach ((int firstWord, int lastWord) in whole)
            {
                total++;
                bool isKept = false;
                for (int i = firstWord; i <= lastWord && !isKept; i++)
                {
                    int unit = sentenceOfWord[src][i];
                    isKept = unit >= 0 && keptWordCount.ContainsKey((src, unit));
                }

                if (isKept)
                    kept++;
                if (lastWord - firstWord + 1 >= MinMeaningWords)
                {
                    meaning++;
                    if (!isKept)
                        droppedMeaning++;
                }
            }
        }

        return new SpeechPreservationResult(
            total, kept, droppedMeaning, meaning == 0 ? 0 : (double)droppedMeaning / meaning,
            incompleteList, reordered, reorderPermitted, joined, reliable);
    }

    /// <summary>
    /// Spans that abut in source time (same source, next start within <see cref="EdgeToleranceSec"/> of this end, in program
    /// order) are one stretch of speech: a split at a shot start must not clip a word that straddles it.
    /// </summary>
    private static bool HasTerminalMark(string text)
    {
        string t = text.TrimEnd().TrimEnd('"', '\'', '”', '’', '»', ')', ']');
        return t.Length > 0 && (t[^1] is '.' or '!' or '?' or '…');
    }

    private static IReadOnlyList<KeptSpeechSpan> MergeAbutting(IReadOnlyList<KeptSpeechSpan> spans)
    {
        List<KeptSpeechSpan> merged = [];
        foreach (KeptSpeechSpan span in spans)
        {
            if (merged.Count > 0
                && merged[^1] is { } last
                && last.SourceIndex == span.SourceIndex
                && span.StartSec >= last.EndSec - EdgeToleranceSec
                && span.StartSec <= last.EndSec + EdgeToleranceSec)
            {
                merged[^1] = last with { EndSec = Math.Max(last.EndSec, span.EndSec) };
            }
            else
            {
                merged.Add(span);
            }
        }

        return merged;
    }

    private static string SentenceText(List<SpeechWord> list, SentenceRange r) =>
        string.Join(' ', list.Skip(r.FirstWord).Take(r.LastWord - r.FirstWord + 1).Select(w => w.Text));
}
