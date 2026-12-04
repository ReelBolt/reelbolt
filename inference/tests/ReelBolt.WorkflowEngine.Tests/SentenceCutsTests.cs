#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>Cuts land on sentence or clause boundaries: the compile stage that widens kept spans or drops them past the target.</summary>
public class SentenceCutsTests
{
    private static readonly string[] None = [];

    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(double s, double e, int src = 0, string id = "s1") =>
        (s, e, src, [id]);

    /// <summary>An interview line by line: three sentences of 4 s, 0.3 s apart, on source 0 (60 s long).</summary>
    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> Interview() =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new SpeechUnit(1, 5, SentenceUnitKind.Sentence), new SpeechUnit(5.3, 9.3, SentenceUnitKind.Sentence), new SpeechUnit(9.6, 13.6, SentenceUnitKind.Sentence)]
        };

    private static readonly IReadOnlyDictionary<int, double> Duration = new Dictionary<int, double> { [0] = 60 };

    [Fact]
    public void A_start_just_inside_a_sentence_snaps_to_the_sentence_start()
    {
        // 5.3-9.3 is a sentence; 5.5 is 0.2 s in: within reach, so the start moves back to 5.3.
        var (spans, report) = SentenceCuts.Apply([Span(5.5, 9.3)], Interview(), Duration);
        (spans.Single().Start, spans.Single().End).Should().Be((5.3, 9.3));
        report.Widened.Should().Be(1);
    }

    [Fact]
    public void An_end_just_inside_a_sentence_snaps_to_the_sentence_end()
    {
        var (spans, _) = SentenceCuts.Apply([Span(1, 9.1)], Interview(), Duration);
        spans.Single().End.Should().Be(9.3);
    }

    [Fact]
    public void An_edge_deep_inside_a_sentence_stays_and_is_reported()
    {
        var (spans, report) = SentenceCuts.Apply([Span(6.5, 9.3)], Interview(), Duration);
        (spans.Single().Start, spans.Single().End).Should().Be((6.5, 9.3));
        report.Unsnapped.Should().Be(1);
        report.Changed.Should().BeTrue();
        report.ToNode()["unsnappedEdges"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void A_boundary_in_a_pause_stays_and_a_span_with_no_speech_is_untouched()
    {
        var (spans, report) = SentenceCuts.Apply([Span(5.1, 9.45), Span(30, 32, id: "b")], Interview(), Duration);
        (spans[0].Start, spans[0].End).Should().Be((5.1, 9.45));
        (spans[1].Start, spans[1].End).Should().Be((30d, 32d));
        report.Changed.Should().BeFalse();
    }

    [Fact]
    public void A_span_is_never_dropped_whatever_the_edges()
    {
        var (result, report) = SentenceCuts.Apply([Span(1, 3, id: "a"), Span(6.5, 8.6, id: "b")], Interview(), Duration);
        result.Select(r => r.OriginIds[0]).Should().Equal("a", "b");
    }

    [Fact]
    public void An_edge_never_snaps_into_footage_the_editor_cut_between_two_kept_spans()
    {
        // The editor kept 1-4.9 and 5.1-9.3 of the sentence 1-5: the end of the first sits 0.1 s short of the unit end, but the
        // next kept span starts at 5.1, so it may not move past 5.0 into the cut.
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(1, 5.05, SentenceUnitKind.Sentence)] };
        var (spans, _) = SentenceCuts.Apply([Span(1, 4.9, id: "a"), Span(5.1, 9, id: "b")], units, Duration);
        spans.Select(x => (x.Start, x.End)).Should().Equal((1d, 5.05), (5.1, 9d));
    }

    [Fact]
    public void Spans_that_snap_into_the_same_sentence_fold_into_the_first_even_when_not_neighbours_in_the_list()
    {
        // a ends 0.1 s short of the sentence end (5.0) and c starts exactly there: snapping makes them touch; b is another sentence between them in the list.
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(1, 5.0, SentenceUnitKind.Sentence)] };
        var (spans, report) = SentenceCuts.Apply([Span(1, 4.9, id: "a"), Span(6.5, 8, id: "b"), Span(5.0, 5.6, id: "c")], units, Duration);
        spans.Select(x => x.OriginIds[0]).Should().Equal("a", "b");
        spans[0].OriginIds.Should().Equal("a", "c");
        (spans[0].Start, spans[0].End).Should().Be((1d, 5.6));
        report.SpansMerged.Should().Be(1);
        report.Duplicates.Should().Be(1, "c was folded into a span that was not the one just before it");
        report.ToNode()["duplicatesMerged"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void A_cut_segment_between_two_kept_ones_stays_cut_inside_one_long_unit()
    {
        IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(0, 60, SentenceUnitKind.Clause)] };
        var (spans, report) = SentenceCuts.Apply([Span(0, 5, id: "t0"), Span(30, 60, id: "t2")], units, new Dictionary<int, double> { [0] = 60 });
        spans.Select(x => (x.Start, x.End)).Should().Equal((0d, 5d), (30d, 60d));
    }

    [Fact]
    public void Snapping_that_makes_two_spans_touch_merges_them_instead_of_replaying()
    {
        var (spans, report) = SentenceCuts.Apply([Span(1, 4.9, id: "a"), Span(5.0, 6, id: "b")], new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(1, 5.0, SentenceUnitKind.Sentence)] }, Duration);
        spans.Should().ContainSingle().Which.OriginIds.Should().Equal("a", "b");
        report.SpansMerged.Should().Be(1);
    }

    [Fact]
    public void A_film_with_no_speech_is_byte_identical()
    {
        var input = new[] { Span(2, 7, id: "a"), Span(10, 14, id: "b") };
        var (spans, report) = SentenceCuts.Apply(input, new Dictionary<int, IReadOnlyList<SpeechUnit>>(), Duration);
        spans.Should().Equal(input);
        report.Changed.Should().BeFalse();
    }

    [Fact]
    public void No_speech_artifact_has_no_units_so_the_stage_is_skipped()
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        VideoAnalysisArtifact silent = new(
            2, media, [new VideoAnalysisShot("s1", 0, 10)], [], [], [], [], new VideoAnalysisProvenance(VideoTranscriptionMode.Off, false, false));
        VideoCompileStepExecutor.BuildSentenceUnits(silent, [0], new HashSet<int>()).Should().BeEmpty();
    }

    /// <summary>
    /// F01's shape (edit-my-video, c01 interview, corpus run E04-F): a talking head whose kept spans were picked by shot or word id
    /// and so began and ended on random words. Built from the same transcript structure; no customer media.
    /// </summary>
    [Fact]
    public void F01_shaped_interview_no_edge_moves_past_the_reach_and_no_span_is_dropped()
    {
        string[] sentences =
        [
            "So the first thing I want to say is that nobody expected this.",
            "We started in a garage, with two friends and an old laptop.",
            "Then, almost overnight, everything changed and we had to grow fast.",
            "It was exciting but honestly it was also terrifying.",
            "Looking back I would do it all again."
        ];
        List<SentenceWord> words = [];
        double t = 1;
        foreach (string sentence in sentences)
        {
            foreach (string token in sentence.Split(' '))
            {
                words.Add(new SentenceWord(t, t + 0.28, token));
                t += 0.33 + (token.EndsWith(',') ? 0.3 : 0.0);
            }

            t += 0.45;
        }

        IReadOnlyList<SpeechUnit> units = SentenceBoundaries.Resolve(words, [], 90);
        Dictionary<int, IReadOnlyList<SpeechUnit>> bySource = new() { [0] = units };
        Random rng = new(46);
        for (int run = 0; run < 200; run++)
        {
            // Spans cut on random words, as the story editor's word-id picks did.
            int a = rng.Next(0, words.Count - 4);
            int b = rng.Next(a + 3, words.Count);
            var (spans, _) = SentenceCuts.Apply([Span(words[a].StartSec, words[b].EndSec)], bySource, Duration90);
            // Never dropped, and no edge moves further than the reach.
            spans.Should().ContainSingle();
            spans[0].Start.Should().BeInRange(words[a].StartSec - SentenceCuts.SnapToleranceSec - 1e-6, words[a].StartSec + SentenceCuts.SnapToleranceSec + 1e-6);
            spans[0].End.Should().BeInRange(words[b].EndSec - SentenceCuts.SnapToleranceSec - 1e-6, words[b].EndSec + SentenceCuts.SnapToleranceSec + 1e-6);
        }
    }

    private static readonly IReadOnlyDictionary<int, double> Duration90 = new Dictionary<int, double> { [0] = 90 };

    [Fact]
    public void An_unknown_source_length_never_collapses_a_snapped_span()
    {
        var (spans, _) = SentenceCuts.Apply([Span(5.5, 9.3)], Interview(), new Dictionary<int, double> { [0] = 0 });
        (spans.Single().Start, spans.Single().End).Should().Be((5.3, 9.3));
    }

    [Fact]
    public void The_order_of_spans_is_kept()
    {
        var (spans, _) = SentenceCuts.Apply([Span(10.5, 12.0, id: "payoff"), Span(2, 3, id: "intro")], Interview(), Duration);
        spans.Select(s => s.OriginIds[0]).Should().Equal("payoff", "intro");
    }
}
