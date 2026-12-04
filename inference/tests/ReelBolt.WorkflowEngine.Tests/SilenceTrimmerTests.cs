using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing.Silence;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class SilenceTrimmerTests
{
    private sealed record Gap(double StartSec, double EndSec) : ISilenceGap;

    private static readonly SpokenWordRange[] Between =
    [
        new(1.5, 2.0),
        new(2.5, 3.0)
    ];

    private static SilenceTrimPlan Plan(
        SilencePolicy policy,
        Gap[]? scribe = null,
        Gap[]? fallback = null,
        IReadOnlyList<SpokenWordRange>? words = null) =>
        SilenceTrimmer.Default.Plan(new SilenceTrimRequest(
            policy,
            new SilenceGapCatalogue(scribe, fallback),
            words ?? Between));

    private static Gap[] GapOne(double start, double end) => [new Gap(start, end)];

    [Fact]
    public void Remove_takes_the_gap_whole_and_ripples()
    {
        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: GapOne(2.0, 2.5));

        plan.Ranges.Should().ContainSingle();
        plan.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.5, 1e-9);
        plan.Ranges[0].Kind.Should().Be(SilenceEditKind.Remove);
        plan.Ripples.Should().BeTrue();
        plan.Report.Source.Should().Be(SilenceGapSource.ScribeSpacing);
        plan.Report.GapsConsidered.Should().Be(1);
        plan.Report.GapsTouched.Should().Be(1);
        plan.Report.SecondsRemoved.Should().BeApproximately(0.5, 1e-9);
        plan.Report.SecondsMuted.Should().Be(0);
        plan.Report.LeftAlone.Should().BeEmpty();
    }

    [Fact]
    public void Before_trims_only_silence_that_leads_into_speech_and_After_only_silence_that_follows_it()
    {
        Gap[] leading = GapOne(0.0, 0.8);
        Gap[] trailing = [new Gap(3.0, 3.8)];
        IReadOnlyList<SpokenWordRange> words = [new(0.8, 1.5), new(2.0, 2.5)];

        SilenceTrimPlan before = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.Before), scribe: leading, words: words);
        before.Ranges.Should().ContainSingle();
        before.Ranges[0].StartSec.Should().BeApproximately(0.0, 1e-9);
        before.Report.LeftAlone.Should().BeEmpty();

        SilenceTrimPlan beforeTrailing = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.Before), scribe: trailing, words: words);
        beforeTrailing.Ranges.Should().BeEmpty();
        beforeTrailing.Report.GapsTouched.Should().Be(0);
        beforeTrailing.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.SideNotSelected);

        SilenceTrimPlan afterLeading = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.After), scribe: leading, words: words);
        afterLeading.Ranges.Should().BeEmpty();
        afterLeading.Report.LeftAlone.Single().Reason.Should().Be(SilenceGapLeftAloneReason.SideNotSelected);

        SilenceTrimPlan afterTrailing = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.After), scribe: trailing, words: words);
        afterTrailing.Ranges.Should().ContainSingle();

        SilenceTrimPlan both = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.Both), scribe: [.. leading, .. trailing], words: words);
        both.Ranges.Should().HaveCount(2);
        both.Report.GapsTouched.Should().Be(2);
    }

    [Fact]
    public void An_internal_gap_is_trimmed_by_Before_After_and_Both_alike()
    {
        SilenceTrimPlan before = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.Before), scribe: GapOne(2.0, 2.5));
        SilenceTrimPlan after = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.After), scribe: GapOne(2.0, 2.5));
        SilenceTrimPlan both = Plan(new SilencePolicy(SilenceTrimMode.Remove, Sides: SilenceSides.Both), scribe: GapOne(2.0, 2.5));

        before.Ranges.Should().ContainSingle();
        after.Ranges.Should().ContainSingle();
        both.Ranges.Should().ContainSingle();
        before.Ranges[0].Should().Be(after.Ranges[0]);
        after.Ranges[0].Should().Be(both.Ranges[0]);
    }

    [Fact]
    public void Cap_shortens_a_long_gap_to_the_cap_split_evenly_so_the_kept_silence_stays_centred()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Cap, MaxGapMs: 400),
            scribe: GapOne(2.0, 3.0),
            words: [new(1.5, 2.0), new(3.0, 3.5)]);

        plan.Ranges.Should().HaveCount(2);
        plan.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.3, 1e-9);
        plan.Ranges[1].StartSec.Should().BeApproximately(2.7, 1e-9);
        plan.Ranges[1].EndSec.Should().BeApproximately(3.0, 1e-9);
        plan.Report.GapsTouched.Should().Be(1);
        plan.Report.SecondsRemoved.Should().BeApproximately(0.6, 1e-9);
        plan.Ripples.Should().BeTrue();
    }

    [Fact]
    public void Cap_leaves_a_gap_at_or_under_the_cap_alone()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Cap, MaxGapMs: 400),
            scribe: GapOne(2.0, 2.35));

        plan.Ranges.Should().BeEmpty();
        plan.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.CapNotReached);
    }

    [Fact]
    public void Cap_needs_a_maximum_and_reports_it_when_missing()
    {
        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Cap), scribe: GapOne(2.0, 3.0));

        plan.Ranges.Should().BeEmpty();
        plan.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.CapNotConfigured);
    }

    [Fact]
    public void PadMs_is_the_floor_of_the_cap()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Cap, PadMs: 300, MaxGapMs: 200),
            scribe: GapOne(2.0, 2.6),
            words: [new(1.5, 2.0), new(2.6, 3.0)]);

        plan.Ranges.Should().HaveCount(2);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.15, 1e-9);
        plan.Ranges[1].StartSec.Should().BeApproximately(2.45, 1e-9);
        plan.Report.SecondsRemoved.Should().BeApproximately(0.3, 1e-9);
    }

    [Fact]
    public void Pad_keeps_the_pad_on_both_sides_of_the_speech_and_removes_the_middle()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Pad, PadMs: 200),
            scribe: GapOne(2.0, 3.0),
            words: [new(1.5, 2.0), new(3.0, 3.5)]);

        plan.Ranges.Should().ContainSingle();
        plan.Ranges[0].StartSec.Should().BeApproximately(2.2, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.8, 1e-9);
        plan.Ranges[0].Kind.Should().Be(SilenceEditKind.Remove);
        plan.Report.SecondsRemoved.Should().BeApproximately(0.6, 1e-9);
    }

    [Fact]
    public void Pad_leaves_a_gap_that_leaves_no_middle_alone()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Pad, PadMs: 200),
            scribe: GapOne(2.0, 2.35));

        plan.Ranges.Should().BeEmpty();
        plan.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.PadConsumesGap);
    }

    [Fact]
    public void Pad_with_no_pad_removes_the_gap_whole()
    {
        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Pad), scribe: GapOne(2.0, 2.5));

        plan.Ranges.Should().ContainSingle();
        plan.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.5, 1e-9);
    }

    [Fact]
    public void Mute_produces_audio_only_ranges_with_no_ripple()
    {
        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Mute),
            scribe: GapOne(2.0, 2.6),
            words: [new(1.5, 2.0), new(2.6, 3.0)]);

        plan.Ranges.Should().ContainSingle();
        plan.Ranges[0].Kind.Should().Be(SilenceEditKind.Mute);
        plan.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(2.6, 1e-9);
        plan.Ripples.Should().BeFalse();
        plan.Report.SecondsMuted.Should().BeApproximately(0.6, 1e-9);
        plan.Report.SecondsRemoved.Should().Be(0);
    }

    [Fact]
    public void Mute_only_mutes_the_selected_side()
    {
        Gap[] leading = GapOne(0.0, 0.8);
        IReadOnlyList<SpokenWordRange> words = [new(0.8, 1.5)];

        SilenceTrimPlan before = Plan(new SilencePolicy(SilenceTrimMode.Mute, Sides: SilenceSides.Before), scribe: leading, words: words);
        SilenceTrimPlan after = Plan(new SilencePolicy(SilenceTrimMode.Mute, Sides: SilenceSides.After), scribe: leading, words: words);

        before.Ranges.Should().ContainSingle();
        after.Ranges.Should().BeEmpty();
    }

    [Fact]
    public void The_three_hundred_millisecond_floor_is_the_boundary_not_a_strict_upper_bound()
    {
        SilenceTrimPlan under = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: GapOne(2.0, 2.299));
        SilenceTrimPlan at = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: GapOne(2.0, 2.3));
        SilenceTrimPlan lowered = Plan(new SilencePolicy(SilenceTrimMode.Remove, MinSilenceMs: 200), scribe: GapOne(2.0, 2.299));

        under.Ranges.Should().BeEmpty();
        under.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.BelowMinSilence);
        at.Ranges.Should().ContainSingle();
        lowered.Ranges.Should().ContainSingle();
    }

    [Fact]
    public void The_default_policy_is_Remove_with_a_three_hundred_millisecond_floor_and_both_sides()
    {
        SilencePolicy policy = new();

        policy.Mode.Should().Be(SilenceTrimMode.Remove);
        policy.MinSilenceMs.Should().Be(300);
        policy.Sides.Should().Be(SilenceSides.Both);
    }

    [Fact]
    public void Scribe_gaps_win_and_the_analysis_silences_are_the_fallback()
    {
        Gap[] scribe = GapOne(2.0, 2.5);
        Gap[] fallback = [new Gap(4.0, 4.5)];

        SilenceTrimPlan usingScribe = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: scribe, fallback: fallback);
        usingScribe.Report.Source.Should().Be(SilenceGapSource.ScribeSpacing);
        usingScribe.Ranges.Should().ContainSingle();
        usingScribe.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);

        SilenceTrimPlan usingFallback = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: [], fallback: fallback, words: [new(4.5, 5.0)]);
        usingFallback.Report.Source.Should().Be(SilenceGapSource.AnalysisFallback);
        usingFallback.Ranges.Should().ContainSingle();
        usingFallback.Ranges[0].StartSec.Should().BeApproximately(4.0, 1e-9);

        SilenceTrimPlan none = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: [], fallback: []);
        none.Report.Source.Should().Be(SilenceGapSource.None);
        none.Ranges.Should().BeEmpty();
        none.Report.GapsConsidered.Should().Be(0);
    }

    [Fact]
    public void A_gap_that_would_clip_speech_is_left_alone_and_says_so()
    {
        IReadOnlyList<SpokenWordRange> words = [new(1.9, 2.2), new(2.4, 2.8)];

        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: GapOne(2.0, 2.5), words: words);

        plan.Ranges.Should().BeEmpty();
        plan.Report.GapsTouched.Should().Be(0);
        plan.Report.LeftAlone.Should().ContainSingle()
            .Which.Reason.Should().Be(SilenceGapLeftAloneReason.WouldClipSpeech);
    }

    [Fact]
    public void A_fallback_silence_that_would_clip_speech_is_left_alone_too()
    {
        IReadOnlyList<SpokenWordRange> words = [new(1.9, 2.2), new(2.4, 2.8)];

        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: [], fallback: GapOne(2.0, 2.5), words: words);

        plan.Report.Source.Should().Be(SilenceGapSource.AnalysisFallback);
        plan.Ranges.Should().BeEmpty();
        plan.Report.LeftAlone.Single().Reason.Should().Be(SilenceGapLeftAloneReason.WouldClipSpeech);
    }

    [Fact]
    public void A_cap_that_would_clip_speech_leaves_the_whole_gap_alone()
    {
        IReadOnlyList<SpokenWordRange> words = [new(1.5, 2.0), new(2.1, 2.5), new(2.9, 3.5)];

        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Cap, MaxGapMs: 200),
            scribe: GapOne(2.0, 3.0),
            words: words);

        plan.Ranges.Should().BeEmpty();
        plan.Report.LeftAlone.Single().Reason.Should().Be(SilenceGapLeftAloneReason.WouldClipSpeech);
    }

    [Fact]
    public void A_gap_that_only_touches_speech_is_not_a_clip()
    {
        SilenceTrimPlan plan = Plan(new SilencePolicy(SilenceTrimMode.Remove), scribe: GapOne(2.0, 2.5));

        plan.Ranges.Should().ContainSingle();
        plan.Report.LeftAlone.Should().BeEmpty();
    }

    [Fact]
    public void Overlapping_ranges_are_merged_but_each_gap_is_still_counted_once()
    {
        Gap[] gaps = [new Gap(2.0, 2.6), new Gap(2.4, 3.0)];

        SilenceTrimPlan plan = Plan(
            new SilencePolicy(SilenceTrimMode.Remove),
            scribe: gaps,
            words: [new(1.5, 2.0), new(3.0, 3.5)]);

        plan.Ranges.Should().ContainSingle();
        plan.Ranges[0].StartSec.Should().BeApproximately(2.0, 1e-9);
        plan.Ranges[0].EndSec.Should().BeApproximately(3.0, 1e-9);
        plan.Report.GapsTouched.Should().Be(2);
        plan.Report.SecondsRemoved.Should().BeApproximately(1.0, 1e-9);
    }

    [Fact]
    public void A_non_finite_word_is_rejected_rather_than_poisoning_the_index()
    {
        Action act = () => Plan(
            new SilencePolicy(),
            scribe: GapOne(2.0, 2.5),
            words: [new(1.0, double.NaN), new(2.1, 2.4)]);

        act.Should().Throw<ArgumentException>().WithMessage("*finite bounds*");
    }

    [Theory]
    [InlineData(double.NaN, 2.0)]
    [InlineData(1.0, double.NaN)]
    [InlineData(double.PositiveInfinity, 2.0)]
    [InlineData(1.0, double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity, 2.0)]
    [InlineData(1.0, double.NegativeInfinity)]
    public void A_word_with_a_non_finite_bound_is_rejected(double start, double end)
    {
        Action act = () => Plan(
            new SilencePolicy(),
            scribe: GapOne(2.0, 2.5),
            words: [new(start, end), new(2.1, 2.4)]);

        act.Should().Throw<ArgumentException>().WithMessage("*finite bounds*");
    }

    [Fact]
    public void A_scribe_catalogue_above_the_gap_limit_is_refused_with_the_limit_and_count()
    {
        Gap[] gaps = [.. Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource + 1).Select(i => new Gap(i * 0.5, i * 0.5 + 0.4))];

        Action act = () => Plan(new SilencePolicy(), scribe: gaps);

        SilenceGapLimitExceededException refusal = act.Should().Throw<SilenceGapLimitExceededException>().Which;
        refusal.Limit.Should().Be(SilenceTrimmer.MaxGapsPerSource);
        refusal.Count.Should().Be(SilenceTrimmer.MaxGapsPerSource + 1);
        refusal.Catalogue.Should().Be(SilenceGapSource.ScribeSpacing);
        refusal.Message.Should().Contain(SilenceTrimmer.MaxGapsPerSource.ToString());
        refusal.Message.Should().Contain((SilenceTrimmer.MaxGapsPerSource + 1).ToString());
    }

    [Fact]
    public void An_analysis_catalogue_above_the_gap_limit_names_that_source()
    {
        Gap[] gaps = [.. Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource + 1).Select(i => new Gap(i * 0.5, i * 0.5 + 0.4))];

        Action act = () => Plan(new SilencePolicy(), scribe: [], fallback: gaps);

        SilenceGapLimitExceededException refusal = act.Should().Throw<SilenceGapLimitExceededException>().Which;
        refusal.Catalogue.Should().Be(SilenceGapSource.AnalysisFallback);
        refusal.Count.Should().Be(SilenceTrimmer.MaxGapsPerSource + 1);
    }

    [Fact]
    public void A_catalogue_at_the_gap_limit_is_accepted()
    {
        Gap[] gaps = [.. Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource).Select(i => new Gap(i * 0.5, i * 0.5 + 0.4))];

        SilenceTrimPlan plan = Plan(new SilencePolicy(), scribe: gaps);

        plan.Report.GapsConsidered.Should().Be(SilenceTrimmer.MaxGapsPerSource);
    }

    [Fact]
    public void Planning_twenty_thousand_gaps_against_a_hundred_thousand_words_stays_bounded()
    {
        Gap[] gaps = [.. Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource).Select(i => new Gap(i * 0.5, i * 0.5 + 0.4))];
        SpokenWordRange[] words = [.. Enumerable.Range(0, 100_000).Select(i => new SpokenWordRange(1_000_000 + i * 0.01, 1_000_000 + i * 0.01 + 0.005))];

        Stopwatch stopwatch = Stopwatch.StartNew();
        SilenceTrimPlan plan = Plan(new SilencePolicy(), scribe: gaps, words: words);
        stopwatch.Stop();

        plan.Report.GapsTouched.Should().Be(SilenceTrimmer.MaxGapsPerSource);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void The_shared_planner_is_one_instance_behind_the_interface()
    {
        ISilenceTrimmer trimmer = SilenceTrimmer.Default;

        trimmer.Should().BeSameAs(SilenceTrimmer.Default);
    }
}
