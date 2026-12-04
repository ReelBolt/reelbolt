using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.Shared.Data.OutputSchemas;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// The target-length fit lands on speech-unit boundaries. Shapes follow the cut audit's G06 (a screen recording: ~2 s spans
/// of one short clause each, 28.9 s asked down to 20 s), where the plain tail fit cut 9 of 15 span ends mid-clause.
/// </summary>
public class UnitLengthFitTests
{
    private static readonly IReadOnlyList<string> NoIds = [];

    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(double start, double end, string id) =>
        (start, end, 0, [id]);

    // Each span of the audit holds one clause: words from start+0.2 to end-0.4, then a pause.
    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> UnitsFor(
        IEnumerable<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> spans) =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = spans.Select(s => new SpeechUnit(s.Start + 0.2, s.End - 0.4, SentenceUnitKind.Clause)).ToList()
        };

    [Fact]
    public void A_fitted_end_inside_a_clause_moves_to_the_end_of_the_previous_unit_in_the_span()
    {
        // One 6 s span holding three 2 s units; the plain fit to 4.5 s would end inside the third... first unit ends 2, 4, 6.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(10, 16, "a"), Span(30, 32, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(10, 12, SentenceUnitKind.Clause), new(12.2, 14, SentenceUnitKind.Clause), new(14.2, 16, SentenceUnitKind.Clause), new(30, 32, SentenceUnitKind.Sentence)]
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 6.5);

        fit[0].End.Should().Be(14); // the plain fit ends at 14.5, inside the third unit: it comes back to 14
        fit[1].End.Should().Be(32);
        report.Spans.Should().ContainSingle().Which.Reason.Should().Be(UnitLengthFit.TrimmedAtUnit);
        report.OverrunSec.Should().Be(0);
    }

    [Fact]
    public void G06_shape_no_span_ends_inside_a_unit_after_the_fit()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)>();
        for (int i = 0; i < 15; i++)
            spans.Add(Span(i * 5, i * 5 + 2.0 + (i % 3) * 0.3, $"s{i}"));
        var units = UnitsFor(spans);

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 20);

        foreach (var s in fit)
            units[0].Any(u => u.StartSec + 1e-3 < s.End && s.End < u.EndSec - 1e-3).Should().BeFalse($"span ending at {s.End} cuts a unit");
        fit.Should().HaveCount(15, "no editor span is dropped by the fit");
        report.Spans.Should().OnlyContain(r => r.Reason != string.Empty);
        fit.Should().OnlyContain(f => f.End - f.Start >= TargetLengthPlanner.MinSpanSec - 1e-6, "no fitted span is under the minimum");
        report.OverrunSec.Should().BeApproximately(System.Math.Max(0, report.FittedSec - 20), 1e-6);
    }

    [Fact]
    public void A_span_that_is_one_unit_runs_over_and_the_overrun_is_reported_not_cut_midway()
    {
        // G15 shape: four claims, each one long sentence. The target asks for less than the sentences allow.
        var spans = new List<(double, double, int, IReadOnlyList<string>)>
        {
            Span(0, 6, "c1"), Span(10, 16, "c2"), Span(20, 26, "c3"), Span(30, 36, "end")
        };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 5.8, SentenceUnitKind.Sentence), new(10.2, 15.8, SentenceUnitKind.Sentence), new(20.2, 25.8, SentenceUnitKind.Sentence), new(30.2, 35.8, SentenceUnitKind.Sentence)]
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 12);

        fit.Should().HaveCount(4);
        fit.Take(3).Should().OnlyContain(s => System.Math.Abs((s.End - s.Start) - 5.8) < 1e-6 || System.Math.Abs((s.End - s.Start) - 6) < 1e-6,
            "each claim is kept to the end of its sentence (or whole), never cut inside it");
        report.OverrunSec.Should().BeGreaterThan(0);
        report.Spans.Select(r => r.Reason).Should().OnlyContain(r => r == UnitLengthFit.ExtendedToUnit || r == UnitLengthFit.KeptNoBoundary || r == UnitLengthFit.TrimmedAtUnit || r == UnitLengthFit.OverCapSingleUnit);
        report.Spans.Should().Contain(r => r.Reason == UnitLengthFit.OverCapSingleUnit, "a one-unit claim past the cap has no earlier unit end, and says so");
    }

    [Fact]
    public void A_fitted_end_in_silence_is_left_and_a_source_without_units_keeps_the_plain_fit()
    {
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 6, "a"), Span(10, 12, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0, 2, SentenceUnitKind.Sentence)] };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 5);
        fit[0].End.Should().BeApproximately(3, 1e-3);
        report.Spans.Single().Reason.Should().Be(UnitLengthFit.TrimmedInSilence);

        (var plain, _) = UnitLengthFit.Plan(spans, new Dictionary<int, IReadOnlyList<SpeechUnit>>(), null, 5);
        plain[0].End.Should().BeApproximately(3, 1e-3);
    }

    [Fact]
    public void A_cut_that_already_fits_is_untouched()
    {
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 3, "a"), Span(5, 8, "b") };
        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, new Dictionary<int, IReadOnlyList<SpeechUnit>>(), null, 10);
        fit.Should().Equal(spans);
        report.Spans.Should().BeEmpty();
    }

    [Fact]
    public void The_overrun_cap_is_the_smaller_of_the_seconds_and_the_fraction_of_the_target()
    {
        UnitLengthFit.OverrunCapSec(30).Should().Be(UnitLengthFit.MaxOverrunSec);
        UnitLengthFit.OverrunCapSec(10).Should().Be(1.0);
        UnitLengthFit.OverrunCapSec(0).Should().Be(0);
    }

    [Fact]
    public void Past_the_overrun_cap_the_edge_goes_back_to_the_previous_unit_end()
    {
        // Three 10 s spans, each a 5.8 s unit then a 3.6 s one; a 27 s target plans each end near 8.7 s, nearest the unit ending at 9.8.
        // Finishing all three runs the program to 30.4 s, past the 2 s cap, so one goes back to its earlier unit end.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 10, "a"), Span(20, 30, "b"), Span(40, 50, "c"), Span(60, 61, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 6, SentenceUnitKind.Sentence), new(6.2, 9.8, SentenceUnitKind.Sentence), new(20.2, 26, SentenceUnitKind.Sentence), new(26.2, 29.8, SentenceUnitKind.Sentence), new(40.2, 46, SentenceUnitKind.Sentence), new(46.2, 49.8, SentenceUnitKind.Sentence), new(60, 61, SentenceUnitKind.Sentence)]
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 27);

        report.OverrunCapSec.Should().Be(UnitLengthFit.OverrunCapSec(27));
        report.Spans.Select(s => s.Reason).Should().Contain(UnitLengthFit.MovedBackOverrunCap);
        report.OverrunSec.Should().BeLessThanOrEqualTo(report.OverrunCapSec + 1e-6, "past the cap an edge goes back to a unit end");
        foreach (var s in fit)
            units[0].Any(u => u.StartSec + 1e-3 < s.End && s.End < u.EndSec - 1e-3).Should().BeFalse($"no span ends inside a unit (end {s.End})");
    }

    [Fact]
    public void A_cut_edge_still_inside_a_word_is_reported_with_a_named_reason()
    {
        var spans = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { (0.5, 2.5, 0, NoIds), (5, 6, 1, NoIds), (9, 10, 2, NoIds) };
        var words = new List<SpeechToken> { new(0, 1, 0), new(2, 3.9, 0), new(8, 9.5, 2) };
        var segmentsOnly = new List<SpeechToken> { new(4.5, 5.5, 1) };

        IReadOnlyList<UnsafeCutEdge> edges = CutEdgeAudit.InsideSpeech(spans, words, segmentsOnly, new HashSet<int>());

        edges.Select(e => (e.SpanIndex, e.Edge, e.Reason)).Should().Equal(
            (0, "start", CutEdgeAudit.Unexplained),
            (0, "end", CutEdgeAudit.WordLongerThanMax),
            (1, "start", CutEdgeAudit.NoWordTimings),
            (2, "start", CutEdgeAudit.Unexplained));
    }

    [Fact]
    public void The_floor_probe_a_floor_of_7_seconds_is_never_cut_under_by_the_cap()
    {
        // Floors of 7 s, target 15 s, three 12 s spans each holding a 2 s and a 9.8 s unit: the first unit end is under the floor.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 12, "a"), Span(20, 32, "b"), Span(40, 52, "c"), Span(60, 61, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 2, SentenceUnitKind.Sentence), new(2.2, 12, SentenceUnitKind.Sentence), new(20.2, 22, SentenceUnitKind.Sentence), new(22.2, 32, SentenceUnitKind.Sentence), new(40.2, 42, SentenceUnitKind.Sentence), new(42.2, 52, SentenceUnitKind.Sentence), new(60, 61, SentenceUnitKind.Sentence)]
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, [7, 7, 7, 0], 15);

        fit.Take(3).Should().OnlyContain(f => f.End - f.Start >= 7 - 1e-6, "the narration floor holds");
        report.OverrunSec.Should().BeGreaterThan(report.OverrunCapSec, "the floors force the overrun");
        report.Spans.Where(r => r.Index < 3).Select(r => r.Reason).Should().OnlyContain(r => r == UnitLengthFit.OverCapFloor, "an overrun past the cap is named");
    }

    [Fact]
    public void Nine_one_sentence_spans_asked_for_a_third_of_their_length_name_every_overrun_past_the_cap()
    {
        var spans = new List<(double, double, int, IReadOnlyList<string>)>();
        var unitList = new List<SpeechUnit>();
        for (int i = 0; i < 9; i++)
        {
            spans.Add(Span(i * 20, i * 20 + 10, $"s{i}"));
            unitList.Add(new SpeechUnit(i * 20 + 0.2, i * 20 + 9.8, SentenceUnitKind.Sentence));
        }

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = unitList }, null, 30);

        report.OverrunSec.Should().BeGreaterThan(report.OverrunCapSec);
        report.Spans.Where(r => r.FittedSec > 5).Select(r => r.Reason).Should().OnlyContain(r => r == UnitLengthFit.OverCapSingleUnit);
        fit.Should().OnlyContain(f => f.End - f.Start >= 9.6 - 1e-6, "no unit is cut");
    }

    [Fact]
    public void The_step_back_takes_the_nearer_boundary_and_never_goes_under_the_minimum_span()
    {
        // Planned end at 9.9 s of a 12 s span: the unit ending at 10 is the nearer boundary (not the one at 2.0).
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 12, "a"), Span(20, 21, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 2, SentenceUnitKind.Clause), new(2.2, 10, SentenceUnitKind.Clause), new(10.2, 12, SentenceUnitKind.Sentence)]
        };

        (var fit, _) = UnitLengthFit.Plan(spans, units, null, 10.9);
        fit[0].End.Should().BeApproximately(10, 1e-6);

        // A 0.4 s unit end is under the minimum span: the step back cannot use it.
        var tiny = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0.05, 0.4, SentenceUnitKind.Clause), new(0.5, 12, SentenceUnitKind.Sentence)] };
        (var fit2, _) = UnitLengthFit.Plan(spans, tiny, null, 5);
        fit2[0].End.Should().BeGreaterThanOrEqualTo(TargetLengthPlanner.MinSpanSec);
    }

    [Fact]
    public void A_source_without_units_is_named_no_units()
    {
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 6, "a"), Span(10, 12, "last") };
        (_, UnitFitReport report) = UnitLengthFit.Plan(spans, new Dictionary<int, IReadOnlyList<SpeechUnit>>(), null, 5);
        report.Spans.Single().Reason.Should().Be(UnitLengthFit.NoUnits);
    }

    [Fact]
    public void An_editor_keep_that_loses_all_its_footage_is_named()
    {
        var before = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { (0, 10, 0, ["k1", "k2"]) };
        var after = new List<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> { (0, 4, 0, ["k1", "k2"]) };
        var ranges = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 3, 0), ["k2"] = (6, 10, 0) };

        UnitLengthFit.KeepsWithoutFootage(before, after, ranges).Should().ContainSingle()
            .Which.Should().Be(new KeepWithoutFootage("k2", UnitLengthFit.TrimmedByFit));
    }

    [Fact]
    public void G07_shape_a_merged_span_is_split_at_its_keeps_and_each_keeps_tail_is_trimmed_until_the_cap_holds()
    {
        // One merged span of three keeps of ~10 s each (a sentence of 4 s, then one of 5.5 s, in each) and a 1 s end card;
        // the target of 20 s would end the span inside k1, which loses k2 and k3. The keep boundary stops that, and the cap bites.
        var spans = new List<(double, double, int, IReadOnlyList<string>)>
        {
            (0, 30, 0, new[] { "k1", "k2", "k3" }), Span(60, 61, "last")
        };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 4, SentenceUnitKind.Sentence), new(4.3, 9.7, SentenceUnitKind.Sentence), new(10.2, 14, SentenceUnitKind.Sentence), new(14.3, 19.7, SentenceUnitKind.Sentence), new(20.2, 24, SentenceUnitKind.Sentence), new(24.3, 29.7, SentenceUnitKind.Sentence), new(60, 61, SentenceUnitKind.Sentence)]
        };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 10, 0), ["k2"] = (10, 20, 0), ["k3"] = (20, 30, 0), ["last"] = (60, 61, 0) };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 20, keeps);

        fit.Count.Should().BeGreaterThan(2, "the merged span is split at its keeps");
        UnitLengthFit.KeepsWithoutFootage(spans, fit, keeps).Should().BeEmpty("no keep ends with zero footage");
        fit.Take(fit.Count - 1).Should().OnlyContain(f => f.End - f.Start >= TargetLengthPlanner.MinSpanSec - 1e-6);
        report.OverrunSec.Should().BeLessThanOrEqualTo(report.OverrunCapSec + 1e-6, "the cap holds after the keep tails are trimmed");
        report.Spans.Select(r => r.Reason).Should().Contain(UnitLengthFit.TrimmedInsideMergedSpan);
        report.Spans.Where(r => r.Reason == UnitLengthFit.TrimmedInsideMergedSpan && r.OriginIds.Count == 1).Select(r => r.OriginIds[0]).Should().NotBeEmpty("each trimmed keep is named");
        foreach (var s in fit)
            units[0].Any(u => u.StartSec + 1e-3 < s.End && s.End < u.EndSec - 1e-3).Should().BeFalse($"every cut point is a unit end (end {s.End})");
    }

    [Fact]
    public void A_merged_span_still_over_the_cap_with_every_keep_at_its_minimum_is_named()
    {
        // Two keeps, each a single 6 s sentence: no unit end earlier than each keep's minimum, so nothing can be trimmed.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { (0, 12, 0, new[] { "k1", "k2" }), Span(30, 31, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0.2, 5.8, SentenceUnitKind.Sentence), new(6.2, 11.8, SentenceUnitKind.Sentence), new(30, 31, SentenceUnitKind.Sentence)] };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 6, 0), ["k2"] = (6, 12, 0), ["last"] = (30, 31, 0) };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 6, keeps);

        UnitLengthFit.KeepsWithoutFootage(spans, fit, keeps).Should().BeEmpty();
        report.Spans.Select(r => r.Reason).Should().Contain(r => r == UnitLengthFit.OverCapKeepBoundary || r == UnitLengthFit.OverCapKeepMinimum, "the overrun is named");
    }

    [Fact]
    public void G15_shape_four_claims_each_keep_footage_when_the_target_is_tight()
    {
        var spans = new List<(double, double, int, IReadOnlyList<string>)>
        {
            (0, 10, 0, new[] { "c1", "c2" }), (20, 30, 0, new[] { "c3", "c4" }), Span(40, 41, "end")
        };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 2.5, SentenceUnitKind.Sentence), new(2.8, 4.8, SentenceUnitKind.Sentence), new(5.2, 7.5, SentenceUnitKind.Sentence), new(7.8, 9.8, SentenceUnitKind.Sentence), new(20.2, 22.5, SentenceUnitKind.Sentence), new(22.8, 24.8, SentenceUnitKind.Sentence), new(25.2, 27.5, SentenceUnitKind.Sentence), new(27.8, 29.8, SentenceUnitKind.Sentence), new(40, 41, SentenceUnitKind.Sentence)]
        };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)>
        {
            ["c1"] = (0, 5, 0),
            ["c2"] = (5, 10, 0),
            ["c3"] = (20, 25, 0),
            ["c4"] = (25, 30, 0),
            ["end"] = (40, 41, 0)
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 12, keeps);

        UnitLengthFit.KeepsWithoutFootage(spans, fit, keeps).Should().BeEmpty("no claim ends with zero footage");
        report.OverrunSec.Should().BeLessThanOrEqualTo(report.OverrunCapSec + 1e-6, "the overrun falls to the cap");
    }

    [Fact]
    public void A_split_span_never_ends_past_its_edited_end_and_never_yields_a_zero_length_piece()
    {
        // The last sentence ends 0.5 ms past the editor's end; two keeps start together at 6 s.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { (0, 12, 0, new[] { "k1", "k2", "k2b" }), Span(30, 31, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0.2, 5.8, SentenceUnitKind.Sentence), new(6.2, 12.0005, SentenceUnitKind.Sentence), new(30, 31, SentenceUnitKind.Sentence)] };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)>
        {
            ["k1"] = (0, 6, 0),
            ["k2"] = (6, 12, 0),
            ["k2b"] = (6, 12, 0),
            ["last"] = (30, 31, 0)
        };

        (var fit, _) = UnitLengthFit.Plan(spans, units, null, 6, keeps);

        fit.Should().OnlyContain(f => f.End - f.Start > 1e-3, "no zero-length span reaches the later stages");
        fit.Where(f => f.Start < 12).Max(f => f.End).Should().BeLessThanOrEqualTo(12 + 1e-9, "no piece ends past the editor's own end");
    }

    [Fact]
    public void P3_shape_a_step_back_never_leaves_the_program_further_under_the_target_than_it_was_over()
    {
        // A 20 s span (units 0-2 and 2.2-19.8) and a 5 s end card, target 20: the nearer boundary is 19.8 (total 24.8, 2.8 over the
        // 22 s limit). Going back to 2 s would give 7 s, 13 s under the target. The forward end stays and is named.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { Span(0, 20, "a"), Span(30, 35, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new(0.2, 2, SentenceUnitKind.Sentence), new(2.2, 19.8, SentenceUnitKind.Sentence), new(30, 35, SentenceUnitKind.Sentence)]
        };

        (var fit, UnitFitReport report) = UnitLengthFit.Plan(spans, units, null, 20);

        fit[0].End.Should().BeApproximately(19.8, 1e-6);
        report.UnderrunSec.Should().Be(0);
        report.OverrunSec.Should().BeApproximately(4.8, 1e-6);
        report.Spans.Single(r => r.Index == 0).Reason.Should().Be(UnitLengthFit.OverCapNearerThanStepBack);
    }

    [Fact]
    public void A_keeps_whole_range_runs_from_its_first_element_to_its_last()
    {
        var idTimes = new Dictionary<string, (double Start, double End, int SourceIndex)>
        {
            ["s1"] = (2, 4, 0),
            ["s2"] = (4, 6, 0),
            ["s3"] = (6, 9, 0),
            ["x1"] = (0, 1, 1)
        };
        var keeps = new List<VideoEditKeepSpan> { new() { FromId = "s1", ToId = "s3" }, new() { FromId = "s2", ToId = "x1" }, new() { FromId = "nope", ToId = "s2" } };

        var ranges = ReelBolt.WorkflowEngine.Execution.StepExecutors.VideoCompileStepExecutor.BuildKeepRanges(keeps, idTimes);

        ranges.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, (double, double, int)>("s1", (2, 9, 0)));
    }

    [Fact]
    public void P5d_shape_overlapping_keeps_never_make_a_piece_under_the_minimum()
    {
        // Keep a 0-20 s and keep b starting at 0.4 s coalesced into one span: splitting at b would leave a 0.4 s piece, so b
        // shares a's piece.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { (0, 20, 0, new[] { "a", "b" }), Span(40, 41, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0.2, 9.8, SentenceUnitKind.Sentence), new(10.2, 19.8, SentenceUnitKind.Sentence), new(40, 41, SentenceUnitKind.Sentence)] };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["a"] = (0, 20, 0), ["b"] = (0.4, 20, 0), ["last"] = (40, 41, 0) };

        (var fit, _) = UnitLengthFit.Plan(spans, units, null, 12, keeps);

        fit.Should().OnlyContain(f => f.End - f.Start >= TargetLengthPlanner.MinSpanSec - 1e-6);
    }

    [Fact]
    public void A_keep_folded_into_a_neighbours_piece_keeps_its_origin_id_in_list_order()
    {
        // k2b starts with k2; kx has no range on this source. Both ids still reach a piece, the owners stay first.
        var spans = new List<(double, double, int, IReadOnlyList<string>)> { (0, 12, 0, new[] { "k1", "k2", "k2b", "kx" }), Span(30, 31, "last") };
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new(0.2, 5.8, SentenceUnitKind.Sentence), new(6.2, 11.8, SentenceUnitKind.Sentence), new(30, 31, SentenceUnitKind.Sentence)] };
        var keeps = new Dictionary<string, (double Start, double End, int SourceIndex)> { ["k1"] = (0, 6, 0), ["k2"] = (6, 12, 0), ["k2b"] = (6, 12, 0), ["last"] = (30, 31, 0) };

        (var fit, _) = UnitLengthFit.Plan(spans, units, null, 6, keeps);

        var ids = fit.SelectMany(f => f.OriginIds).ToList();
        ids.Should().Contain(["k1", "k2", "k2b", "kx"]);
        fit.First().OriginIds.Should().StartWith(["k1"]);
        fit.Single(f => f.OriginIds.Contains("k2b")).OriginIds.Should().ContainInOrder("k2", "k2b");
    }
}
