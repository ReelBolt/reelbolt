#nullable enable
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The film ends on a sentence or clause boundary, and the end snap never drops a span.</summary>
public class SentenceEndSnapTests
{
    private static (double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds) Span(double s, double e, string id) => (s, e, 0, [id]);

    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> Units() =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new SpeechUnit(1, 5, SentenceUnitKind.Sentence), new SpeechUnit(5.3, 9.3, SentenceUnitKind.Sentence), new SpeechUnit(9.6, 13.6, SentenceUnitKind.Sentence)]
        };

    private static readonly IReadOnlyDictionary<int, double> Duration = new Dictionary<int, double> { [0] = 60 };

    [Fact]
    public void A_last_span_ending_mid_sentence_moves_to_the_nearest_boundary_and_keeps_every_span()
    {
        var input = new[] { Span(1, 5, "a"), Span(5.3, 9.2, "b") };
        var (spans, report) = SentenceEndSnap.Apply(input, Units(), Duration, 8);
        spans.Should().HaveCount(2);
        spans.Select(s => s.OriginIds[0]).Should().Equal("a", "b");
        spans[^1].End.Should().BeApproximately(9.45, 1e-9);
        report["status"]!.GetValue<string>().Should().Be("snapped");
    }

    [Fact]
    public void When_no_boundary_fits_the_widened_end_is_used_and_all_spans_are_kept()
    {
        // Widening 9.2 to the end of its sentence passes 1.1 x 6.0, so it is the nearest boundary anyway and every earlier span is kept.
        var (spans, report) = SentenceEndSnap.Apply([Span(1, 5, "a"), Span(5.3, 9.2, "b")], Units(), Duration, 6.0);
        spans[^1].End.Should().BeApproximately(9.45, 1e-9);
        report["status"]!.GetValue<string>().Should().Be("snapped");
    }

    [Fact]
    public void No_boundary_within_the_bound_ends_at_the_nearest_one_and_reports_the_overrun()
    {
        var (spans, report) = SentenceEndSnap.Apply([Span(5.3, 9.2, "b")], Units(), Duration, 1.7);
        spans.Should().ContainSingle().Which.End.Should().BeApproximately(9.45, 1e-9);
        report["reason"]!.GetValue<string>().Should().Be("no_boundary_within_target_tolerance");
        report["lengthOverrunSec"]!.GetValue<double>().Should().BeGreaterThan(0);
    }

    [Fact]
    public void An_end_already_on_a_boundary_is_untouched()
    {
        var (spans, report) = SentenceEndSnap.Apply([Span(5.3, 9.3, "b")], Units(), Duration, null);
        spans[0].End.Should().Be(9.3);
        report["status"]!.GetValue<string>().Should().Be("on_boundary");
    }

    [Fact]
    public void Without_a_transcript_the_span_is_kept_and_the_reason_is_reported()
    {
        var (spans, report) = SentenceEndSnap.Apply([Span(5.3, 7.0, "b")], new Dictionary<int, IReadOnlyList<SpeechUnit>>(), Duration, 8);
        spans[0].End.Should().Be(7.0);
        report["reason"]!.GetValue<string>().Should().Be("no_speech_units");
    }

    [Fact]
    public void A_chosen_span_is_never_shortened_past_its_own_last_full_sentence()
    {
        // The span 5.3 -> 13.5 holds the whole second sentence (ends 9.3) and part of the third (9.6 -> 13.6).
        // The end goes forward to 13.75 (within 0.30 s). A move back to 9.45 would drop 4 s the editor kept, so it never happens.
        var (spans, _) = SentenceEndSnap.Apply([Span(1, 5, "a"), Span(5.3, 13.5, "b")], Units(), Duration, 8.0);
        spans.Should().HaveCount(2);
        spans[^1].End.Should().BeGreaterThanOrEqualTo(9.3);
        spans[^1].End.Should().BeApproximately(13.75, 1e-9);
    }

    [Fact]
    public void The_end_moves_only_to_the_unit_it_is_in_or_one_unit_back()
    {
        // 12.0 is 1.75 s from the end of its unit and 2.55 s from the previous one: neither is within the 0.30 s reach, so the end stays.
        var (spans, report) = SentenceEndSnap.Apply([Span(1, 12.0, "a")], Units(), Duration, null);
        spans[0].End.Should().Be(12.0);
        report["reason"]!.GetValue<string>().Should().Be("unit_end_out_of_reach");
    }

    [Fact]
    public void An_end_in_silence_after_the_last_word_is_left_alone()
    {
        // Probe: span 20..40, the last word ends at 21; the 19 s of closing picture stays.
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(18, 21, SentenceUnitKind.Sentence)] };
        var (spans, report) = SentenceEndSnap.Apply([Span(20, 40, "a")], units, Duration, null);
        spans[0].End.Should().Be(40);
        report["status"]!.GetValue<string>().Should().Be("on_boundary");
    }

    [Fact]
    public void An_end_on_the_speech_safe_tail_stays_where_it_is()
    {
        var (spans, report) = SentenceEndSnap.Apply([Span(5.3, 9.45, "b")], Units(), Duration, null);
        spans[0].End.Should().Be(9.45);
        report["status"]!.GetValue<string>().Should().Be("on_boundary");
    }

    [Fact]
    public void A_forward_snap_lands_on_the_word_end_plus_the_tail()
    {
        var (spans, _) = SentenceEndSnap.Apply([Span(5.3, 9.2, "b")], Units(), Duration, null);
        spans[0].End.Should().BeApproximately(9.3 + SentenceEndSnap.TailSec, 1e-9);
    }

    [Fact]
    public void The_back_move_is_bounded_in_seconds()
    {
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>>
        {
            [0] = [new SpeechUnit(1, 2, SentenceUnitKind.Sentence), new SpeechUnit(20, 40, SentenceUnitKind.Sentence)]
        };
        // The previous unit is too far back, and the unit end (40.15) is far past the 0.30 s forward reach: the end stays, and says why.
        var (spans, report) = SentenceEndSnap.Apply([Span(0.5, 30, "a")], units, Duration, 10);
        spans[0].End.Should().Be(30);
        report["reason"]!.GetValue<string>().Should().Be("unit_end_out_of_reach");
    }

    [Fact]
    public void A_beat_synced_end_is_measured_not_moved()
    {
        var (spans, report) = SentenceEndSnap.Apply([Span(5.3, 8.0, "b")], Units(), Duration, null, allowMove: false);
        spans[0].End.Should().Be(8.0);
        report["reason"]!.GetValue<string>().Should().Be("beat_synced");
        report["onBoundary"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void The_length_check_uses_the_retimed_program()
    {
        // Last span plays at 2x: widening to 9.45 adds ~0.8 s of program, so the 8.0 s target (limit 8.8) still fits.
        var (_, report) = SentenceEndSnap.Apply([Span(1, 5, "a"), Span(5.3, 8.0, "b")], Units(), Duration, 6.0, speeds: [1.0, 2.0]);
        report.ContainsKey("lengthOverrunSec").Should().BeFalse();
    }

    private static IReadOnlyDictionary<int, IReadOnlyList<SpeechUnit>> ProbeUnits() =>
        new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(0, 4, SentenceUnitKind.Sentence), new SpeechUnit(10, 20, SentenceUnitKind.Sentence)] };

    [Fact]
    public void A_the_end_does_not_jump_forward_past_the_reach_and_put_back_footage_the_editor_cut()
    {
        var input = new[] { Span(0, 4, "a"), Span(10, 15.5, "b") };

        var (spans, report) = SentenceEndSnap.Apply(input, ProbeUnits(), Duration, null);

        spans[^1].End.Should().Be(15.5);
        report["status"]!.GetValue<string>().Should().Be("unsnapped");
        report["reason"]!.GetValue<string>().Should().Be("unit_end_out_of_reach");
    }

    [Fact]
    public void B_the_end_never_moves_into_footage_another_span_of_the_same_source_plays()
    {
        var input = new[] { Span(17, 19, "a"), Span(10, 15.5, "b") };

        var (spans, report) = SentenceEndSnap.Apply(input, ProbeUnits(), Duration, null);

        spans[^1].End.Should().Be(15.5);
        spans.Select(s => (s.Start, s.End)).Should().Equal((17.0, 19.0), (10.0, 15.5));
        report["status"]!.GetValue<string>().Should().Be("unsnapped");
        report["reason"]!.GetValue<string>().Should().Be("unit_end_in_footage_of_another_span");
    }

    [Fact]
    public void A_forward_move_inside_the_reach_still_happens_and_one_into_another_spans_footage_does_not()
    {
        var (near, nearReport) = SentenceEndSnap.Apply(new[] { Span(0, 4, "a"), Span(10, 19.9, "b") }, ProbeUnits(), Duration, null);
        near[^1].End.Should().BeApproximately(20.15, 1e-9);
        nearReport["status"]!.GetValue<string>().Should().Be("snapped");

        var (blocked, blockedReport) = SentenceEndSnap.Apply(new[] { Span(20.1, 22, "x"), Span(10, 19.9, "b") }, ProbeUnits(), Duration, null);
        blocked[^1].End.Should().Be(19.9);
        blockedReport["reason"]!.GetValue<string>().Should().Be("unit_end_in_footage_of_another_span");
    }

    [Fact]
    public void The_forward_move_never_passes_the_source_end()
    {
        var shortSource = new Dictionary<int, double> { [0] = 20.05 };
        var (spans, _) = SentenceEndSnap.Apply(new[] { Span(0, 4, "a"), Span(10, 19.9, "b") }, ProbeUnits(), shortSource, null);
        spans[^1].End.Should().BeLessThanOrEqualTo(20.05 + 1e-9);
    }

    [Fact]
    public void The_back_move_never_drops_more_than_the_reach_of_the_editors_footage()
    {
        // Two units (1.0-2.4 and 4.0-5.6); the editor's last cut is at 4.8 inside the second. The previous unit's end (2.55 with the
        // tail) is 2.25 s back, and the unit end (5.75) 0.95 s ahead: both out of reach, so the cut stays at 4.8.
        var units = new Dictionary<int, IReadOnlyList<SpeechUnit>> { [0] = [new SpeechUnit(1.0, 2.4, SentenceUnitKind.Sentence), new SpeechUnit(4.0, 5.6, SentenceUnitKind.Sentence)] };

        var (spans, report) = SentenceEndSnap.Apply([Span(1.0, 4.8, "a")], units, Duration, null);

        spans[0].End.Should().Be(4.8);
        report["status"]!.GetValue<string>().Should().Be("unsnapped");
        report["reason"]!.GetValue<string>().Should().Be("unit_end_out_of_reach");
    }
}
