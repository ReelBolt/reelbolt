using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class CutPointScorerTests
{
    private const double NeighbourhoodSec = CutPointWeights.MergeSec + CutPointWeights.ZoneToleranceSec + CutPointWeights.MaxWidenSec;

    private static CutPointScene Phrases(double bed, params (double S, double E)[] speech)
    {
        CutPointScene scene = new() { BedDb = bed };
        foreach ((double s, double e) in speech)
        {
            scene.Speech.Add(new SceneSpeech(s, e));
        }

        return scene;
    }

    [Fact]
    public void A_pause_between_phrases_over_a_quiet_bed_is_found_at_the_minimum_and_is_clean()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.5, 6.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "hello", 1.0, 3.0), CutPointScene.Word(2, "world", 3.5, 6.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));

        CutPointCandidate c = r.Candidates.Single(x => x.TimeSec is > 3.0 and < 3.5);
        c.TimeSec.Should().BeApproximately(3.25, 0.06);
        c.Grade.Should().Be(CutPointFormat.Clean);
        c.Sides.Should().Be(CutPointFormat.SideBoth);
        c.Reasons.WidthMs.Should().BeApproximately(500, 30);
        c.Reasons.GapMs.Should().BeApproximately(500, 1);
        c.Anchors.Should().Contain(["word:w1", "word:w2"]);
    }

    [Fact]
    public void A_pause_over_a_music_bed_that_never_goes_quiet_is_found_relative_to_the_local_level()
    {
        CutPointScene scene = Phrases(-28, (1.0, 3.0), (3.4, 6.0));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));

        CutPointCandidate c = r.Candidates.Single(x => x.TimeSec is > 3.0 and < 3.4);
        c.Reasons.DipDb.Should().BeInRange(12, 18);
        c.Reasons.WidthMs.Should().BeApproximately(400, 30);
    }

    [Fact]
    public void A_steady_bed_with_no_speech_has_no_acoustic_candidate_because_nothing_dips()
    {
        CutPointScene scene = Phrases(-28);

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));

        r.Candidates.Should().BeEmpty();
    }

    [Fact]
    public void A_short_dip_inside_a_word_is_not_a_pause()
    {
        CutPointScene scene = Phrases(-70, (1.0, 2.0), (2.04, 3.0));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));

        r.Candidates.Should().NotContain(c => c.TimeSec > 1.9 && c.TimeSec < 2.2);
    }

    [Fact]
    public void A_recogniser_edge_150_ms_late_is_refined_to_the_acoustic_minimum_and_the_disagreement_is_reported()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "hello.", 1.0, 3.15), CutPointScene.Word(2, "world", 3.75, 6.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));

        CutPointCandidate c = r.Candidates.Single(x => x.TimeSec is > 3.0 and < 3.6);
        c.TimeSec.Should().BeApproximately(3.3, 0.06);
        c.Reasons.SentenceEnd.Should().BeTrue();
        c.Reasons.PhraseEnd.Should().BeNull();
        c.Reasons.Agreement.Should().Be(CutPointFormat.Agree);
        CutPointNoCut word = r.NoCut.First(n => n.Reason == CutPointFormat.ReasonWord);
        word.EndSec.Should().BeLessThan(3.05);
    }

    [Fact]
    public void A_recogniser_gap_with_no_acoustic_dip_is_recogniser_only_and_never_clean()
    {
        CutPointScene scene = Phrases(-28, (0.0, 20.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "so.", 1.0, 3.0), CutPointScene.Word(2, "then", 3.6, 6.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));

        CutPointCandidate c = r.Candidates.Single(x => x.Reasons.Agreement == CutPointFormat.RecogniserOnly);
        c.Grade.Should().NotBe(CutPointFormat.Clean);
        c.TimeSec.Should().BeApproximately(3.3, 0.01);
    }

    [Fact]
    public void A_shot_boundary_in_the_middle_of_a_word_is_a_picture_cut_that_needs_the_sound_carried_across()
    {
        CutPointScene scene = Phrases(-70, (1.0, 4.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "continuing", 1.0, 4.0)];
        List<CutPointBoundary> transitions = [new("cut", 2.4, 2.44, 0.95)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words, transitions: transitions));

        CutPointCandidate c = r.Candidates.Single(x => x.Reasons.ShotBoundary == true);
        c.Sides.Should().Be(CutPointFormat.SidePicture);
        c.Grade.Should().NotBe(CutPointFormat.Clean);
        c.Reasons.CarryAudio.Should().BeTrue();
        c.TimeSec.Should().BeApproximately(2.44, 0.001);
    }

    [Fact]
    public void A_shot_boundary_inside_a_pause_is_clean_for_both()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));
        List<CutPointBoundary> transitions = [new("cut", 3.26, 3.3, 0.95)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, transitions: transitions));

        CutPointCandidate c = r.Candidates.Single(x => x.TimeSec is > 3.0 and < 3.6);
        c.Sides.Should().Be(CutPointFormat.SideBoth);
        c.Grade.Should().Be(CutPointFormat.Clean);
        c.Reasons.ShotBoundary.Should().BeTrue();
    }

    [Fact]
    public void A_shot_boundary_inside_a_word_gap_is_the_same_candidate_on_the_boundary_frame_for_both_sides_and_clean()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.68, 6.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "done", 1.0, 3.0), CutPointScene.Word(2, "next", 3.68, 6.0)];
        List<CutPointBoundary> transitions = [new("cut", 3.2, 3.24, 0.9)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words, transitions: transitions));

        CutPointCandidate c = r.Candidates.Single(x => x.TimeSec is > 3.0 and < 3.68);
        c.TimeSec.Should().BeApproximately(3.24, 0.001);
        c.Sides.Should().Be(CutPointFormat.SideBoth);
        c.Grade.Should().Be(CutPointFormat.Clean);
        c.Reasons.ShotBoundary.Should().BeTrue();
        c.WindowStartSec.Should().BeLessThanOrEqualTo(3.0 + 0.2);
        c.WindowEndSec.Should().BeGreaterThanOrEqualTo(3.5);
    }

    [Fact]
    public void A_shot_boundary_before_the_first_word_or_after_the_last_is_a_pause_and_grades_clean()
    {
        CutPointScene scene = Phrases(-70, (2.0, 4.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "only", 2.0, 4.0)];
        List<CutPointBoundary> transitions = [new("cut", 0.9, 0.94, 0.9)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words, transitions: transitions));

        CutPointCandidate c = r.Candidates.Single(x => x.Reasons.ShotBoundary == true);
        c.Grade.Should().Be(CutPointFormat.Clean);
        c.Sides.Should().Be(CutPointFormat.SideBoth);
    }

    [Fact]
    public void A_shot_boundary_inside_a_word_is_offered_and_never_better_than_risky()
    {
        CutPointScene scene = Phrases(-70, (1.0, 4.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "continuing", 1.0, 4.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words, transitions: [new("cut", 2.4, 2.44, 0.99)]));

        CutPointCandidate c = r.Candidates.Single(x => x.Reasons.ShotBoundary == true);
        c.Grade.Should().Be(CutPointFormat.Risky);
        c.Reasons.InsideWord.Should().BeTrue();
    }

    [Fact]
    public void Property_inside_a_word_is_never_better_than_risky_and_a_window_always_contains_the_time()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            CutPointInputs inputs = RandomScene(seed);
            foreach (CutPointCandidate c in CutPointScorer.Score(inputs).Candidates)
            {
                if (c.Reasons.InsideWord == true)
                {
                    c.Grade.Should().Be(CutPointFormat.Risky, $"seed {seed}: {c.Id} at {c.TimeSec}");
                }

                if (c.WindowStartSec is { } a && c.WindowEndSec is { } b)
                {
                    c.TimeSec.Should().BeInRange(a, b, $"seed {seed}: {c.Id}");
                }
            }
        }
    }

    [Fact]
    public void A_dissolve_is_a_picture_no_cut_range_with_candidates_only_at_its_two_ends()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 9.0));
        List<CutPointBoundary> transitions = [new("dissolve", 5.0, 6.0, 0.9)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, transitions: transitions));

        r.NoCut.Should().Contain(n => n.Reason == "transition:dissolve" && n.StartSec == 5.0 && n.EndSec == 6.0 && n.Scope == CutPointFormat.SidePicture);
        r.Candidates.Where(c => c.Reasons.ShotBoundary == true).Select(c => c.TimeSec).Should().BeEquivalentTo([5.0, 6.0]);
    }

    [Fact]
    public void A_shot_boundary_inside_a_gradual_transitions_own_range_is_not_offered()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 9.0));
        List<CutPointBoundary> transitions = [new("dissolve", 5.0, 6.0, 0.9)];
        List<CutPointSpan> shots = [new("s1", 0, 5.5), new("s2", 5.5, 20)];
        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, shots: shots, transitions: transitions));
        r.Candidates.Where(c => c.Reasons.ShotBoundary == true).Select(c => c.TimeSec).Should().NotContain(5.5);
        r.Candidates.Should().NotContain(c => c.TimeSec > 5.0 && c.TimeSec < 6.0 && c.Reasons.ShotBoundary == true);
    }

    [Fact]
    public void With_no_transcript_the_kind_answers_from_acoustics_and_picture_and_says_speech_was_not_measured()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));

        r.Candidates.Should().NotBeEmpty();
        r.Inputs.Single(i => i.Name == CutPointInputNames.Transcript).State.Should().Be(CutPointFormat.NotMeasured);
        r.Notes.Should().Contain(n => n.Contains("speech was not measured"));
        r.NoCut.Should().NotContain(n => n.Reason == CutPointFormat.ReasonWord);
    }

    [Fact]
    public void A_failed_input_is_named_failed_not_not_measured()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, envelope: false) with { Failed = new HashSet<string> { CutPointInputNames.Acoustics } });

        r.Inputs.Single(i => i.Name == CutPointInputNames.Acoustics).State.Should().Be(CutPointFormat.Failed);
    }

    [Fact]
    public void Text_is_read_but_never_makes_a_no_cut_range()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, texts: [new("t1", 3.0, 5.0)]));

        r.NoCut.Should().NotContain(n => n.Reason != CutPointFormat.ReasonWord);
        r.Candidates.Single(c => c.TimeSec > 3.0 && c.TimeSec < 3.6).Sides.Should().Be(CutPointFormat.SideBoth);
    }

    [Fact]
    public void Movement_is_never_a_no_cut_range_it_annotates_and_the_end_of_a_movement_is_a_candidate()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));
        List<CutPointEvent> events = [new("e1", "camera_move_start", 2.0, null), new("e2", "camera_move_stop", 4.0, null)];
        List<CutPointMotion> motion = [new(8, 9, "high"), new(9, 10, "high"), new(10, 11, "low")];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, events: events, motion: motion));

        r.NoCut.Should().OnlyContain(n => n.Reason == CutPointFormat.ReasonWord);
        r.Candidates.Single(c => c.TimeSec > 3.0 && c.TimeSec < 3.6).Reasons.DuringMovement.Should().BeTrue();
        r.Candidates.Where(c => c.Reasons.AfterMovement == true).Select(c => c.TimeSec).Should().BeEquivalentTo([4.0, 10.0]);
    }

    [Fact]
    public void A_move_longer_than_the_bound_is_continuous_motion_and_the_result_says_so()
    {
        CutPointScene scene = Phrases(-70);
        List<CutPointEvent> events = [new("e1", "camera_move_start", 2.0, null), new("e2", "camera_move_stop", 12.0, null)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, events: events));

        r.Notes.Should().Contain(n => n.Contains("continuous motion"));
    }

    [Fact]
    public void A_dip_at_the_very_start_or_end_of_the_file_is_not_a_cut()
    {
        CutPointScene scene = Phrases(-70, (0.6, 5.0), (5.6, 19.4));

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));

        r.Candidates.Should().OnlyContain(c => c.TimeSec > 0.05 && c.TimeSec < scene.Duration - 0.05);
        r.Candidates.Should().Contain(c => c.TimeSec > 5.0 && c.TimeSec < 5.6);
    }

    [Fact]
    public void A_steady_grid_adds_the_beat_offset_to_a_nearby_candidate_and_an_unsteady_grid_adds_nothing()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));
        double[] beats = Enumerable.Range(0, 20).Select(i => 0.5 * i).ToArray();

        CutPointResult steady = CutPointScorer.Score(CutPointScene.Inputs(scene, beats: new(beats, 4, 0, 0.9, true)));
        CutPointResult loose = CutPointScorer.Score(CutPointScene.Inputs(scene, beats: new(beats, 4, 0, 0.9, false)));

        steady.Candidates.Should().Contain(c => c.Reasons.BeatOffsetMs != null);
        loose.Candidates.Should().OnlyContain(c => c.Reasons.BeatOffsetMs == null);
        loose.Inputs.Single(i => i.Name == CutPointInputNames.Beats).Note.Should().Contain("not steady");
    }

    [Fact]
    public void A_silence_range_with_no_envelope_still_gives_a_candidate_that_cannot_grade_clean()
    {
        CutPointScene scene = Phrases(-70);

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, envelope: false, silences: [new("g1", 4.0, 5.2)]));

        CutPointCandidate c = r.Candidates.Single();
        c.TimeSec.Should().BeApproximately(4.6, 0.001);
        c.Grade.Should().Be(CutPointFormat.Usable);
        c.Anchors.Should().Contain("silence:g1");
    }

    [Fact]
    public void Nothing_measured_claims_nothing_and_says_so()
    {
        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(Phrases(-70), envelope: false));

        r.Candidates.Should().BeEmpty();
        r.Notes.Should().Contain(n => n.Contains("nothing was measured"));
    }

    [Theory]
    [InlineData(100, 20)]
    [InlineData(250, 20)]
    [InlineData(400, 24)]
    public void Score_is_monotonic_in_the_width_of_the_pause(double widthMs, double dipDb)
    {
        double previous = -1;
        foreach (double extra in new[] { 0.0, 60, 120, 200, 320 })
        {
            double score = PauseScore(widthMs + extra, dipDb);
            score.Should().BeGreaterThanOrEqualTo(previous);
            previous = score;
        }
    }

    [Theory]
    [InlineData(200, 8)]
    [InlineData(300, 8)]
    [InlineData(500, 8)]
    public void Score_is_monotonic_in_the_depth_of_the_dip(double widthMs, double startDb)
    {
        double previous = -1;
        foreach (double extra in new[] { 0.0, 4, 8, 12, 20, 30 })
        {
            double score = PauseScore(widthMs, startDb + extra);
            score.Should().BeGreaterThanOrEqualTo(previous);
            previous = score;
        }
    }

    [Fact]
    public void A_sentence_end_outranks_a_mid_phrase_gap_of_the_same_width()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.3, 6.0));

        double sentence = ScoreWith(scene, "done.");
        double midPhrase = ScoreWith(scene, "done");
        double comma = ScoreWith(scene, "done,");

        sentence.Should().BeGreaterThan(midPhrase);
        comma.Should().BeGreaterThan(midPhrase);
        sentence.Should().BeGreaterThan(comma);
    }

    [Fact]
    public void Recogniser_gap_width_only_ever_raises_the_score()
    {
        double previous = -1;
        foreach (double gap in new[] { 0.1, 0.2, 0.3, 0.45, 0.6 })
        {
            CutPointScene scene = Phrases(-28, (0, 20));
            List<CutPointWord> words = [CutPointScene.Word(1, "a", 1.0, 3.0), CutPointScene.Word(2, "b", 3.0 + gap, 6.0)];
            CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));
            double score = r.Candidates.SingleOrDefault()?.Score ?? 0;
            score.Should().BeGreaterThanOrEqualTo(previous);
            previous = score;
        }
    }

    [Fact]
    public void Property_no_candidate_is_inside_a_no_cut_range_of_a_side_it_claims_over_many_random_scenes()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            CutPointInputs inputs = RandomScene(seed);
            CutPointResult r = CutPointScorer.Score(inputs);
            foreach (CutPointCandidate c in r.Candidates)
            {
                c.Score.Should().BeInRange(0, 1);
                foreach (CutPointNoCut n in r.NoCut)
                {
                    bool covers = (n.Scope == CutPointFormat.SideBoth || c.Sides == CutPointFormat.SideBoth || n.Scope == c.Sides)
                        && !(c.Reasons.ShotBoundary == true && n.Scope == CutPointFormat.SidePicture);
                    bool inside = c.TimeSec > n.StartSec + 0.0011 && c.TimeSec < n.EndSec - 0.0011;
                    (covers && inside).Should().BeFalse($"seed {seed}: {c.Id} at {c.TimeSec} sides {c.Sides} is inside {n.Reason} {n.StartSec}-{n.EndSec} scope {n.Scope}");
                }
            }
        }
    }

    [Fact]
    public void Property_removing_an_input_never_raises_the_score_of_a_candidate_both_results_share()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            CutPointInputs full = RandomScene(seed);
            CutPointResult withAll = CutPointScorer.Score(full);
            foreach (string name in CutPointInputNames.All)
            {
                CutPointResult without = CutPointScorer.Score(CutPointScene.With(full, name));
                foreach (CutPointCandidate reduced in without.Candidates)
                {
                    bool suppressedInFull = reduced.Reasons.ShotBoundary != true && InsideUnion(withAll.NoCut, reduced);
                    bool transcriptWasTheNegative = name == CutPointInputNames.Transcript
                        && withAll.Candidates.Any(c => c.Reasons.InsideWord == true && Math.Abs(c.TimeSec - reduced.TimeSec) <= NeighbourhoodSec);
                    bool acousticsNarrowedTheWindow = name == CutPointInputNames.Acoustics && reduced.Reasons.ShotBoundary == true;
                    if (suppressedInFull || transcriptWasTheNegative || acousticsNarrowedTheWindow)
                    {
                        continue;
                    }

                    double best = withAll.Candidates
                        .Where(c => Math.Abs(c.TimeSec - reduced.TimeSec) <= NeighbourhoodSec)
                        .Select(c => c.Score)
                        .DefaultIfEmpty(-1)
                        .Max();
                    if (best >= 0)
                    {
                        reduced.Score.Should().BeLessThanOrEqualTo(best + 0.15, $"seed {seed} without {name}: {System.Text.Json.JsonSerializer.Serialize(reduced)} versus {System.Text.Json.JsonSerializer.Serialize(withAll.Candidates.Where(c => Math.Abs(c.TimeSec - reduced.TimeSec) <= NeighbourhoodSec))}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Removing_any_one_input_from_an_aligned_scene_never_raises_the_central_candidate()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.5, 6.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "done.", 1.0, 3.0), CutPointScene.Word(2, "next", 3.5, 6.0)];
        CutPointInputs full = CutPointScene.Inputs(
            scene,
            words,
            silences: [new("g1", 3.02, 3.48)],
            shots: [new("s1", 0, 3.25), new("s2", 3.25, 20)],
            transitions: [new("cut", 3.21, 3.25, 0.9)],
            beats: new([0.0, 3.25, 6.5], 4, 0, 0.9, true));
        double Central(CutPointInputs i) => CutPointScorer.Score(i).Candidates.Where(c => c.TimeSec is > 3.0 and < 3.5).Select(c => c.Score).DefaultIfEmpty(0).Max();

        double all = Central(full);

        foreach (string name in CutPointInputNames.All)
        {
            Central(CutPointScene.With(full, name)).Should().BeLessThanOrEqualTo(all, $"without {name}");
        }

        all.Should().BeGreaterThan(0.9);
    }

    [Fact]
    public void Property_a_shot_boundary_is_always_offered_nothing_but_words_and_gradual_transitions_block_and_clean_is_never_in_a_word_unreported()
    {
        for (int seed = 0; seed < 100; seed++)
        {
            CutPointInputs inputs = RandomScene(seed);
            CutPointResult r = CutPointScorer.Score(inputs);
            foreach (CutPointBoundary b in inputs.Transitions!.Where(t => t.Type == "cut" && t.EndSec > 0.06 && t.EndSec < inputs.DurationSec - 0.06 && !inputs.Transitions!.Any(g => g.Type != "cut" && t.EndSec > g.StartSec + 0.0011 && t.EndSec < g.EndSec - 0.0011)))
            {
                r.Candidates.Should().Contain(c => Math.Abs(c.TimeSec - b.EndSec) <= 0.1 && c.Reasons.ShotBoundary == true, $"seed {seed} boundary {b.EndSec}");
            }

            r.NoCut.Should().OnlyContain(n => n.Reason == CutPointFormat.ReasonWord || n.Reason.StartsWith("transition:"));
            foreach (CutPointCandidate c in r.Candidates.Where(c => c.Grade == CutPointFormat.Clean))
            {
                bool inWord = inputs.Words!.Any(w => c.TimeSec > w.StartSec + 0.0011 && c.TimeSec < w.EndSec - 0.0011);
                (!inWord || c.Reasons.InsideWord == true).Should().BeTrue($"seed {seed}: clean {c.Id} at {c.TimeSec} is inside a word without a reported dip");
            }
        }
    }

    [Fact]
    public void Adding_evidence_to_the_same_pause_always_outranks_the_pause_alone()
    {
        CutPointScene scene = Phrases(-70, (1.0, 3.0), (3.6, 6.0));
        List<CutPointWord> plain = [CutPointScene.Word(1, "done", 1.0, 3.0), CutPointScene.Word(2, "next", 3.6, 6.0)];
        List<CutPointWord> ended = [CutPointScene.Word(1, "done.", 1.0, 3.0), CutPointScene.Word(2, "next", 3.6, 6.0)];
        double Best(CutPointInputs i) => CutPointScorer.Score(i).Candidates.Where(c => c.TimeSec > 3.0 && c.TimeSec < 3.6).Max(c => c.Score);
        CutPointInputs alone = CutPointScene.Inputs(scene, plain);
        CutPointInputs withSentence = CutPointScene.Inputs(scene, ended);
        CutPointInputs withAll = CutPointScene.Inputs(scene, ended, transitions: [new("cut", 3.26, 3.3, 0.9)]);

        Best(withSentence).Should().BeGreaterThan(Best(alone));
        Best(withAll).Should().BeGreaterThan(Best(withSentence));
    }

    [Fact]
    public void The_start_and_end_of_speech_around_a_long_non_speech_stretch_are_offered()
    {
        CutPointScene scene = Phrases(-30, (6.0, 8.0), (14.0, 16.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "hi", 6.0, 8.0), CutPointScene.Word(2, "back", 14.0, 16.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));

        r.Candidates.Should().Contain(c => c.Reasons.SpeechStart == true && c.TimeSec < 6.0 && c.TimeSec > 5.5);
        r.Candidates.Should().Contain(c => c.Reasons.SpeechEnd == true && c.TimeSec > 8.0 && c.TimeSec < 8.6);
        r.Candidates.Should().Contain(c => c.Reasons.SpeechStart == true && c.TimeSec > 13.5 && c.TimeSec < 14.0);
    }

    [Fact]
    public void A_dip_inside_a_spoken_word_without_a_recogniser_gap_never_grades_clean()
    {
        CutPointScene scene = Phrases(-70, (1.0, 2.0), (2.15, 3.0));
        List<CutPointWord> words = [CutPointScene.Word(1, "oneword", 1.0, 3.0)];

        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));

        r.Candidates.Where(c => c.TimeSec > 2.0 && c.TimeSec < 2.15).Should().OnlyContain(c => c.Grade != CutPointFormat.Clean);
    }

    [Fact]
    public void A_two_hour_input_is_bounded_in_time_and_in_candidates()
    {
        CutPointScene scene = new() { Duration = 7200, BedDb = -45 };
        List<CutPointWord> words = [];
        int n = 0;
        for (double t = 1; t < 7190; t += 3.2)
        {
            scene.Speech.Add(new SceneSpeech(t, t + 2.5));
            words.Add(CutPointScene.Word(++n, n % 5 == 0 ? "end." : "word", t, t + 2.5));
        }

        Stopwatch clock = Stopwatch.StartNew();
        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene, words));
        clock.Stop();

        clock.Elapsed.TotalSeconds.Should().BeLessThan(60);
        r.Candidates.Count.Should().BeLessThanOrEqualTo(CutPointFormat.MaxCandidates);
        r.Candidates.Select(c => c.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Nonsense_numbers_never_throw_and_never_leak_into_the_result()
    {
        CutPointScene scene = Phrases(-70, (1.0, 2.0));
        CutPointInputs inputs = CutPointScene.Inputs(
            scene,
            [CutPointScene.Word(1, "x", double.NaN, 2), CutPointScene.Word(2, "  ", 1, 2), CutPointScene.Word(3, "y", 5, 4)],
            transitions: [new("dissolve", 3, 3, double.NaN), new("cut", -5, -4, 2)],
            events: [new("e", "move_start", 1, null)],
            motion: [new(2, 1, "high")]);

        CutPointResult r = CutPointScorer.Score(inputs);

        r.Candidates.Should().OnlyContain(c => double.IsFinite(c.Score) && double.IsFinite(c.TimeSec));
        r.NoCut.Should().OnlyContain(n => double.IsFinite(n.StartSec) && double.IsFinite(n.EndSec) && n.EndSec > n.StartSec);
    }

    private static bool InsideUnion(IReadOnlyList<CutPointNoCut> ranges, CutPointCandidate c)
    {
        List<(double S, double E)> union = [];
        foreach (CutPointNoCut n in ranges
                     .Where(n => n.Scope == CutPointFormat.SideBoth || c.Sides == CutPointFormat.SideBoth || n.Scope == c.Sides)
                     .OrderBy(n => n.StartSec))
        {
            if (union.Count > 0 && n.StartSec <= union[^1].E)
            {
                union[^1] = (union[^1].S, Math.Max(union[^1].E, n.EndSec));
            }
            else
            {
                union.Add((n.StartSec, n.EndSec));
            }
        }

        return union.Any(u => c.TimeSec > u.S + 0.0011 && c.TimeSec < u.E - 0.0011);
    }

    private static double PauseScore(double widthMs, double dipDb)
    {
        double bed = -15 - dipDb;
        CutPointScene scene = Phrases(bed, (1.0, 3.0), (3.0 + (widthMs / 1000), 7.0));
        CutPointResult r = CutPointScorer.Score(CutPointScene.Inputs(scene));
        return r.Candidates.Where(c => c.TimeSec is > 3.0 and < 4.0).Select(c => c.Score).DefaultIfEmpty(0).Max();
    }

    private static double ScoreWith(CutPointScene scene, string firstWord)
    {
        List<CutPointWord> words = [CutPointScene.Word(1, firstWord, 1.0, 3.0), CutPointScene.Word(2, "next", 3.3, 6.0)];
        return CutPointScorer.Score(CutPointScene.Inputs(scene, words)).Candidates.Single(c => c.TimeSec is > 3.0 and < 3.3).Score;
    }

    internal static CutPointInputs RandomScene(int seed)
    {
        Random rng = new(seed);
        CutPointScene scene = new() { Duration = 40, BedDb = rng.Next(3) == 0 ? -28 : -65, SpeechDb = -15 };
        List<CutPointWord> words = [];
        double t = 0.5;
        int n = 0;
        while (t < 36)
        {
            int count = 2 + rng.Next(5);
            double phraseStart = t;
            for (int i = 0; i < count; i++)
            {
                double len = 0.2 + (rng.NextDouble() * 0.4);
                double wordGap = rng.NextDouble() < 0.5 ? 0.0 : 0.05 + (rng.NextDouble() * 0.1);
                double jitter = (rng.NextDouble() - 0.5) * 0.3;
                string text = (i == count - 1 ? (rng.Next(2) == 0 ? "end." : "more,") : "w");
                words.Add(CutPointScene.Word(++n, text, Math.Max(0, t + jitter), Math.Max(0.01, t + len + jitter), rng.Next(10) == 0));
                t += len + wordGap;
            }

            scene.Speech.Add(new SceneSpeech(phraseStart, t));
            t += 0.15 + (rng.NextDouble() * 0.9);
        }

        List<CutPointBoundary> transitions = [];
        for (int i = 0; i < 6; i++)
        {
            double at = 2 + (rng.NextDouble() * 34);
            transitions.Add(rng.Next(3) == 0 ? new("dissolve", at, at + 0.4 + rng.NextDouble(), 0.8) : new("cut", at, at + 0.04, 0.9));
        }

        List<CutPointEvent> events = [new("e1", "camera_move_start", 10, null), new("e2", "camera_move_stop", 12.5, null), new("e3", "move_start", 20, null), new("e4", "move_stop", 22, null)];
        List<CutPointMotion> motion = Enumerable.Range(0, 40).Select(i => new CutPointMotion(i, i + 1, rng.Next(4) == 0 ? "high" : "low")).ToList();
        List<CutPointText> texts = [new("t1", 5 + rng.NextDouble(), 12), new("t2", 25, 31)];
        CutPointBeats beats = new(Enumerable.Range(0, 80).Select(i => 0.5 * i).ToArray(), 4, 0, 0.8, true);
        List<CutPointSpan> silences = [new("g1", 36.5, 38.0)];
        return CutPointScene.Inputs(scene, words, transitions: transitions, beats: beats, motion: motion, events: events, texts: texts, silences: silences, shots: [new("s1", 0, 10), new("s2", 10, 20)]);
    }
}
