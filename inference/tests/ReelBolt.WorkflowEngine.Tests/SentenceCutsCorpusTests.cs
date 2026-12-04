#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The rule over 14 real speech films (timing shapes only, see TestData/sentence-cuts-corpus/README.md): the sentence pass never
/// undoes an editor's cut and never drops a kept span, whichever way the speech units were built, and it reports its unit source.
/// </summary>
public class SentenceCutsCorpusTests
{
    private sealed record Film(double DurationSec, double? TargetSec, List<List<JsonElement>> Segments, List<List<double>> Silences, List<List<double>> EditorSpans);

    private static Dictionary<string, Film> Load() =>
        JsonSerializer.Deserialize<Dictionary<string, Film>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "sentence-cuts-corpus", "films.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static IEnumerable<object[]> Films() => Load().Keys.OrderBy(k => k).Select(k => new object[] { k });

    private static VideoAnalysisArtifact Artifact(Film film)
    {
        var segments = film.Segments.Select((s, i) => new VideoAnalysisSegment($"t{i}", null, s[0].GetDouble(), s[1].GetDouble(), s[2].GetString() ?? "w")).ToList();
        var silences = film.Silences.Select((s, i) => new VideoAnalysisSilenceSpan($"g{i}", s[0], s[1])).ToList();
        VideoAnalysisMedia media = new(film.DurationSec, 25, 1, 1280, 720, "vp8", "vorbis");
        return new VideoAnalysisArtifact(
            2, media, [new VideoAnalysisShot("s0", 0, film.DurationSec)], silences, segments, [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Optional, true, false));
    }

    private static double Covered(IEnumerable<(double S, double E)> ranges, double s, double e) =>
        ranges.Sum(r => Math.Max(0, Math.Min(r.E, e) - Math.Max(r.S, s)));

    [Theory]
    [MemberData(nameof(Films))]
    public void Every_kept_span_still_plays_no_edge_moves_past_the_reach_and_the_unit_source_is_reported(string name)
    {
        Film film = Load()[name];
        VideoAnalysisArtifact artifact = Artifact(film);
        var editor = film.EditorSpans.Select(s => (S: s[0], E: s[1])).ToList();
        var spans = editor.Select((s, i) => (s.S, s.E, 0, (IReadOnlyList<string>)[$"s{i}"])).ToList();

        Dictionary<int, (string Source, string? Reason)> report = [];
        var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report);
        report.Should().ContainKey(0, name + ": the unit source is reported");
        report[0].Source.Should().NotBe("none");

        var (after, rep) = SentenceCuts.Apply(
            spans, units, new Dictionary<int, double> { [0] = film.DurationSec });

        double tol = SentenceCuts.SnapToleranceSec;

        // Every kept editor span still plays (an edge may move by at most the reach).
        foreach ((double s, double e) in editor)
            Covered(after.Select(a => (a.Start, a.End)), s, e).Should().BeGreaterThanOrEqualTo((e - s) - 2 * tol - 1e-6, $"{name}: kept span {s}-{e} plays");

        // No output span covers footage the editor cut beyond the reach at its two edges.
        foreach (var a in after)
        {
            double len = a.End - a.Start;
            double outside = len - Covered(editor, a.Start, a.End);
            outside.Should().BeLessThanOrEqualTo(2 * tol + 1e-6, $"{name}: output {a.Start}-{a.End} adds only reach-sized footage");
        }

        // The program never grows past the editor's own length by more than the reach on each edge.
        (after.Sum(a => a.End - a.Start)).Should().BeLessThanOrEqualTo(editor.Sum(x => x.E - x.S) + 2 * tol * editor.Count + 1e-6);
    }

    [Fact]
    public void The_overlay_shape_the_editor_cut_a_middle_segment_stays_cut()
    {
        // Segments 0-5, 5-30, 30-60 with no pauses; the editor kept the first and the last.
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans = [(0, 5, 0, ["t0"]), (30, 60, 0, ["t2"])];
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(0, 60, SentenceUnitKind.Clause)] };
        var (after, report) = SentenceCuts.Apply(spans, units, new Dictionary<int, double> { [0] = 60 });
        after.Select(a => (a.Start, a.End)).Should().Equal((0d, 5d), (30d, 60d));
        report.Unsnapped.Should().BeGreaterThan(0);
    }

    /// <summary>Synthetic timings only: one-token segments (as Fish returns them), the second unit's first edge 0.2 s inside it.</summary>
    [Fact]
    public void An_edge_a_little_inside_a_unit_snaps_to_its_boundary_with_one_token_segments()
    {
        // Tokens 1.0-1.9 form a unit; a 0.5 s pause; tokens 2.4-3.3 form the next. The editor's span starts 0.2 s into the second unit.
        var segments = new List<VideoAnalysisSegment>();
        double t = 1.0;
        for (int i = 0; i < 3; i++, t += 0.3) segments.Add(new($"a{i}", null, t, t + 0.3, "w"));
        t = 2.4;
        for (int i = 0; i < 3; i++, t += 0.3) segments.Add(new($"b{i}", null, t, t + 0.3, "w"));
        VideoAnalysisMedia media = new(10, 25, 1, 1280, 720, "vp8", "vorbis");
        var artifact = new VideoAnalysisArtifact(2, media, [new VideoAnalysisShot("s0", 0, 10)], [], segments, [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Optional, true, false));

        Dictionary<int, (string Source, string? Reason)> report = [];
        var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report);
        report[0].Should().Be(("segment_words", "no_word_timings"));

        var (after, rep) = SentenceCuts.Apply([(2.6, 6.0, 0, (IReadOnlyList<string>)["s0"])], units, new Dictionary<int, double> { [0] = 10 });
        after.Single().Start.Should().BeApproximately(2.4, 1e-9);
        after.Single().End.Should().Be(6.0);
        rep.Widened.Should().Be(1);
    }

    /// <summary>Synthetic timings only: multi-word segments, so the units come from segments split at a measured pause.</summary>
    [Fact]
    public void Multi_word_segments_use_segments_plus_pauses_and_the_edge_snaps_to_the_pause()
    {
        var segments = new List<VideoAnalysisSegment> { new("t0", null, 1.0, 4.0, "w w w w w"), new("t1", null, 4.5, 6.0, "w w w") };
        var silences = new List<VideoAnalysisSilenceSpan> { new("g0", 2.0, 2.6) };
        VideoAnalysisMedia media = new(10, 25, 1, 1280, 720, "vp8", "vorbis");
        var artifact = new VideoAnalysisArtifact(2, media, [new VideoAnalysisShot("s0", 0, 10)], silences, segments, [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Optional, true, false));

        Dictionary<int, (string Source, string? Reason)> report = [];
        var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report);
        report[0].Should().Be(("segments+pauses", "no_word_timings"));
        units[0].Select(u => (u.StartSec, u.EndSec)).Should().Equal((1d, 2d), (2.6, 4d), (4.5, 6d));

        var (after, rep) = SentenceCuts.Apply([(2.75, 6.0, 0, (IReadOnlyList<string>)["s0"])], units, new Dictionary<int, double> { [0] = 10 });
        after.Single().Start.Should().BeApproximately(2.6, 1e-9);
        rep.Widened.Should().Be(1);
    }

    [Fact]
    public void The_pass_does_something_on_the_corpus_so_removing_it_fails_here()
    {
        int moved = 0, reported = 0;
        foreach (Film film in Load().Values)
        {
            var editor = film.EditorSpans.Select(s => (S: s[0], E: s[1])).ToList();
            var units = VideoCompileStepExecutor.BuildSentenceUnits(Artifact(film), [0], new HashSet<int>());
            var (_, rep) = SentenceCuts.Apply(
                editor.Select((s, i) => (s.S, s.E, 0, (IReadOnlyList<string>)[$"s{i}"])).ToList(), units, new Dictionary<int, double> { [0] = film.DurationSec });
            moved += rep.Widened;
            reported += rep.Unsnapped;
        }

        (moved + reported).Should().BeGreaterThan(0, "the corpus has edges inside speech units; the pass must move or report them");
    }
}
