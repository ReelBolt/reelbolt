using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The length fit fills a short cut to the target by whole speech units, ends the program on a unit end, and keeps an
/// over-long merged span inside the cap. The fixtures are the recorded editor spans and speech units of two corpus films.
/// </summary>
public class UnitLengthFitFillTests
{
    private const double Target = 30;

    private static readonly IReadOnlyList<SpeechUnit> FilmEUnits = Units(
        (0, 2.16), (2.64, 3.84), (4.32, 5.68), (7.36, 10.4), (10.8, 12.32), (12.88, 18.56), (19.04, 21.28), (21.84, 22.24),
        (22.64, 26.56), (27.04, 32.16), (32.72, 33.36), (34, 41.52), (42.24, 43.6), (44.32, 50.08), (50.72, 51.12), (52.4, 55.12),
        (55.52, 61.92), (62.64, 63.2), (63.76, 66.4), (67.12, 68.16), (68.56, 69.52), (70, 71.6), (72.24, 73.6), (74.08, 79.68));

    private static readonly IReadOnlyList<SpeechUnit> FilmFUnits = Units(
        (1.28, 3.6), (4, 7.52), (8, 9.2), (9.6, 11.2), (12.16, 16.16), (17.52, 20.08), (20.64, 22.96), (23.52, 27.68), (29.52, 32.24),
        (32.8, 34.56), (39.84, 41.2), (41.68, 43.04), (46.8, 48.88), (50.4, 50.72), (51.2, 53.44), (54.8, 56.8), (58.96, 65.52),
        (66.88, 68), (70.48, 71.84), (75.92, 78));

    private static IReadOnlyList<SpeechUnit> Units(params (double Start, double End)[] units) =>
        units.Select((u, i) => new SpeechUnit(u.Start, u.End, i == units.Length - 1 ? SentenceUnitKind.Sentence : SentenceUnitKind.Clause)).ToList();

    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> BySource(IReadOnlyList<SpeechUnit> units) =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = units };

    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(double start, double end, params string[] ids) =>
        (start, end, 0, ids);

    private static double Total(IEnumerable<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans) =>
        spans.Sum(s => s.End - s.Start);

    private static List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> FilmESpans() =>
        [Span(0, 5.08, "t0"), Span(7.28, 10.52, "t14"), Span(16.08, 21.4, "t40"), Span(55.44, 57.48, "t157")];

    [Fact]
    public void A_cut_under_the_target_never_grows_past_the_footage_the_editor_kept_and_reports_the_shortfall()
    {
        var spans = FilmESpans();

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(FilmEUnits), null, Target);

        for (int i = 0; i < spans.Count; i++)
        {
            fit[i].Start.Should().Be(spans[i].Start);
            fit[i].End.Should().BeLessThanOrEqualTo(spans[i].End + 1e-6);
        }

        report.UnderrunSec.Should().BeGreaterThan(10);
    }

    [Fact]
    public void The_last_end_never_moves_past_the_kept_range_even_when_it_stays_inside_a_unit()
    {
        (var fit, _) = UnitLengthFit.Plan(FilmESpans(), BySource(FilmEUnits), null, Target);

        double end = fit[^1].End;
        end.Should().Be(57.48);
    }

    [Fact]
    public void The_gap_between_two_kept_spans_of_one_source_stays_empty()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 8.5, "a"), Span(20, 40, "b") };
        var units = Units((0, 8), (8.5, 10), (10.5, 12), (12.5, 14), (14.5, 16), (16.5, 18), (18.5, 19.5), (20, 24), (24.5, 28), (28.5, 40));

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().BeLessThanOrEqualTo(8.5 + 1e-6);
    }

    [Fact]
    public void Footage_after_the_last_kept_id_and_a_shot_never_offered_stay_out()
    {
        var units = Units((0, 4), (4.5, 8), (8.5, 12), (12.5, 40));
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 8, "a") };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().BeLessThanOrEqualTo(8 + 1e-6);
        report.UnderrunSec.Should().BeGreaterThan(20);
    }

    [Fact]
    public void A_fill_that_would_pass_the_cap_is_not_taken()
    {
        var units = Units((0, 4), (4.5, 8), (8.5, 40));
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 8, "a") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        Total(fit).Should().BeLessThanOrEqualTo(Target + UnitLengthFit.OverrunCapSec(Target) + 0.01);
        fit[0].End.Should().Be(8);
    }

    [Fact]
    public void A_last_span_inside_a_unit_does_not_go_back_further_than_the_cap()
    {
        var units = Units((0, 10), (10.5, 20), (20.5, 31.5), (32, 33));
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 30.5, "a") };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().Be(30.5);
    }

    [Fact]
    public void A_last_span_inside_a_unit_that_cannot_go_forward_keeps_its_end_when_the_previous_unit_end_is_beyond_the_cap()
    {
        var units = Units((0, 10), (10.5, 20), (20.5, 45), (46, 47));
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 30, "a") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().Be(30);
    }

    [Fact]
    public void A_merged_span_of_two_overlapping_keeps_is_trimmed_by_keep_to_unit_ends_inside_the_cap()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>
        {
            Span(0, 11.2, "s0"), Span(11.717, 16.16, "s1"), Span(16.883, 27.68, "s2"), Span(28.55, 32.24, "s3"), Span(49.767, 78, "s5", "s6")
        };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)>
        {
            ["s0"] = (0, 11.2, 0),
            ["s1"] = (11.717, 16.16, 0),
            ["s2"] = (16.883, 27.68, 0),
            ["s3"] = (28.55, 32.24, 0),
            ["s5"] = (49.767, 65.52, 0),
            ["s6"] = (62.733, 78, 0)
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(FilmFUnits), null, Target, keeps);

        Total(fit).Should().BeLessThanOrEqualTo(Target + UnitLengthFit.OverrunCapSec(Target) + 0.01);
        report.KeepsWithoutFootage.Should().BeEmpty();
        fit[^1].End.Should().Be(78);
        Total(fit).Should().BeGreaterThanOrEqualTo(Target * 0.9);
        fit.Should().OnlyContain(s => s.End - s.Start >= TargetLengthPlanner.MinSpanSec - 1e-6);
        fit.SelectMany(s => s.OriginIds).Should().Contain(["s0", "s1", "s2", "s3", "s5", "s6"]);
        fit.Where(s => s.Start >= 49).Select(s => s.End).Should().OnlyContain(e => FilmFUnits.Any(u => System.Math.Abs(u.EndSec - e) < 1e-6));
    }

    [Fact]
    public void A_last_span_past_a_sentence_end_that_cannot_complete_goes_back_to_it_within_the_cap_and_earlier_spans_stay_inside_their_kept_range()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 8, SentenceUnitKind.Clause), new(8.5, 10, SentenceUnitKind.Sentence), new(10.5, 12, SentenceUnitKind.Clause), new(12.5, 14, SentenceUnitKind.Clause),
            new(14.5, 16, SentenceUnitKind.Clause), new(16.5, 18, SentenceUnitKind.Clause), new(18.5, 19.5, SentenceUnitKind.Clause), new(20, 24, SentenceUnitKind.Clause),
            new(24.5, 28, SentenceUnitKind.Sentence), new(28.5, 40, SentenceUnitKind.Clause), new(41, 60, SentenceUnitKind.Sentence)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 8.5, "a"), Span(20, 29.5, "b") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, 28);

        fit[^1].End.Should().Be(28);
        fit[0].End.Should().BeLessThanOrEqualTo(8.5 + 1e-6);
    }

    [Fact]
    public void A_grown_or_kept_end_is_not_pulled_in_by_the_back_step_below_the_kept_end()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 9.5, SentenceUnitKind.Clause), new(9.8, 12, SentenceUnitKind.Sentence), new(12.5, 29, SentenceUnitKind.Clause), new(29.5, 40, SentenceUnitKind.Sentence)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10.5, "a") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().Be(9.5);
    }

    [Fact]
    public void The_back_step_never_leaves_a_keep_with_no_footage()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 15, SentenceUnitKind.Sentence), new(15.5, 25, SentenceUnitKind.Clause), new(25.5, 40, SentenceUnitKind.Clause)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 30, "k1", "k2") };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 20, 0), ["k2"] = (18, 30, 0) };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(units), null, Target, keeps);

        fit[^1].End.Should().BeGreaterThanOrEqualTo(19);
        report.KeepsWithoutFootage.Should().BeEmpty();
    }

    [Fact]
    public void A_rejected_retake_right_after_a_kept_take_stays_out()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 10, SentenceUnitKind.Sentence), new(10.5, 20, SentenceUnitKind.Sentence), new(20.5, 30, SentenceUnitKind.Sentence)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10, "take1") };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().Be(10);
        report.UnderrunSec.Should().BeGreaterThan(19);
    }

    [Fact]
    public void A_last_span_ending_at_a_clause_end_farther_than_the_cap_from_a_sentence_end_keeps_its_end()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 10, SentenceUnitKind.Sentence), new(20, 24, SentenceUnitKind.Clause), new(24.5, 28, SentenceUnitKind.Sentence), new(28.5, 40, SentenceUnitKind.Clause)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10, "a"), Span(20, 40, "b") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[^1].End.Should().Be(40);
    }

    [Fact]
    public void The_closing_keep_loses_whole_sentences_from_its_start_before_clauses()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10, "a"), Span(20, 50, "k1", "k2") };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["a"] = (0, 10, 0), ["k1"] = (20, 35, 0), ["k2"] = (35, 50, 0) };
        var units = new List<SpeechUnit>
        {
            new SpeechUnit(0, 10, SentenceUnitKind.Sentence), new SpeechUnit(20, 24, SentenceUnitKind.Clause), new SpeechUnit(24.5, 30, SentenceUnitKind.Sentence),
            new SpeechUnit(30.5, 33, SentenceUnitKind.Clause), new SpeechUnit(33.5, 38, SentenceUnitKind.Clause), new SpeechUnit(38.5, 44, SentenceUnitKind.Sentence),
            new SpeechUnit(44.5, 50, SentenceUnitKind.Sentence)
        };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, 22, keeps);

        var closing = fit[^1];
        closing.End.Should().Be(50);
        closing.Start.Should().BeGreaterThan(35, "pieces were {0}", string.Join(", ", fit.Select(f => $"{f.Start}-{f.End}")));
        var sentenceStarts = units.Where(u => units.Any(v => v.EndKind == SentenceUnitKind.Sentence && v.EndSec < u.StartSec && u.StartSec - v.EndSec < 0.6)).Select(u => u.StartSec);
        sentenceStarts.Should().Contain(closing.Start, "pieces were {0}", string.Join(", ", fit.Select(f => $"{f.Start}-{f.End}")));
        units.Where(u => System.Math.Abs(u.StartSec - closing.Start) < 1e-6).Should().NotBeEmpty("pieces were {0}", string.Join(", ", fit.Select(f => $"{f.Start}-{f.End}")));
    }

    [Fact]
    public void The_last_span_steps_back_to_a_sentence_end_within_the_cap_and_not_to_a_nearer_clause_end()
    {
        var units = new List<SpeechUnit>
        {
            new(0, 10, SentenceUnitKind.Sentence), new(20, 28, SentenceUnitKind.Sentence), new(28.5, 29, SentenceUnitKind.Clause), new(29.5, 40, SentenceUnitKind.Clause)
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10, "a"), Span(20, 29.7, "b") };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[^1].End.Should().Be(28);
    }

    [Fact]
    public void The_closing_keep_opens_at_a_sentence_start_when_one_is_in_reach_and_not_at_the_nearer_clause_start()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(20, 50, "k1", "k2") };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (20, 21.5, 0), ["k2"] = (21.5, 50, 0) };
        var units = new List<SpeechUnit>
        {
            new(20, 21.5, SentenceUnitKind.Sentence), new(22, 25, SentenceUnitKind.Clause), new(25.5, 30, SentenceUnitKind.Clause),
            new(30.5, 35, SentenceUnitKind.Sentence), new(35.5, 40, SentenceUnitKind.Clause), new(40.5, 50, SentenceUnitKind.Sentence)
        };

        (var fit, _) = UnitLengthFit.Plan(spans, BySource(units), null, 22, keeps);

        fit[^1].End.Should().Be(50);
        fit[^1].Start.Should().Be(35.5, "pieces were {0}", string.Join(", ", fit.Select(f => $"{f.Start}-{f.End}")));
    }

    [Fact]
    public void A_cut_already_at_the_target_is_not_changed()
    {
        var units = Units((0, 10), (10.5, 20), (20.5, 30), (31, 40));
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 30, "a") };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, BySource(units), null, Target);

        fit[0].End.Should().Be(30);
        report.Spans.Should().BeEmpty();
    }

    [Fact]
    public void A_short_cut_that_ends_in_silence_does_not_take_a_clause_end_within_the_cap_when_the_next_sentence_end_is_beyond_it()
    {
        var unitsBySource = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = new List<SpeechUnit>
            {
                new(0, 10, SentenceUnitKind.Sentence), new(10.5, 20, SentenceUnitKind.Clause),
                new(28.5, 30, SentenceUnitKind.Clause), new(31, 35, SentenceUnitKind.Sentence)
            },
            [1] = new List<SpeechUnit>
            {
                new(65, 71, SentenceUnitKind.Sentence), new(71.2, 71.8, SentenceUnitKind.Clause), new(72.5, 80, SentenceUnitKind.Clause)
            }
        };
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>
        {
            Span(0, 40, "a"), (70, 72, 1, new List<string> { "d" })
        };

        (var fit, _) = UnitLengthFit.Plan(spans, unitsBySource, null, Target);

        fit[0].End.Should().Be(28, "pieces were {0}", string.Join(", ", fit.Select(s => $"{s.Start}-{s.End}")));
        fit[0].End.Should().NotBe(30);
    }
}
