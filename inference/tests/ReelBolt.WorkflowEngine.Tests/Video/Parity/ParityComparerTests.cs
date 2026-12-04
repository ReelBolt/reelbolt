using System;
using System.IO;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.WorkflowEngine.Services.Video.Parity;
using ReelBolt.WorkflowEngine.Services.Video.Quality;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Video.Parity;

public class ParityComparerTests
{
    private static ParityFacts Facts(
        double duration = 30,
        double lufs = -16,
        double peak = -2,
        double contrast = 7,
        double[]? cuts = null,
        FrozenRun[]? frozen = null) =>
        new(duration, 30,
            new LoudnessFacts(lufs, peak, 8, Array.Empty<(double, double)>(), duration, true, true),
            frozen ?? Array.Empty<FrozenRun>(),
            contrast,
            cuts ?? new[] { 5.0, 12.5, 21.0 });

    private static ParityVerdict Fact(ParityReport r, string fact) => r.Facts.Single(f => f.Fact == fact).Verdict;
    private static ParityVerdict Row(ParityReport r, string feature) => r.Features.Single(f => f.Feature == feature).Verdict;

    private static ParityFeatureEvidence Ev(string feature, ParityVerdict v) => new(feature, v, "test evidence");

    [Fact]
    public void Identical_facts_are_faithful_for_every_fact()
    {
        var r = ParityComparer.Compare("run-1", Facts(), Facts());
        r.Facts.Should().OnlyContain(f => f.Verdict == ParityVerdict.Faithful);
    }

    [Fact]
    public void Every_coverage_row_gets_one_parity_row()
    {
        var r = ParityComparer.Compare("run-1", Facts(), Facts());
        r.Features.Select(f => f.Feature).Should().BeEquivalentTo(LineageConfigCoverage.Table.Keys);
        r.Features.Should().OnlyContain(f => Enum.IsDefined(f.Verdict));
    }

    [Fact]
    public void Duration_within_one_frame_is_faithful_and_a_few_frames_is_approximate()
    {
        Fact(ParityComparer.Compare("r", Facts(), Facts(duration: 30.03)), "duration").Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", Facts(), Facts(duration: 30.08)), "duration").Should().Be(ParityVerdict.Approximate);
        Fact(ParityComparer.Compare("r", Facts(), Facts(duration: 31)), "duration").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Cut_count_mismatch_is_missing_and_a_one_frame_shift_is_faithful()
    {
        Fact(ParityComparer.Compare("r", Facts(), Facts(cuts: new[] { 5.0, 12.5 })), "cuts").Should().Be(ParityVerdict.Missing);
        Fact(ParityComparer.Compare("r", Facts(), Facts(cuts: new[] { 5.02, 12.5, 21.0 })), "cuts").Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", Facts(), Facts(cuts: new[] { 5.5, 12.5, 21.0 })), "cuts").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Two_films_with_no_cuts_measured_on_both_sides_are_faithful()
    {
        Fact(ParityComparer.Compare("r", Facts(cuts: Array.Empty<double>()), Facts(cuts: Array.Empty<double>())), "cuts")
            .Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", Facts(cuts: Array.Empty<double>()), Facts()), "cuts").Should().Be(ParityVerdict.Missing);
    }

    // Rule 1: an unmeasured compile fact is Missing, never Faithful (and a measured one still grades).
    [Fact]
    public void Rule1_an_unmeasured_compile_fact_is_missing_and_a_measured_one_is_not()
    {
        var blind = Facts() with { Loudness = null, FrozenRuns = null, FrameContrastSpread = null, CutTimesSec = null };
        var r = ParityComparer.Compare("r", blind, Facts());
        new[] { "loudness", "frozen_frames", "frame_contrast_spread", "cuts" }.Should().OnlyContain(f => Fact(r, f) == ParityVerdict.Missing);
        r.Facts.Single(f => f.Fact == "cuts").Detail.Should().Contain("compile");

        var measured = ParityComparer.Compare("r", Facts(), Facts());
        new[] { "loudness", "frozen_frames", "frame_contrast_spread", "cuts" }.Should().OnlyContain(f => Fact(measured, f) == ParityVerdict.Faithful);

        // Both sides unmeasured is still Missing, not Faithful.
        Fact(ParityComparer.Compare("r", blind, blind), "frame_contrast_spread").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Rule1_a_shadow_that_was_not_measured_is_missing()
    {
        var blind = Facts() with { Loudness = null, FrozenRuns = null, FrameContrastSpread = null, CutTimesSec = null };
        var r = ParityComparer.Compare("r", Facts(), blind);
        new[] { "loudness", "frozen_frames", "frame_contrast_spread", "cuts" }.Should().OnlyContain(f => Fact(r, f) == ParityVerdict.Missing);
    }

    // Rule 2: a failed loudness read is Missing with its reason; a film with no sound on both sides is a measured fact.
    [Fact]
    public void Rule2_a_failed_loudness_measurement_is_missing_with_the_reason()
    {
        var failed = Facts() with { Loudness = null, Unmeasured = new System.Collections.Generic.Dictionary<string, string> { ["loudness"] = "ffmpeg ebur128 exited with code 1" } };
        var r = ParityComparer.Compare("r", Facts(), failed);
        Fact(r, "loudness").Should().Be(ParityVerdict.Missing);
        r.Facts.Single(f => f.Fact == "loudness").Detail.Should().Contain("exited with code 1");

        // The failure on the compile side is reported the same way.
        Fact(ParityComparer.Compare("r", failed, Facts()), "loudness").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Rule2_an_integrated_loudness_that_is_null_while_audio_exists_is_missing_but_no_audio_on_both_sides_is_faithful()
    {
        var noInteg = Facts() with { Loudness = new LoudnessFacts(null, null, null, Array.Empty<(double, double)>(), 30, true, false) };
        Fact(ParityComparer.Compare("r", Facts(), noInteg), "loudness").Should().Be(ParityVerdict.Missing);
        Fact(ParityComparer.Compare("r", noInteg, noInteg), "loudness").Should().Be(ParityVerdict.Missing);

        var silent = Facts() with { Loudness = new LoudnessFacts(null, null, null, Array.Empty<(double, double)>(), 30, false, false) };
        Fact(ParityComparer.Compare("r", silent, silent), "loudness").Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", silent, Facts()), "loudness").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Loudness_bands_are_one_lu_faithful_and_two_lu_approximate()
    {
        Fact(ParityComparer.Compare("r", Facts(), Facts(lufs: -16.8)), "loudness").Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", Facts(), Facts(lufs: -17.6)), "loudness").Should().Be(ParityVerdict.Approximate);
        Fact(ParityComparer.Compare("r", Facts(), Facts(lufs: -19.5)), "loudness").Should().Be(ParityVerdict.Missing);
    }

    // Rule 3: a feature is graded only on evidence for that feature; film-wide facts alone leave it Missing.
    [Fact]
    public void Rule3_a_feature_with_no_evidence_is_missing_even_when_every_film_fact_matches()
    {
        var r = ParityComparer.Compare("r", Facts(), Facts());
        r.Facts.Should().OnlyContain(f => f.Verdict == ParityVerdict.Faithful);
        Row(r, "MusicDucking").Should().Be(ParityVerdict.Missing);
        Row(r, "CaptionStyle").Should().Be(ParityVerdict.Missing);
        r.Features.Single(f => f.Feature == "CaptionStyle").Detail.Should().Contain("no per-feature evidence");
    }

    [Fact]
    public void Rule3_explicit_evidence_grades_its_own_feature_and_irrelevant_rows_are_not_applicable()
    {
        var r = ParityComparer.Compare("r", Facts(), Facts(),
            evidence: new[] { Ev("MusicDucking", ParityVerdict.Faithful), Ev("CaptionStyle", ParityVerdict.Missing) });
        Row(r, "MusicDucking").Should().Be(ParityVerdict.Faithful);
        Row(r, "CaptionStyle").Should().Be(ParityVerdict.Missing);
        Row(r, "MusicFadeInMs").Should().Be(ParityVerdict.Missing);   // no evidence for this one
        Row(r, "Crf").Should().Be(ParityVerdict.NotApplicable);
    }

    [Fact]
    public void Faithful_evidence_is_capped_by_a_contradicting_film_fact()
    {
        var faithful = new[] { Ev("MusicDucking", ParityVerdict.Faithful) };
        // 5 LU apart: the loudness fact is Missing, so MusicDucking cannot be Faithful.
        var gap = ParityComparer.Compare("r", Facts(), Facts(lufs: -21), evidence: faithful);
        Row(gap, "MusicDucking").Should().Be(ParityVerdict.Missing);
        gap.Features.Single(f => f.Feature == "MusicDucking").Detail.Should().Contain("capped by the film-wide loudness fact");
        // 1.6 LU apart: Approximate.
        Row(ParityComparer.Compare("r", Facts(), Facts(lufs: -17.6), evidence: faithful), "MusicDucking").Should().Be(ParityVerdict.Approximate);
        // A fact that matches does not lower it.
        Row(ParityComparer.Compare("r", Facts(), Facts(), evidence: faithful), "MusicDucking").Should().Be(ParityVerdict.Faithful);
        // A fact that could not be measured caps it too.
        var failed = Facts() with { Loudness = null, Unmeasured = new System.Collections.Generic.Dictionary<string, string> { ["loudness"] = "timed out" } };
        Row(ParityComparer.Compare("r", Facts(), failed, evidence: faithful), "MusicDucking").Should().Be(ParityVerdict.Missing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Duplicate_and_conflicting_evidence_keeps_the_worst_verdict_in_either_order(bool reversed)
    {
        ParityFeatureEvidence[] Order(params ParityFeatureEvidence[] e) => reversed ? e.Reverse().ToArray() : e;

        var mixed = ParityComparer.Compare("r", Facts(), Facts(), evidence: Order(
            Ev("CaptionStyle", ParityVerdict.Faithful), Ev("CaptionStyle", ParityVerdict.Missing), Ev("CaptionStyle", ParityVerdict.Approximate)));
        Row(mixed, "CaptionStyle").Should().Be(ParityVerdict.Missing);
        mixed.Features.Single(f => f.Feature == "CaptionStyle").Detail.Should().Contain("conflicting evidence");

        Row(ParityComparer.Compare("r", Facts(), Facts(), evidence: Order(
            Ev("CaptionStyle", ParityVerdict.Faithful), Ev("CaptionStyle", ParityVerdict.Approximate))), "CaptionStyle")
            .Should().Be(ParityVerdict.Approximate);

        Row(ParityComparer.Compare("r", Facts(), Facts(), evidence: Order(
            Ev("CaptionStyle", ParityVerdict.Faithful), Ev("CaptionStyle", ParityVerdict.Faithful))), "CaptionStyle")
            .Should().Be(ParityVerdict.Faithful);
    }

    [Fact]
    public void Evidence_carrying_not_applicable_is_refused()
    {
        var act = () => ParityComparer.Compare("r", Facts(), Facts(), evidence: new[] { Ev("CaptionStyle", ParityVerdict.NotApplicable) });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void An_unknown_frame_rate_makes_duration_and_cuts_missing_never_a_guess()
    {
        var unknownFps = Facts() with { FrameRate = 0 };
        var shadowUnknown = ParityComparer.Compare("r", Facts(), unknownFps);
        Fact(shadowUnknown, "duration").Should().Be(ParityVerdict.Missing);
        Fact(shadowUnknown, "cuts").Should().Be(ParityVerdict.Missing);
        Fact(ParityComparer.Compare("r", unknownFps, Facts()), "duration").Should().Be(ParityVerdict.Missing);
        Fact(ParityComparer.Compare("r", Facts(), Facts()), "duration").Should().Be(ParityVerdict.Faithful);
    }

    [Fact]
    public void Rule3_evidence_from_film_facts_is_never_better_than_approximate()
    {
        var facts = ParityComparer.Compare("r", Facts(), Facts()).Facts;
        var ev = ParityComparer.EvidenceFromFacts(new[] { "MusicDucking", "CaptionStyle" }, facts);
        ev.Should().OnlyContain(e => e.Verdict == ParityVerdict.Approximate);

        var bad = ParityComparer.Compare("r", Facts(), Facts(lufs: -21)).Facts;
        ParityComparer.EvidenceFromFacts(new[] { "MusicDucking" }, bad).Single().Verdict.Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void A_feature_the_shadow_renders_only_approximately_grades_approximate_with_that_reason_even_when_all_else_matches()
    {
        var approx = new System.Collections.Generic.Dictionary<string, string> { ["OverlayFontSizePct"] = "title placed by an expression" };
        var evidence = ParityComparer.EvidenceFromApproximations(approx);
        var r = ParityComparer.Compare("r", Facts(), Facts(), evidence: evidence);
        Row(r, "OverlayFontSizePct").Should().Be(ParityVerdict.Approximate);
        r.Features.Single(f => f.Feature == "OverlayFontSizePct").Detail.Should().Contain("title placed by an expression");
        Row(r, "CaptionStyle").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void Evidence_for_a_name_outside_the_coverage_table_is_refused()
    {
        var act = () => ParityComparer.Compare("r", Facts(), Facts(), evidence: new[] { Ev("NotAFeature", ParityVerdict.Faithful) });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Fallback_and_marked_rows_are_never_better_than_approximate()
    {
        var r = ParityComparer.Compare("r", Facts(), Facts(),
            evidence: new[] { Ev("GraphicsPlan", ParityVerdict.Faithful), Ev("TransitionPolicy", ParityVerdict.Faithful) });
        Row(r, "GraphicsPlan").Should().Be(ParityVerdict.Approximate);
        Row(r, "TransitionPolicy").Should().Be(ParityVerdict.Approximate);
    }

    [Fact]
    public void Frozen_picture_is_graded_by_total_seconds_not_only_by_new_runs()
    {
        var compile = Facts(frozen: new[] { new FrozenRun(10, 12) });
        // The same run, 3 s longer in the shadow: overlaps, but 3 s more frozen picture.
        Fact(ParityComparer.Compare("r", compile, Facts(frozen: new[] { new FrozenRun(10, 15) })), "frozen_frames").Should().Be(ParityVerdict.Missing);
        // A new short run: approximate. A shorter one than the compile's: faithful.
        Fact(ParityComparer.Compare("r", Facts(), Facts(frozen: new[] { new FrozenRun(4, 4.8) })), "frozen_frames").Should().Be(ParityVerdict.Approximate);
        Fact(ParityComparer.Compare("r", compile, Facts(frozen: new[] { new FrozenRun(10, 11) })), "frozen_frames").Should().Be(ParityVerdict.Faithful);
        Fact(ParityComparer.Compare("r", Facts(), Facts(frozen: new[] { new FrozenRun(4, 8) })), "frozen_frames").Should().Be(ParityVerdict.Missing);
    }

    [Fact]
    public void A_contrast_drop_is_graded_and_two_flat_films_cannot_be_called_faithful()
    {
        Fact(ParityComparer.Compare("r", Facts(), Facts(contrast: 3)), "frame_contrast_spread").Should().Be(ParityVerdict.Missing);
        Fact(ParityComparer.Compare("r", Facts(contrast: 1.05), Facts(contrast: 1.04)), "frame_contrast_spread").Should().Be(ParityVerdict.Approximate);
    }

    [Fact]
    public void Markdown_lists_every_feature_and_names_not_applicable_rows()
    {
        var md = ParityComparer.ToMarkdown(ParityComparer.Compare("run-9", Facts(), Facts()));
        md.Should().Contain("# Parity run-9").And.Contain("not_applicable");
        foreach (var key in LineageConfigCoverage.Table.Keys)
        {
            md.Should().Contain($"| {key} |");
        }
    }
}
