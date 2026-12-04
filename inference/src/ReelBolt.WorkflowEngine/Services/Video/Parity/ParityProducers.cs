using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Services.Video.Quality;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Parity;

/// <summary>A drop as exported for the report: the item key, the reason, and the translator family that recorded it (null when the fold did not know).</summary>
public sealed record ParityDrop(string Id, TimelineDropReason Reason, string? Family);

/// <summary>
/// The render film's cut-quality facts. <paramref name="Measured"/> names the finding kinds the producer actually measured; a kind that is not
/// listed is "not measured" (null count, which fails its check), however few findings there are.
/// </summary>
public sealed record ParityQualityReport(IReadOnlyList<string> Measured, IReadOnlyList<QualityFinding> Findings)
{
    /// <summary>The count of <paramref name="kind"/> findings, or null when the producer did not measure that kind.</summary>
    public int? Count(string kind) => Measured.Contains(kind, StringComparer.Ordinal) ? Findings.Count(f => f.Kind == kind) : null;
}

/// <summary>One kept span of the compile, in source seconds on its source's own clock.</summary>
public sealed record ParityKeptSpan(int SourceIndex, double StartSec, double EndSec);

/// <summary>
/// Produces the report's side inputs from what a run already holds: <c>&lt;edition&gt;.plan.json</c> (the SFX cues the compile applied),
/// <c>&lt;edition&gt;.drops.json</c> (the shadow fold's drops, with the family that recorded each) and
/// <c>&lt;edition&gt;.render.quality.json</c> (cut_inside_sentence and cut_mid_word from the kept spans against the transcript words).
/// Pure functions plus file writers; used by the corpus tooling and the tests; nothing on a customer path calls them.
/// </summary>
public static class ParityProducers
{
    public const string CutMidWord = "cut_mid_word";
    public const string CutInsideSentence = "cut_inside_sentence";
    private const double EdgeEpsilonSec = 0.005;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The cues the compile applied (resolved SFX cues, at their output start) as the plan the measurer pairs against. Cue ids are
    /// "{sfxId}@{anchorId}" with "#n" appended for a repeat. The continuous music bed has no onset, so it is not a cue.
    /// </summary>
    public static CheckRunPlan PlanFromInputs(ShadowTimelineInputs inputs, IReadOnlyList<string>? acceptedApproximations = null)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var cues = new List<CheckPlannedCue>();
        foreach (var c in inputs.Sfx ?? [])
        {
            string baseId = $"{c.SfxId}@{c.AnchorId}";
            int n = seen.TryGetValue(baseId, out int k) ? k + 1 : 1;
            seen[baseId] = n;
            cues.Add(new CheckPlannedCue(n == 1 ? baseId : $"{baseId}#{n}", c.OutputStartSec, c.LocalPath));
        }
        return new CheckRunPlan(cues, acceptedApproximations ?? []);
    }

    /// <summary>The drops with their families. A drop whose family the outcome did not record is exported with a null family.</summary>
    public static IReadOnlyList<ParityDrop> DropsFromOutcome(ShadowTimelineOutcome outcome)
    {
        var families = (outcome.FamilyDrops ?? []).GroupBy(f => (f.Drop.Id, f.Drop.Reason)).ToDictionary(g => g.Key, g => g.First().Family);
        return [.. outcome.Dropped.Select(d => new ParityDrop(d.Id, d.Reason, families.TryGetValue((d.Id, d.Reason), out var f) ? f : null))];
    }

    /// <summary>
    /// The render film's cut-quality findings. cut_inside_sentence: a span edge inside a sentence or clause, by the same rule S46 uses
    /// (<see cref="SentenceBoundaries.Widen"/> would move it). cut_mid_word: a span edge strictly inside a transcript word.
    /// A source with no words has no speech to cut and gives no finding.
    /// </summary>
    internal static IReadOnlyList<QualityFinding> CutFindings(
        IReadOnlyList<ParityKeptSpan> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SentenceWord>> wordsBySource,
        IReadOnlyDictionary<int, IReadOnlyList<SentenceSilence>>? silencesBySource = null,
        IReadOnlyDictionary<int, double>? durationsBySource = null)
    {
        var findings = new List<QualityFinding>();
        foreach (var span in spans)
        {
            if (!wordsBySource.TryGetValue(span.SourceIndex, out var words) || words.Count == 0)
            {
                continue;
            }
            IReadOnlyList<SentenceSilence>? silences = null;
            silencesBySource?.TryGetValue(span.SourceIndex, out silences);
            double duration = durationsBySource is not null && durationsBySource.TryGetValue(span.SourceIndex, out double d) ? d : words.Max(w => w.EndSec);
            var units = SentenceBoundaries.Resolve(words, silences, duration);
            var (ws, we) = SentenceBoundaries.Widen(units, span.StartSec, span.EndSec);
            if (ws < span.StartSec - EdgeEpsilonSec || we > span.EndSec + EdgeEpsilonSec)
            {
                findings.Add(new QualityFinding(CutInsideSentence, "high", span.StartSec, span.EndSec, null, null,
                    $"source {span.SourceIndex} span {span.StartSec:0.###}-{span.EndSec:0.###} starts or ends inside a sentence or clause"));
            }
            foreach (double edge in new[] { span.StartSec, span.EndSec })
            {
                var word = words.FirstOrDefault(w => edge > w.StartSec + EdgeEpsilonSec && edge < w.EndSec - EdgeEpsilonSec);
                if (word.EndSec > word.StartSec)
                {
                    findings.Add(new QualityFinding(CutMidWord, "high", edge, edge, null, null,
                        $"source {span.SourceIndex} cut at {edge:0.###} is inside the word '{word.Text}' ({word.StartSec:0.###}-{word.EndSec:0.###})"));
                }
            }
        }
        return findings;
    }

    public static void WritePlan(string dir, string edition, CheckRunPlan plan) => Write(dir, edition, "plan.json", plan);

    public static void WriteDrops(string dir, string edition, IReadOnlyList<ParityDrop> drops) => Write(dir, edition, "drops.json", drops);

    /// <summary>
    /// The quality report of a render film: both kinds are listed as measured only when the transcript words of EVERY kept span's source were
    /// supplied (an empty list means "no speech in that source"). A missing source makes the report measure nothing, so the check fails.
    /// </summary>
    public static ParityQualityReport CutQuality(
        IReadOnlyList<ParityKeptSpan> spans,
        IReadOnlyDictionary<int, IReadOnlyList<SentenceWord>> wordsBySource,
        IReadOnlyDictionary<int, IReadOnlyList<SentenceSilence>>? silencesBySource = null,
        IReadOnlyDictionary<int, double>? durationsBySource = null)
    {
        if (spans.Count == 0 || spans.Any(s => !wordsBySource.ContainsKey(s.SourceIndex)))
        {
            return new ParityQualityReport([], []);
        }
        return new ParityQualityReport([CutInsideSentence, CutMidWord], CutFindings(spans, wordsBySource, silencesBySource, durationsBySource));
    }

    public static void WriteQuality(string dir, string edition, ParityQualityReport report) => Write(dir, edition, "render.quality.json", report);

    private static void Write<T>(string dir, string edition, string suffix, T value)
    {
        if (string.IsNullOrEmpty(edition) || edition.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')) || edition.StartsWith('.'))
        {
            throw new ArgumentException("edition must be letters, digits, '.', '_' or '-' and not start with '.'", nameof(edition));
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{edition}.{suffix}"), JsonSerializer.Serialize(value, Json));
    }
}
