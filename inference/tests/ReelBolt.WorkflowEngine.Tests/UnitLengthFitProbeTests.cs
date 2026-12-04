using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Probes of the length-fit rework: the closing head trim against a narration floor, the start of a merged span's later
/// keep, sentence-only fill on a trimmed span, and the switched-off fit.
/// </summary>
public class UnitLengthFitProbeTests
{
    private const double Target = 30;
    private const double Eps = 1e-6;

    private static SpeechUnit S(double start, double end) => new(start, end, SentenceUnitKind.Sentence);

    private static SpeechUnit C(double start, double end) => new(start, end, SentenceUnitKind.Clause);

    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> BySource(params SpeechUnit[] units) =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = units.ToList() };

    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(double start, double end, params string[] ids) =>
        (start, end, 0, ids);

    [Fact]
    public void P1_the_closing_head_trim_never_cuts_the_closing_span_below_its_narration_floor()
    {
        // Given an over-cap cut whose closing span merges two keeps and carries a narration floor equal to its full length
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 10, "a"), Span(20, 50, "k1", "k2") };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (20, 40, 0), ["k2"] = (35, 50, 0) };
        var units = BySource(S(0, 10), S(20, 30), S(30.5, 40), S(40.5, 44.5), S(45, 50));
        var floors = new List<double> { 0, 30 };

        // When the fit runs
        (var fit, _) = UnitLengthFit.Plan(spans, units, floors, Target, keeps);

        // Then the pieces of the closing span still sum to the floor
        double closing = fit.Where(s => s.Start >= 20 - Eps).Sum(s => s.End - s.Start);
        closing.Should().BeGreaterThanOrEqualTo(30 - 1e-3, "pieces were {0}", string.Join(", ", fit.Select(s => $"{s.Start}-{s.End}")));
    }

    [Fact]
    public void P2_a_later_keep_that_starts_inside_a_sentence_is_opened_at_the_sentence_start_not_at_its_last_unit()
    {
        // Given an over-cap merged span whose second keep starts inside sentence unit B, which follows clause unit A of the same sentence
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 40, "k1", "k2"), Span(50, 55, "c") };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 25, 0), ["k2"] = (22, 40, 0) };
        SpeechUnit a = C(18, 20);
        SpeechUnit b = S(20.5, 30);
        var units = BySource(S(0, 8), S(8.5, 17.5), a, b, S(30.5, 40), S(50, 55));

        // When the earlier piece is trimmed to fit the cap
        (var fit, _) = UnitLengthFit.Plan(spans, units, null, Target, keeps);

        // Then the second piece starts where the sentence starts, at A.Start
        fit.Should().HaveCount(3, "pieces were {0}", string.Join(", ", fit.Select(s => $"{s.Start}-{s.End}")));
        fit[1].Start.Should().Be(a.StartSec, "pieces were {0}", string.Join(", ", fit.Select(s => $"{s.Start}-{s.End}")));
    }

    [Fact]
    public void P3_a_span_left_mid_sentence_under_the_target_fills_to_the_sentence_end_not_the_clause_end()
    {
        // Given a punctuated source and a span the planner trims into silence after a clause, with a clause end and a sentence end ahead in its kept range
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 40, "a"), Span(50, 63, "b") };
        var units = BySource(S(0, 10), C(10.5, 14.5), C(15.5, 18.2), S(18.5, 19.5), S(20, 40), S(52, 62), S(62.5, 75));

        // When the fit runs under the target
        (var fit, _) = UnitLengthFit.Plan(spans, units, null, Target);

        // Then the first span grows to the sentence end, never stopping on the clause end
        fit[0].End.Should().NotBe(18.2);
        fit[0].End.Should().Be(19.5, "spans were {0}", string.Join(", ", fit.Select(s => $"{s.Start}-{s.End}")));
    }

    [Fact]
    public void P4_a_target_of_zero_leaves_the_cut_unchanged()
    {
        // Given a cut whose last span ends inside a unit after an earlier sentence end
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 5, "a"), Span(10, 30, "b") };
        var units = BySource(S(0, 5), S(10, 20), S(20.5, 35));

        // When the fit is switched off
        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 0);

        // Then the spans come back as they went in, with nothing reported
        fit.Select(s => (s.Start, s.End)).Should().Equal(spans.Select(s => (s.Start, s.End)));
        report.Spans.Should().BeEmpty();
        report.UnderrunSec.Should().Be(0);
    }

    [Fact]
    public void P4_a_target_longer_than_the_material_leaves_the_cut_unchanged()
    {
        // Given the same cut and a target far longer than all its footage
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { Span(0, 5, "a"), Span(10, 30, "b") };
        var units = BySource(S(0, 5), S(10, 20), S(20.5, 35));

        // When the fit runs
        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 100);

        // Then the spans come back as they went in, with nothing reported
        fit.Select(s => (s.Start, s.End)).Should().Equal(spans.Select(s => (s.Start, s.End)));
        report.Spans.Should().BeEmpty();
    }
}
