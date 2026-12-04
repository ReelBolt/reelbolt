using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Developer-only: re-plans the target-length fit of exported run bundles twice (the old tail fit, and <see cref="UnitLengthFit"/>)
/// and writes each as a bundle copy whose edl.segments are the planned spans, for tools/cut-audit to read. Does nothing unless
/// REELBOLT_REPLAN_BUNDLES (the bundle directory) and REELBOLT_REPLAN_OUT (an output directory) are both set.
/// The spans are rebuilt from the editor's keep list (merged when they touch); the later passes are not replayed, so the numbers
/// compare the two fits, not a whole compile.
/// </summary>
public class UnitLengthFitReplanHarness
{
    /// <summary>A fact that shows as Skipped, not passed, unless both replan environment variables are set.</summary>
    public sealed class ReplanFactAttribute : FactAttribute
    {
        public ReplanFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REELBOLT_REPLAN_BUNDLES")) || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REELBOLT_REPLAN_OUT")))
                Skip = "dev-only: set REELBOLT_REPLAN_BUNDLES and REELBOLT_REPLAN_OUT to run";
        }
    }

    [Theory]
    [InlineData("G06", true)]
    [InlineData("run-1.v2_a", true)]
    [InlineData("../../x", false)]
    [InlineData("/etc/x", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("", false)]
    [InlineData("a b", false)]
    public void Film_names_follow_the_audits_safe_name_rule(string name, bool safe) => Assert.Equal(safe, IsSafeName(name));

    [Fact]
    public void An_output_path_outside_the_output_directory_is_refused()
    {
        string dir = Path.Combine(Path.GetTempPath(), "replan-out-test");
        Assert.StartsWith(Path.GetFullPath(dir), SafeOutputPath(dir, "after", "G06.bundle.json"));
        Assert.Throws<InvalidOperationException>(() => SafeOutputPath(dir, "after", "../../x.json"));
    }

    [ReplanFact]
    public void Replan_bundles_with_the_old_and_the_unit_fit()
    {
        string bundles = Environment.GetEnvironmentVariable("REELBOLT_REPLAN_BUNDLES")!;
        string outDir = Environment.GetEnvironmentVariable("REELBOLT_REPLAN_OUT")!;

        var summary = new JsonObject();
        foreach (string file in Directory.GetFiles(bundles, "*.bundle.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            JsonNode root = JsonNode.Parse(File.ReadAllText(file))!;
            string film = root["film"]!.GetValue<string>();
            if (!IsSafeName(film)) throw new InvalidOperationException($"bundle film '{film}' is not a safe file name");
            VideoAnalysisArtifact? artifact = root["analysis"].Deserialize<VideoAnalysisArtifact>(VideoCompileStepExecutor.ArtifactJsonOptions);
            double target = root["compileOutput"]?["length"]?["targetSec"]?.GetValue<double>() ?? 0;
            if (artifact is null || target <= 0 || root["editorKeep"] is not JsonArray keep) continue;

            var times = new Dictionary<string, (double Start, double End, int Source)>();
            foreach (var sh in artifact.Shots) times[sh.Id] = (sh.StartSec, sh.EndSec, sh.SourceIndex);
            foreach (var sg in artifact.Segments) times[sg.Id] = (sg.StartSec, sg.EndSec, sg.SourceIndex);
            foreach (var w in artifact.Words) times[w.Id] = (w.StartSec, w.EndSec, w.SourceIndex);

            var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>();
            var keepRanges = new Dictionary<string, (double Start, double End, int SourceIndex)>();
            foreach (JsonNode? k in keep)
            {
                string? from = k?["fromId"]?.GetValue<string>(), to = k?["toId"]?.GetValue<string>();
                if (from is null || to is null || !times.TryGetValue(from, out var a) || !times.TryGetValue(to, out var b)) continue;
                double start = Math.Min(a.Start, b.Start), end = Math.Max(a.End, b.End);
                keepRanges[from] = (start, end, a.Source);
                if (spans.Count > 0 && spans[^1].SourceIndex == a.Source && start <= spans[^1].End + 0.05 && end >= spans[^1].Start)
                    spans[^1] = (spans[^1].Start, Math.Max(spans[^1].End, end), a.Source, [.. spans[^1].OriginIds, from]);
                else
                    spans.Add((start, end, a.Source, [from]));
            }

            if (spans.Count == 0) continue;
            var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, spans.Select(s => s.SourceIndex).Distinct(), new HashSet<int>());
            List<double> before = spans.Select(s => s.End - s.Start).ToList();

            List<double> plain = TargetLengthPlanner.Plan(before, null, target);
            var oldSpans = spans.Select((s, i) => (Start: s.Start, End: s.Start + plain[i], SourceIndex: s.SourceIndex, OriginIds: s.OriginIds)).ToList();
            (var newSpans, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, target, keepRanges);
            var durations = spans.Select(s => s.SourceIndex).Distinct().ToDictionary(i => i, i => artifact.Media is { } && artifact.Sources is { Count: > 0 } src && src.FirstOrDefault(x => x.SourceIndex == i) is { } si ? si.Media.DurationSec : 0);
            oldSpans = Replay(artifact, oldSpans, units, durations, target);
            newSpans = Replay(artifact, newSpans, units, durations, target);
            var inWord = new JsonObject
            {
                ["before"] = new JsonArray(InWordEdges(artifact, oldSpans).Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
                ["after"] = new JsonArray(InWordEdges(artifact, newSpans).Select(e => (JsonNode?)JsonValue.Create(e)).ToArray())
            };

            var filmSummary = new JsonObject { ["targetSec"] = target, ["editedSec"] = Math.Round(before.Sum(), 3), ["edgesInsideAWord"] = inWord };
            filmSummary["fitStage"] = new JsonObject
            {
                ["overrunSec"] = Math.Round(report.OverrunSec, 3),
                ["overrunCapSec"] = Math.Round(report.OverrunCapSec, 3),
                ["underrunSec"] = Math.Round(report.UnderrunSec, 3),
                ["reasons"] = new JsonObject(report.Spans.GroupBy(r => r.Reason).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())))
            };
            foreach ((string label, List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> planned) in new[] { ("before", oldSpans), ("after", newSpans) })
            {
                Directory.CreateDirectory(Path.Combine(outDir, label));
                JsonNode copy = JsonNode.Parse(root.ToJsonString())!;
                var segs = new JsonArray();
                for (int i = 0; i < planned.Count; i++)
                    segs.Add(new JsonObject
                    {
                        ["index"] = i,
                        ["requestedStartSec"] = planned[i].Start,
                        ["requestedEndSec"] = planned[i].End,
                        ["snappedStartSec"] = planned[i].Start,
                        ["snappedEndSec"] = planned[i].End,
                        ["sourceIndex"] = planned[i].SourceIndex
                    });
                copy["edl"]!["segments"] = segs;
                copy["edl"]!["totalOutputSeconds"] = Math.Round(planned.Sum(s => s.End - s.Start), 3);
                copy["timeline"] = null;
                File.WriteAllText(SafeOutputPath(outDir, label, film + ".bundle.json"), copy.ToJsonString());
                double total = planned.Sum(s => s.End - s.Start);
                filmSummary[label] = new JsonObject
                {
                    ["outputSec"] = Math.Round(total, 3),
                    ["overrunSec"] = Math.Round(Math.Max(0, total - target), 3),
                    ["spansDropped"] = spans.Count - planned.Count,
                    ["spansUnder1s"] = planned.Count(s => s.End - s.Start < 1.0 - 1e-6),
                    ["keepsWithoutFootage"] = UnitLengthFit.KeepsWithoutFootage(spans, planned, keepRanges).Count,
                    ["spansUnderHalf"] = planned.Where((s, i) => i < before.Count && (s.End - s.Start) < before[i] * 0.5 - 1e-6).Count()
                };
            }

            summary[film] = filmSummary;
        }

        File.WriteAllText(Path.Combine(outDir, "summary.json"), summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>The same rule as tools/cut-audit safe_name: letters, digits, dot, underscore, hyphen; never "." or "..".</summary>
    internal static bool IsSafeName(string name) =>
        name.Length > 0 && name != "." && name != ".." && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>The output path under <paramref name="outDir"/>, refused if it resolves anywhere else.</summary>
    internal static string SafeOutputPath(string outDir, string label, string fileName)
    {
        string root = Path.GetFullPath(outDir) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(outDir, label, fileName));
        if (!full.StartsWith(root, StringComparison.Ordinal)) throw new InvalidOperationException("output path escapes the output directory");
        return full;
    }

    private static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> Replay(
        VideoAnalysisArtifact artifact,
        List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans,
        Dictionary<int, IReadOnlyList<SpeechUnit>> units, Dictionary<int, double> durations, double target)
    {
        (var cut, _) = SentenceCuts.Apply(spans, units, durations);
        var tokens = artifact.Words.Select(w => new SpeechToken(w.StartSec, w.EndSec, w.SourceIndex)).ToList();
        var wordSources = tokens.Select(t => t.SourceIndex).ToHashSet();
        tokens.AddRange(artifact.Segments.Where(sg => !wordSources.Contains(sg.SourceIndex)).Select(sg => new SpeechToken(sg.StartSec, sg.EndSec, sg.SourceIndex)));
        (var safe, _) = SpeechSafeCuts.Apply(
            cut, tokens, artifact.SilenceSpans.Select(sl => new SilenceInterval(sl.StartSec, sl.EndSec, sl.SourceIndex)).ToList(),
            durations, new HashSet<int>(), 0.25, target);
        return safe;
    }

    /// <summary>Every edge strictly inside a word timing, with the named reason it was left there.</summary>
    private static List<string> InWordEdges(VideoAnalysisArtifact artifact, List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans)
    {
        var found = new List<string>();
        for (int i = 0; i < spans.Count; i++)
            foreach ((string edge, double t) in new[] { ("start", spans[i].Start), ("end", spans[i].End) })
                foreach (var w in artifact.Words.Where(w => w.SourceIndex == spans[i].SourceIndex && w.StartSec + 0.001 < t && t < w.EndSec - 0.001))
                {
                    string reason = w.EndSec - w.StartSec > SpeechSafeCuts.MaxWordSec ? "word_longer_than_max_treated_as_phrase" : "unmoved_by_speech_safe_pass";
                    found.Add($"span{i}.{edge}@{t:0.###} in '{w.Text}' {w.StartSec:0.###}-{w.EndSec:0.###}: {reason}");
                }

        return found;
    }
}
