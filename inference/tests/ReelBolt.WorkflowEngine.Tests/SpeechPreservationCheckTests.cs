#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>S48: does the edit preserve what was said. Words are 0.5 s each, back to back, so word i spans [i*0.5, i*0.5+0.5).</summary>
public sealed class SpeechPreservationCheckTests
{
    private static List<SpeechWord> Words(string text, int src = 0, double offset = 0) =>
        text.Split(' ').Select((w, i) => new SpeechWord(offset + i * 0.5, offset + i * 0.5 + 0.5, w, src)).ToList();

    /// <summary>Kept span over word indexes [first, last] (inclusive).</summary>
    private static KeptSpeechSpan Span(int first, int last, int src = 0, double offset = 0) =>
        new(offset + first * 0.5, offset + (last + 1) * 0.5, src);

    private const string En = "Open the settings panel. Click the save button. Then close the window now.";
    // 4 + 4 + 5 words: sentence 0 = w0..3, sentence 1 = w4..7, sentence 2 = w8..12.
    private const string It = "Apri il pannello delle impostazioni. Premi il pulsante salva. Poi chiudi la finestra adesso.";

    [Theory]
    [InlineData(En, 3)]
    [InlineData(It, 4)]
    public void Whole_sentences_in_source_order_pass(string text, int firstSentenceLastWord)
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(text), [Span(0, firstSentenceLastWord)]);
        r.Fails.Should().BeFalse();
        r.IncompleteSentences.Should().BeEmpty();
        r.JoinedFragments.Should().BeEmpty();
        r.Reordered.Should().BeEmpty();
    }

    [Theory]
    [InlineData(En)]
    [InlineData(It)]
    public void A_span_ending_inside_a_sentence_is_incomplete(string text)
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(text), [Span(0, 2)]);
        r.IncompleteSentences.Should().ContainSingle().Which.EndsInside.Should().BeTrue();
        r.Fails.Should().BeTrue();
    }

    [Theory]
    [InlineData(En)]
    [InlineData(It)]
    public void A_span_starting_inside_a_sentence_is_incomplete(string text)
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(text), [Span(2, 3)]);
        r.IncompleteSentences.Should().ContainSingle().Which.StartsInside.Should().BeTrue();
        r.Fails.Should().BeTrue();
    }

    [Theory]
    [InlineData(En, 3, 4, 7)]
    [InlineData(It, 4, 5, 8)]
    public void Kept_sentences_out_of_source_order_are_reordered_unless_permitted(string text, int s0End, int s1First, int s1Last)
    {
        List<SpeechWord> words = Words(text);
        KeptSpeechSpan[] spans = [Span(s1First, s1Last), Span(0, s0End)];

        SpeechPreservationResult denied = SpeechPreservationCheck.Check(words, spans);
        denied.Reordered.Should().ContainSingle();
        denied.Fails.Should().BeTrue();

        SpeechPreservationResult allowed = SpeechPreservationCheck.Check(words, spans, reorderPermitted: true);
        allowed.Reordered.Should().ContainSingle("the fact is still reported");
        allowed.Fails.Should().BeFalse("the brief asked for it");
    }

    [Fact]
    public void Two_non_adjacent_fragments_abutting_are_a_joined_sentence()
    {
        // "Open the settings" + "button. Then ..." : the first ends mid-sentence, the second starts mid-sentence.
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(En), [Span(0, 1), Span(6, 7)]);
        r.JoinedFragments.Should().ContainSingle();
        r.Fails.Should().BeTrue();
    }

    [Fact]
    public void Two_fragments_that_are_adjacent_in_the_source_are_not_joined()
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(En), [Span(0, 1), Span(2, 3)]);
        r.JoinedFragments.Should().BeEmpty();
        r.Fails.Should().BeFalse();
    }

    [Fact]
    public void Dropped_meaning_share_is_reported_and_does_not_fail()
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(En), [Span(0, 3)]);
        r.TotalSentences.Should().Be(3);
        r.KeptSentences.Should().Be(1);
        r.DroppedMeaningSentences.Should().Be(2);
        r.DroppedMeaningShare.Should().BeApproximately(2.0 / 3, 0.001);
        r.Fails.Should().BeFalse();
    }

    [Fact]
    public void Nothing_dropped_reads_zero()
    {
        SpeechPreservationCheck.Check(Words(En), [Span(0, 12)]).DroppedMeaningShare.Should().Be(0);
    }

    [Fact]
    public void An_unpunctuated_source_is_not_judged()
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words("open the settings panel click save"), [Span(0, 2)]);
        r.TotalSentences.Should().Be(0);
        r.Fails.Should().BeFalse();
    }

    [Fact]
    public void Sources_are_checked_independently()
    {
        List<SpeechWord> words = Words(En, 0).Concat(Words(It, 1)).ToList();
        SpeechPreservationResult r = SpeechPreservationCheck.Check(words, [Span(4, 7, 0), Span(0, 4, 1)]);
        r.Reordered.Should().BeEmpty("sources have their own order");
        r.Fails.Should().BeFalse();
    }

    // Synthetic wikilink-style tutorial narration (written for this test). Sentences: w0-7, w8-18, w19-25, w26-33.
    private const string Tutorial = "To make a wikilink, type two square brackets. Then write the name of the page you want to link. "
        + "Close the link with two more brackets. The text turns blue when the page exists.";

    [Fact]
    public void A_tutorial_narration_cut_mid_sentence_fails_like_calibration_F03()
    {
        // Keeps "Then write the name of" (w8-12, cut after "of") and jumps to "turns blue when the page exists." (w28-33,
        // starting at "turns"): both ends sit inside a sentence and the two fragments read as "Then write the name of turns blue ...".
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(Tutorial), [Span(8, 12), Span(28, 33)]);
        r.Fails.Should().BeTrue();
        r.IncompleteSentences.Should().HaveCount(2);
        r.JoinedFragments.Should().ContainSingle();
        r.ToNode()["fails"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void The_same_tutorial_cut_on_sentence_edges_passes()
    {
        SpeechPreservationCheck.Check(Words(Tutorial), [Span(8, 18), Span(26, 33)]).Fails.Should().BeFalse();
    }

    [Fact]
    public void Random_cuts_inside_interview_sentences_fail_like_calibration_F01()
    {
        // Synthetic interview speech. Sentences: w0-6, w7-15, w16-24, w25-31. Every kept span starts and ends mid-sentence.
        const string interview = "I started volunteering about ten years ago. Most of our work happens in small local groups. "
            + "People rarely believe how much gets done on weekends. We simply keep showing up every week.";
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(interview), [Span(3, 10), Span(18, 21), Span(27, 30)]);
        r.Fails.Should().BeTrue();
        r.IncompleteSentences.Count.Should().BeGreaterThanOrEqualTo(3);
        r.JoinedFragments.Should().HaveCount(2);
    }

    [Fact]
    public void Sparse_terminal_marks_make_the_punctuation_unreliable_and_skip_the_check()
    {
        string text = string.Join(' ', Enumerable.Repeat("word", 79)) + " end.";
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(text), [Span(10, 20)]);
        r.PunctuationReliable.Should().BeFalse();
        r.TotalSentences.Should().Be(0);
        r.Fails.Should().BeFalse();
        r.ToNode()["punctuationReliable"]!.GetValue<bool>().Should().BeFalse();
        SpeechPreservationCheck.Check(Words(En), [Span(0, 3)]).PunctuationReliable.Should().BeTrue();
    }

    [Fact]
    public void A_word_clipped_at_a_span_edge_counts_as_cut_but_a_hair_of_slack_is_tolerated()
    {
        List<SpeechWord> words = Words(En);
        SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.03, 2.03)]).Fails.Should().BeFalse("30 ms is inside the tolerance");
        SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.2, 2.0)]).IncompleteSentences.Should().ContainSingle("the first word is clipped");
    }

    [Fact]
    public void The_node_carries_indices_and_counts_only_no_transcript_text()
    {
        string json = SpeechPreservationCheck.Check(Words(Tutorial), [Span(8, 12), Span(28, 33)]).ToNode().ToJsonString();
        json.Should().NotContain("wikilink").And.NotContain("brackets").And.NotContain("Then");
    }

    [Fact]
    public void A_contiguous_split_through_a_word_gives_no_facts()
    {
        // Split at 0.75 s: word 1 spans 0.5-1.0 and straddles the shot-start split; the stretch is one continuous piece.
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(En), [new KeptSpeechSpan(0, 0.75), new KeptSpeechSpan(0.75, 2.0)]);
        r.Fails.Should().BeFalse();
        r.IncompleteSentences.Should().BeEmpty();
        r.JoinedFragments.Should().BeEmpty();
    }

    [Fact]
    public void A_real_gap_through_a_word_still_cuts_it()
    {
        SpeechPreservationResult r = SpeechPreservationCheck.Check(Words(En), [new KeptSpeechSpan(0, 0.75), new KeptSpeechSpan(0.9, 2.0)]);
        r.Fails.Should().BeTrue();
        r.IncompleteSentences.Should().NotBeEmpty();
    }

    [Fact]
    public void A_cut_on_a_clause_boundary_counts_as_complete()
    {
        // "First we open the menu," then a 0.3 s breath, then "and pick save." The comma-plus-pause is a clause end.
        List<SpeechWord> words =
        [
            new(0.0, 0.5, "First"), new(0.5, 1.0, "we"), new(1.0, 1.5, "open"), new(1.5, 2.0, "the"), new(2.0, 2.5, "menu,"),
            new(2.8, 3.3, "and"), new(3.3, 3.8, "pick"), new(3.8, 4.3, "save.")
        ];
        SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.0, 2.6)]).Fails.Should().BeFalse("the comma pause is a place to cut");
        SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.0, 1.8)]).Fails.Should().BeTrue("mid-clause is not");
    }

    [Fact]
    public void A_hesitation_ellipsis_is_not_a_boundary_so_keeping_the_whole_sentence_is_clean()
    {
        // "I was... thinking about it." then a second sentence; the ellipsis before a lowercase word is not a place to cut.
        const string text = "I was... thinking about it. Then we left.";
        SpeechPreservationCheck.Check(Words(text), [Span(0, 4)]).Fails.Should().BeFalse("the first sentence is kept whole");
        SpeechPreservationCheck.Check(Words(text), [Span(0, 1)]).IncompleteSentences.Should().NotBeEmpty("cutting at the hesitation is mid-sentence");
    }

    [Fact]
    public void Three_hundred_words_with_one_terminal_mark_are_unreliable_and_a_short_clause_text_is_reliable()
    {
        string text = string.Join(' ', Enumerable.Repeat("word", 299)) + " end.";
        SpeechPreservationCheck.Check(Words(text), [Span(10, 20)]).PunctuationReliable.Should().BeFalse();
        // 12 words with one mark: shorter than 40 words, one terminal mark is enough.
        const string shortText = "First we open the menu and then we pick save now.";
        SpeechPreservationCheck.Check(Words(shortText), [Span(0, 9)]).PunctuationReliable.Should().BeTrue();
    }

    [Fact]
    public void Overlapping_speakers_never_throw_and_still_report()
    {
        // Speaker B's word "really" (0.6-1.7) starts before the first sentence's last word ends and runs past it, so it
        // sits inside no unit. A span edge on it must not throw.
        List<SpeechWord> words =
        [
            new(0.0, 0.5, "We"), new(0.5, 1.0, "open"), new(1.0, 1.5, "it."),
            new(0.6, 1.7, "really"),
            new(2.0, 2.5, "Then"), new(2.5, 3.0, "close"), new(3.0, 3.5, "it.")
        ];
        SpeechPreservationResult edgeOnOverlap = null!;
        Action act = () => edgeOnOverlap = SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(1.2, 3.5)]);
        act.Should().NotThrow();
        edgeOnOverlap.TotalSentences.Should().BeGreaterThan(0);

        Action end = () => SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.0, 1.7)]);
        end.Should().NotThrow();
        SpeechPreservationCheck.Check(words, [new KeptSpeechSpan(0.0, 3.5)]).Fails.Should().BeFalse("everything kept is clean");
    }

    [Fact]
    public void The_authors_own_order_is_never_a_reorder_failure()
    {
        VideoCompileStepConfig asListed = new VideoCompileStepConfig(1, new ExtractInputRef(ExtractInputSource.Previous), 1) with { KeepOrder = VideoKeepOrder.AsListed };
        asListed.ReorderPermitted.Should().BeTrue();
        SpeechPreservationCheck.Check(Words(En), [Span(4, 7), Span(0, 3)], reorderPermitted: asListed.ReorderPermitted).Fails.Should().BeFalse();
        SpeechPreservationCheck.Check(Words(En), [Span(4, 7), Span(0, 3)], reorderPermitted: false).Fails.Should().BeTrue();
    }
}
