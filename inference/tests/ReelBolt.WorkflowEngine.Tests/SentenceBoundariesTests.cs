#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Workflows;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>The shared sentence and clause boundary rule: punctuation plus measured pauses, word timings as the frame source.</summary>
public class SentenceBoundariesTests
{
    /// <summary>Words of a text, 0.3 s each, with <paramref name="gap"/> seconds between them; <paramref name="gaps"/> overrides a gap after a word index.</summary>
    private static List<SentenceWord> Words(string text, double gap = 0.05, Dictionary<int, double>? gaps = null)
    {
        List<SentenceWord> words = [];
        double t = 0;
        string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            words.Add(new SentenceWord(t, t + 0.3, tokens[i]));
            t += 0.3 + (gaps is not null && gaps.TryGetValue(i, out double g) ? g : gap);
        }

        return words;
    }

    private static IReadOnlyList<SpeechUnit> Units(List<SentenceWord> words, params SentenceSilence[] silences) =>
        SentenceBoundaries.Resolve(words, silences, 60);

    [Fact]
    public void English_sentences_end_at_terminal_punctuation()
    {
        IReadOnlyList<SpeechUnit> units = Units(Words("Hello there. How are you? I am fine!"));
        units.Select(u => u.EndKind).Should().OnlyContain(k => k == SentenceUnitKind.Sentence);
        units.Should().HaveCount(3);
        units[0].StartSec.Should().Be(0);
        units[0].EndSec.Should().BeApproximately(0.65, 1e-9);
    }

    [Fact]
    public void Italian_sentences_with_closing_quotes_and_ellipsis_end_at_the_mark()
    {
        IReadOnlyList<SpeechUnit> units = Units(Words("Ha detto \"vieni qui.\" Poi e partito... Davvero? «Si»."));
        units.Should().HaveCount(4);
        units.Should().OnlyContain(u => u.EndKind == SentenceUnitKind.Sentence);
    }

    [Fact]
    public void An_abbreviation_or_an_initial_is_not_a_sentence_end_unless_a_pause_follows()
    {
        Units(Words("Il dott. Rossi parla con J. Smith adesso.")).Should().ContainSingle();
        Units(Words("Il dott. Rossi parla.", gaps: new() { [1] = 0.6 })).Should().HaveCount(2);
        Units(Words("Parla il dott. Rossi", gaps: new() { [2] = 0.5 })).Should().HaveCount(2);
    }

    [Fact]
    public void A_clause_comma_is_a_boundary_only_with_a_pause_after_it()
    {
        Units(Words("When we arrived, the lights went out.")).Should().ContainSingle();

        IReadOnlyList<SpeechUnit> units = Units(Words("When we arrived, the lights went out.", gaps: new() { [2] = SentenceBoundaries.ClausePauseSec + 0.01 }));
        units.Should().HaveCount(2);
        units[0].EndKind.Should().Be(SentenceUnitKind.Clause);
        units[1].EndKind.Should().Be(SentenceUnitKind.Sentence);
    }

    [Fact]
    public void A_run_on_sentence_is_split_only_by_its_pause()
    {
        // No punctuation at all: one breath of 0.5 s is the only boundary.
        IReadOnlyList<SpeechUnit> units = Units(Words("so we went to the market and then we came home", gaps: new() { [5] = 0.5 }));
        units.Should().HaveCount(2);
        units[0].EndSec.Should().BeApproximately(5 * 0.35 + 0.3, 1e-9);
        units.All(u => u.EndKind is SentenceUnitKind.Clause or SentenceUnitKind.Sentence).Should().BeTrue();

        // A pause below the pause-only threshold splits nothing.
        Units(Words("so we went to the market and then we came home", gaps: new() { [5] = SentenceBoundaries.PauseOnlySec - 0.05 })).Should().ContainSingle();
    }

    [Fact]
    public void A_measured_silence_longer_than_the_word_gap_counts_as_the_pause()
    {
        // The words are 0.15 s apart but the silence analysis measured 0.5 s of quiet across that gap.
        List<SentenceWord> words = [new(0, 0.3, "one"), new(0.35, 0.65, "two"), new(0.7, 1.0, "three"), new(1.15, 1.45, "four"), new(1.5, 1.8, "five")];
        IReadOnlyList<SpeechUnit> units = Units(words, new SentenceSilence(0.9, 1.4));
        units.Should().HaveCount(2);
        units[0].EndSec.Should().Be(1.0);
        units[1].StartSec.Should().Be(1.15);
    }

    [Fact]
    public void No_transcript_means_pause_only_boundaries()
    {
        IReadOnlyList<SpeechUnit> units = SentenceBoundaries.Resolve(
            [], [new SentenceSilence(2, 2.6), new SentenceSilence(5, 5.2), new SentenceSilence(8, 9)], 12);
        units.Select(u => (u.StartSec, u.EndSec)).Should().Equal((0d, 2d), (2.6, 8d), (9d, 12d));
    }

    [Fact]
    public void A_word_spanning_the_cut_point_widens_the_whole_unit_never_a_boundary_inside_a_word()
    {
        List<SentenceWord> words = Words("Hello there. How are you today?");
        IReadOnlyList<SpeechUnit> units = Units(words);
        (double s, double e) = SentenceBoundaries.Widen(units, words[3].StartSec + 0.1, words[4].StartSec + 0.1);
        s.Should().Be(units[1].StartSec);
        e.Should().Be(units[1].EndSec);
        units.SelectMany(u => new[] { u.StartSec, u.EndSec }).Should().OnlyContain(b => words.Any(w => w.StartSec == b || w.EndSec == b));
    }

    [Fact]
    public void A_boundary_in_a_pause_or_outside_speech_is_left_alone()
    {
        List<SentenceWord> words = Words("Hello there. How are you?", gaps: new() { [1] = 0.5 });
        IReadOnlyList<SpeechUnit> units = Units(words);
        double inPause = (units[0].EndSec + units[1].StartSec) / 2;
        SentenceBoundaries.Widen(units, inPause, inPause + 0.01).Should().Be((inPause, inPause + 0.01));
        SentenceBoundaries.Widen(units, 50, 55).Should().Be((50d, 55d));
    }

    [Fact]
    public void Resolve_is_deterministic_and_order_independent()
    {
        List<SentenceWord> words = Words("Hello there. How are you? Fine.");
        string a = string.Join("|", Units(words));
        string b = string.Join("|", Units([.. words.AsEnumerable().Reverse()]));
        a.Should().Be(b);
    }

    [Fact]
    public void Words_with_no_length_give_no_boundaries_instead_of_throwing()
    {
        List<SentenceWord> zero = [new(1, 1, "a."), new(2, 1.5, "b"), new(3, 3, "c")];
        Action resolve = () => SentenceBoundaries.Resolve(zero, [], 60);
        resolve.Should().NotThrow();
        SentenceBoundaries.Resolve(zero, [], 60).Should().BeEmpty();
    }

    [Fact]
    public void One_abbreviation_list_no_es_st_are_words_not_abbreviations()
    {
        // "No." / "es." / "St." used to be treated as abbreviations; now a full stop after them ends the sentence.
        Units(Words("I said no. Then we left.")).Should().HaveCount(2);
        Units(Words("Siamo qui, es. Poi usciamo.")).Should().HaveCount(2);
    }

    [Fact]
    public void An_ellipsis_followed_by_a_capital_or_the_end_is_a_sentence_end()
    {
        Units(Words("Wait... What happened? Nothing\u2026 Really.")).Should().HaveCount(4);
        Units(Words("I do not know\u2026")).Should().ContainSingle().Which.EndKind.Should().Be(SentenceUnitKind.Sentence);
        Units(Words("So it ended...")).Should().ContainSingle();
    }

    [Fact]
    public void An_ellipsis_followed_by_a_lowercase_word_is_a_hesitation_not_a_boundary()
    {
        Units(Words("I was... thinking about it all day.")).Should().ContainSingle();
        Units(Words("Well\u2026 maybe we should go. Fine.")).Should().HaveCount(2);
        // A real breath after the hesitation is still a pause boundary, with or without the dots.
        Units(Words("I was... thinking about it.", gaps: new() { [1] = 0.6 })).Should().HaveCount(2);
    }

    [Fact]
    public void The_seam_service_gives_exactly_the_static_rule_and_marks_each_unit_by_its_end()
    {
        ISentenceBoundaries seam = new SentenceBoundariesService();
        List<SentenceWord> words = Words("When we arrived, the lights went out. Fine.", gaps: new() { [2] = 0.3 });
        seam.Resolve(words, [], 60).Should().Equal(SentenceBoundaries.Resolve(words, [], 60));
        seam.Resolve(words, [], 60).Select(u => u.EndKind).Should().Equal(SentenceUnitKind.Clause, SentenceUnitKind.Sentence, SentenceUnitKind.Sentence);
        seam.Widen(seam.Resolve(words, [], 60), 0.4, 0.5).Should().Be(SentenceBoundaries.Widen(SentenceBoundaries.Resolve(words, [], 60), 0.4, 0.5));
    }

    [Fact]
    public void F03_shaped_unpunctuated_speech_is_split_only_by_its_breaths()
    {
        // A transcript with no punctuation at all: three breaths of different length, only the long ones are boundaries.
        IReadOnlyList<SpeechUnit> units = Units(Words("so I started the company then it grew fast and we hired people and moved offices later",
            gaps: new() { [4] = 0.6, [8] = 0.2, [12] = 0.55 }));
        units.Should().HaveCount(3);
        units.Select(u => u.EndKind).Should().OnlyContain(k => k == SentenceUnitKind.Clause || k == SentenceUnitKind.Sentence);
    }
}
