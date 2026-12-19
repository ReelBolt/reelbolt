using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Shared.Analysis;
using ReelBolt.Shared.Data.Models;
using Xunit;
using static ReelBolt.Engine.Local.Tests.ScreeningFixtures;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningJoinTests
{
    private static JsonObject Row(JsonElement element) => JsonNode.Parse(element.GetRawText())!.AsObject();

    private static List<JsonObject> Rows(ScreeningDocument document) => [.. document.Rows.Select(Row)];

    private static JsonObject Shot(ScreeningDocument document, string id) => Rows(document).Single(r => r["shot"]?.GetValue<string>() == id);

    private static JsonObject Cut(ScreeningDocument document, string cut) => Rows(document).Single(r => r["cut"]?.GetValue<string>() == cut);

    private static ScreeningDocument Join(Dictionary<string, ScreeningStoredKind>? stored = null, double from = double.NegativeInfinity, double to = double.PositiveInfinity) =>
        ScreeningJoin.Build(stored ?? FilmStored(), null, from, to);

    [Fact]
    public void Rows_come_in_time_order_with_the_header_first_and_a_boundary_between_every_two_shots()
    {
        var rows = Rows(Join());

        rows.Select(r => r["row"]?.GetValue<string>() ?? (r["shot"] is not null ? "shot" : "cut")).Should()
            .Equal("header", "shot", "cut", "shot", "cut", "shot", "cut", "shot");
        rows.Where(r => r["shot"] is not null).Select(r => r["shot"]!.GetValue<string>()).Should().Equal("s1", "s2", "s3", "s4");
    }

    [Fact]
    public void A_shot_row_carries_seconds_frames_and_every_caption_field_under_its_origin()
    {
        var shot = Shot(Join(), "s1");

        shot["t"]!.ToJsonString().Should().Be("[0,3]");
        shot["f"]!.ToJsonString().Should().Be("[0,90]");
        shot["vis"]!["summary"]!.GetValue<string>().Should().Be("A harbour at dawn with small boats.");
        shot["vis"]!["mood"]!.GetValue<string>().Should().Be("calm");
        shot["vis"]!["subjects"]!.ToJsonString().Should().Be("[\"boats\",\"harbour\"]");
        shot["vis"]!["onScreenText"]!.GetValue<string>().Should().Be("Titolo");
        shot["px"]!["look"]!.GetValue<string>().Should().Be("balanced light, cool tones");
    }

    [Fact]
    public void Inputs_are_joined_by_time_overlap_not_by_shared_ids()
    {
        var film = Film();
        film[MediaAnalysisKinds.ShotCaptions] = Captions(
            Caption(0.2, 2.9, "Mostly the first shot.", "calm"),
            Caption(3.1, 8.9, "Spans the second and third shot.", "calm"));

        var document = Join(film.ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value)));

        Shot(document, "s1")["vis"]!["summary"]!.GetValue<string>().Should().Be("Mostly the first shot.");
        Shot(document, "s1")["vis"]!["range"]!.ToJsonString().Should().Be("[0.2,2.9]");
        Shot(document, "s2")["vis"]!["summary"]!.GetValue<string>().Should().Be("Spans the second and third shot.");
        Shot(document, "s3")["vis"]!["summary"]!.GetValue<string>().Should().Be("Spans the second and third shot.");
    }

    [Fact]
    public void A_shot_a_caption_barely_touches_is_stated_as_uncaptioned_never_given_a_neighbours_caption()
    {
        var film = Film();
        film[MediaAnalysisKinds.ShotCaptions] = Captions(Caption(0, 3, "First.", "calm"), Caption(8.0, 9.0, "A third of the third shot.", "calm"));

        var document = Join(film.ToDictionary(p => p.Key, p => ScreeningStoredKind.Ready(p.Value)));

        Shot(document, "s2")["vis"]!["caption"]!.GetValue<string>().Should().Be("none");
        Shot(document, "s3")["vis"]!["caption"]!.GetValue<string>().Should().Be("none");
        Shot(document, "s4")["vis"]!["caption"]!.GetValue<string>().Should().Be("none");
    }

    [Fact]
    public void A_kind_that_was_never_stored_is_listed_as_not_measured_and_is_left_out_of_every_row()
    {
        var stored = FilmStored();
        stored.Remove(MediaAnalysisKinds.Beats);
        stored.Remove(MediaAnalysisKinds.ShotCaptions);

        var document = Join(stored);
        var header = Rows(document)[0];

        header["inputs"]!["notMeasured"]!["beats"]!.GetValue<string>().Should().Be("not stored");
        header["inputs"]!["notMeasured"]!["shot_captions"]!.GetValue<string>().Should().Be("not stored");
        header["inputs"]!["ready"]!.AsArray().Select(n => n!.GetValue<string>()).Should().NotContain(["beats", "shot_captions"]);
        Shot(document, "s1")["vis"].Should().BeNull();
        Cut(document, "s2|s3")["beat"].Should().BeNull();
    }

    [Fact]
    public void The_layers_with_no_stored_row_are_named_as_not_measured_in_the_header()
    {
        var notMeasured = Rows(Join())[0]["inputs"]!["notMeasured"]!.AsObject();

        notMeasured.Select(p => p.Key).Should().Contain(["audio", "transitions", "cutpoints", "text"]);
        notMeasured["audio"]!.GetValue<string>().Should().Be("not stored");
    }

    [Fact]
    public void A_failed_input_is_reported_with_its_reason_and_not_as_empty()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Motion] = ScreeningStoredKind.Failed("The motion analysis did not finish.");
        stored[MediaAnalysisKinds.Events] = ScreeningStoredKind.Ready("{ not json");

        var inputs = Rows(Join(stored))[0]["inputs"]!;

        inputs["failed"]!["motion"]!.GetValue<string>().Should().Be("The motion analysis did not finish.");
        inputs["unreadable"]!["events"]!.GetValue<string>().Should().Be("events_result_unreadable");
    }

    [Fact]
    public void A_ready_input_that_found_nothing_is_ready_and_a_missing_one_is_not_confused_with_it()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Silence] = ScreeningStoredKind.Ready(Silence(12));

        var document = Join(stored);

        Rows(document)[0]["inputs"]!["ready"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("silence");
        Shot(document, "s4")["aud"].Should().BeNull();
    }

    [Fact]
    public void A_word_spoken_across_a_cut_is_named_on_the_boundary_and_stays_with_the_shot_holding_most_of_it()
    {
        var document = Join();

        var cut = Cut(document, "s1|s2");
        cut["t"]!.GetValue<double>().Should().Be(3);
        cut["f"]!.GetValue<int>().Should().Be(90);
        cut["speechAcross"]!.GetValue<string>().Should().Be("w4 2.7-3.2 Benvenuti");
        Shot(document, "s1")["asr"]!["speech"]!.ToJsonString().Should().Contain("w4");
        Shot(document, "s2")["asr"]!["speech"]!.ToJsonString().Should().NotContain("Benvenuti");
    }

    [Fact]
    public void A_boundary_names_the_pause_the_silence_and_the_beat_within_eighty_milliseconds()
    {
        var document = Join();

        Cut(document, "s1|s2")["beat"]!["n"]!.GetValue<int>().Should().Be(1);
        Cut(document, "s1|s2")["beat"]!["offsetMs"]!.GetValue<int>().Should().Be(-30);
        Cut(document, "s3|s4")["silence"]!.GetValue<string>().Should().Be("g1 8.8-9.2");
        Cut(document, "s2|s3")["beat"].Should().BeNull();
    }

    [Theory]
    [InlineData(3.079, true)]
    [InlineData(3.0801, false)]
    public void The_beat_window_is_eighty_milliseconds_either_side(double beat, bool near)
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Beats] = ScreeningStoredKind.Ready(Beats(beat));

        Cut(Join(stored), "s1|s2")["beat"].Should().Match(n => (n != null) == near);
    }

    [Fact]
    public void A_transcript_gap_around_a_cut_is_named_only_when_it_is_a_real_pause()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Transcript] = ScreeningStoredKind.Ready(Transcript([("a", 1, 1.5), ("b", 3.4, 3.8)], [(1.5, 3.4), (5.95, 6.05)]));

        var document = Join(stored);

        Cut(document, "s1|s2")["gap"]!.ToJsonString().Should().Be("[1.5,3.4]");
        Cut(document, "s2|s3")["gap"].Should().BeNull();
    }

    [Fact]
    public void Speech_is_grouped_into_lines_with_the_ids_and_times_of_the_first_and_last_word()
    {
        var lines = Shot(Join(), "s1")["asr"]!["speech"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

        lines.Should().Equal("w1-w3 0.5-1.5 Ciao a tutti.", "w4 2.7-3.2 Benvenuti");
    }

    [Fact]
    public void A_pause_longer_than_the_line_pause_starts_a_new_line_and_so_do_fourteen_words()
    {
        var words = Enumerable.Range(0, 20).Select(i => ($"p{i}", 1.0 + i * 0.1, 1.05 + i * 0.1)).Concat([("late", 5.0, 5.2)]).ToList();
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Transcript] = ScreeningStoredKind.Ready(Transcript(words));

        var lines = Shot(Join(stored), "s1")["asr"]!["speech"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

        lines.Should().HaveCount(2);
        lines[0].Should().StartWith("w1-w14 ");
        lines[1].Should().StartWith("w15-w20 ");
        Shot(Join(stored), "s2")["asr"]!["speech"]!.AsArray().Single()!.GetValue<string>().Should().StartWith("w21 5-5.2");
    }

    [Fact]
    public void Only_gaps_of_a_quarter_second_or_more_are_listed_longest_first_per_shot()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Transcript] = ScreeningStoredKind.Ready(
            Transcript([("a", 0.1, 0.2)], [(0.2, 0.3), (0.5, 0.8), (1.0, 1.9), (2.0, 2.4), (2.5, 2.9)]));

        Shot(Join(stored), "s1")["asr"]!["gaps"]!.ToJsonString().Should().Be("[[1,1.9],[2,2.4]]");
    }

    [Fact]
    public void Strong_events_are_listed_with_their_ids_and_the_rest_are_counted()
    {
        var shot = Shot(Join(), "s1");

        shot["px"]!["events"]!.ToJsonString().Should().Be("[\"e1 camera_move_start 1.2\"]");
        shot["px"]!["otherEvents"]!.ToJsonString().Should().Be("{\"beat\":1,\"change\":1,\"transition\":1}");
    }

    [Fact]
    public void An_event_that_only_restates_the_cut_is_counted_and_a_spanning_transition_is_listed()
    {
        var s1 = Shot(Join(), "s1");
        var s3 = Shot(Join(), "s3");

        s1["px"]!["events"]!.ToJsonString().Should().NotContain("e0");
        s1["px"]!["otherEvents"]!["transition"]!.GetValue<int>().Should().Be(1);
        s3["px"]!["events"]!.ToJsonString().Should().Contain("e5 transition 6-7.33");
    }

    [Fact]
    public void An_event_is_strong_from_three_quarters_of_the_scale_up()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Events] = ScreeningStoredKind.Ready(Events(30, 360, ("a", "hit", 1.0, 0.749, null), ("b", "hit", 1.5, 0.75, null)));

        Shot(Join(stored), "s1")["px"]!["events"]!.ToJsonString().Should().Be("[\"b hit 1.5\"]");
    }

    [Fact]
    public void A_busy_shot_lists_its_strongest_events_up_to_the_cap_and_counts_the_rest()
    {
        var stored = FilmStored();
        var events = Enumerable.Range(0, 9).Select(i => ($"x{i}", "hit", 0.2 + i * 0.2, 0.8 + i * 0.01, (int?)null)).ToArray();
        stored[MediaAnalysisKinds.Events] = ScreeningStoredKind.Ready(Events(30, 360, events));

        var px = Shot(Join(stored), "s1")["px"]!;

        px["events"]!.AsArray().Should().HaveCount(ScreeningJoin.MaxStrongEventsPerShot);
        px["events"]!.ToJsonString().Should().NotContain("x0").And.Contain("x8");
        px["otherEvents"]!["hit"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public void Motion_is_summarised_by_class_share_then_the_mean()
    {
        Shot(Join(), "s1")["px"]!["motion"]!.GetValue<string>().Should().Be("high 67% low 33% 15.0");
        Shot(Join(), "s2")["px"]!["motion"]!.GetValue<string>().Should().Be("medium 10.0");
        Shot(Join(), "s4")["px"]!["motion"].Should().BeNull();
    }

    [Fact]
    public void Subtitle_lines_belong_to_the_shot_holding_their_middle_and_a_line_across_a_cut_is_named_on_it()
    {
        var document = Join();

        Shot(document, "s1")["file"]!["subtitles"]!.ToJsonString().Should().Contain("Ciao a tutti").And.NotContain("Benvenuti");
        Shot(document, "s2")["file"]!["subtitles"]!.ToJsonString().Should().Contain("Benvenuti");
        Cut(document, "s1|s2")["subtitle"]!.ToJsonString().Should().Be("[2.9,3.3]");
    }

    [Fact]
    public void Frame_numbers_are_left_out_when_the_frame_rate_is_not_known_and_the_header_says_why()
    {
        var stored = FilmStored();
        stored.Remove(MediaAnalysisKinds.Events);

        var document = Join(stored);

        Shot(document, "s1")["f"].Should().BeNull();
        Cut(document, "s1|s2")["f"].Should().BeNull();
        Rows(document)[0]["film"]!["fps"]!.GetValue<string>().Should().StartWith("unknown");
    }

    [Fact]
    public void The_film_duration_comes_from_the_silence_probe_then_the_frame_count_then_the_last_shot()
    {
        Rows(Join())[0]["film"]!["durationFrom"]!.GetValue<string>().Should().Be("silence");

        var withoutSilence = FilmStored();
        withoutSilence.Remove(MediaAnalysisKinds.Silence);
        Rows(Join(withoutSilence))[0]["film"]!["durationFrom"]!.GetValue<string>().Should().Be("events");

        var shotsOnly = Only((MediaAnalysisKinds.Shots, Shots((0, 3), (3, 7.5))));
        var film = Rows(Join(shotsOnly))[0]["film"]!;
        film["durationFrom"]!.GetValue<string>().Should().Be("shots");
        film["durationSec"]!.GetValue<double>().Should().Be(7.5);
    }

    [Fact]
    public void Without_shots_there_is_nothing_to_join_on_and_the_header_says_so()
    {
        var document = Join(Only((MediaAnalysisKinds.Transcript, Transcript([("a", 0, 1)]))));

        document.Blocked.Should().BeTrue();
        document.BlockedState.Should().Be(ScreeningInputStates.NotMeasured);
        document.Rows.Should().ContainSingle();
        Rows(document)[0]["inputs"]!["notMeasured"]!["shots"]!.GetValue<string>().Should().Be("not stored");
    }

    [Fact]
    public void A_window_keeps_the_shots_it_overlaps_and_the_boundaries_between_them()
    {
        var document = Join(from: 3.5, to: 7.0);

        Rows(document).Where(r => r["shot"] is not null).Select(r => r["shot"]!.GetValue<string>()).Should().Equal("s2", "s3");
        Rows(document).Where(r => r["cut"] is not null).Select(r => r["cut"]!.GetValue<string>()).Should().Equal("s2|s3");
        Rows(document)[0]["shots"]!.GetValue<int>().Should().Be(4);
        Rows(document)[0]["window"]!["shotsShown"]!.GetValue<int>().Should().Be(2);
        Rows(document)[0]["window"]!["fromSec"]!.GetValue<double>().Should().Be(3.5);
    }

    [Fact]
    public void Shot_ids_count_the_stored_list_like_the_other_kinds_and_words_skip_blank_text()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Shots] = ScreeningStoredKind.Ready(Shots((6, 12), (0, 6)));
        stored[MediaAnalysisKinds.Transcript] = ScreeningStoredKind.Ready(Transcript([("  ", 0.1, 0.2), ("b", 7, 7.5), ("a", 1, 1.5)]));

        var document = Join(stored);

        Shot(document, "s2")["t"]!.ToJsonString().Should().Be("[0,6]");
        Shot(document, "s2")["asr"]!["speech"]!.ToJsonString().Should().Contain("w1 1-1.5 a");
        Shot(document, "s1")["asr"]!["speech"]!.ToJsonString().Should().Contain("w2 7-7.5 b");
    }

    [Fact]
    public void A_shot_with_unusable_times_is_skipped_and_counted_in_the_header()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Shots] = ScreeningStoredKind.Ready(Shots((0, 3), (3, 3), (3, 6)));

        var header = Rows(Join(stored))[0];

        header["skippedShots"]!.GetValue<int>().Should().Be(1);
        header["shots"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public void A_layer_that_is_ready_adds_its_field_to_shots_and_boundaries_without_changing_the_rows()
    {
        var extras = new Dictionary<string, ScreeningExtraInput>
        {
            [ScreeningInputNames.Transitions] = new(ScreeningInputStates.Ready, null, (s, e) => JsonValue.Create($"loud {s}-{e}"), t => JsonValue.Create($"cut at {t}"))
        };

        var document = ScreeningJoin.Build(FilmStored(), extras);

        Shot(document, "s1")["transitions"]!.GetValue<string>().Should().Be("loud 0-3");
        Cut(document, "s1|s2")["transition"]!.GetValue<string>().Should().Be("cut at 3");
        var inputs = Rows(document)[0]["inputs"]!;
        inputs["ready"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("transitions");
        inputs["notMeasured"]!.AsObject().Select(p => p.Key).Should().Contain(["audio", "cutpoints", "text"]);
    }

    [Fact]
    public void A_truncated_input_marks_the_answer_incomplete_and_names_it()
    {
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Motion] = ScreeningStoredKind.Ready(Json(new { windows = Array.Empty<object>(), truncated = true }));

        var document = Join(stored);

        document.DegradedNote.Should().Contain("motion");
        Rows(document)[0]["inputs"]!["incomplete"]!["motion"]!.GetValue<string>().Should().Contain("cut short");
    }

    private static JsonObject Header(Dictionary<string, ScreeningStoredKind> stored, int budget) =>
        Rows(ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity, budget))[0];

    private static int FullLength(Dictionary<string, ScreeningStoredKind> stored) =>
        ScreeningJoin.Build(stored).Rows.Sum(r => ReelBolt.Engine.Agentic.TimelineAnalysisFence.Item("screening", JsonNode.Parse(r.GetRawText()))!.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Length);

    private static string[] Trimmed(JsonObject header) =>
        header["trimmed"] is JsonArray names ? [.. names.Select(n => n!.GetValue<string>())] : [];

    [Fact]
    public void A_film_that_does_not_fit_one_page_gives_up_detail_in_a_fixed_order_and_the_header_names_each_step()
    {
        var fullLength = FullLength(FilmStored());

        var trimmed = ScreeningJoin.Build(FilmStored(), null, double.NegativeInfinity, double.PositiveInfinity, fullLength - 1);

        Rows(trimmed)[0]["trimmed"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("otherEvents");
        Shot(trimmed, "s1")["px"]!["otherEvents"].Should().BeNull();
        Shot(trimmed, "s1")["vis"]!["subjects"].Should().NotBeNull();
    }

    [Fact]
    public void A_film_that_cannot_fit_one_page_even_at_the_last_step_keeps_every_detail_and_is_paged()
    {
        var tight = ScreeningJoin.Build(FilmStored(), null, double.NegativeInfinity, double.PositiveInfinity, 1);

        Rows(tight)[0].ContainsKey("trimmed").Should().BeFalse();
        Rows(tight)[0]["speech"]!.GetValue<string>().Should().Be("words");
        Shot(tight, "s1")["px"]!["otherEvents"].Should().NotBeNull();
    }

    [Fact]
    public void The_steps_are_taken_in_the_fixed_order_as_the_budget_shrinks()
    {
        var stored = FilmStored();
        var seen = new List<string>();
        for (var budget = FullLength(stored); budget > 0; budget -= 5)
        {
            var steps = Trimmed(Header(stored, budget)).Length;
            if (steps > 0 && (seen.Count == 0 || seen.Last() != steps.ToString())) seen.Add(steps.ToString());
        }

        seen.Select(int.Parse).Should().BeInAscendingOrder();
        Trimmed(Header(stored, FullLength(stored) - 1)).Should().Equal("otherEvents");
    }

    private static int CompactBudget(Dictionary<string, ScreeningStoredKind> stored)
    {
        for (var budget = FullLength(stored); budget > 0; budget -= 5)
        {
            if (Trimmed(Header(stored, budget)).Contains("speechWords")) return budget;
        }

        throw new InvalidOperationException("No budget reached the last step.");
    }

    [Fact]
    public void A_long_speech_line_falls_back_to_its_first_and_last_words_with_the_word_ids_kept()
    {
        var words = Enumerable.Range(0, 140).Select(i => ($"word{i}", 0.5 + i * 0.02, 0.51 + i * 0.02)).ToList();
        var stored = FilmStored();
        stored[MediaAnalysisKinds.Transcript] = ScreeningStoredKind.Ready(Transcript(words));

        var compact = ScreeningJoin.Build(stored, null, double.NegativeInfinity, double.PositiveInfinity, CompactBudget(stored));

        Shot(compact, "s1")["asr"]!["speech"]!.AsArray().First()!.GetValue<string>().Should().Be("w1-w14 0.5-0.77 word0 word1 word2 ... word11 word12 word13");
    }

    [Fact]
    public void Overlapping_and_zero_length_ranges_join_deterministically_without_non_finite_numbers()
    {
        var stored = Only(
            (MediaAnalysisKinds.Shots, Shots((0, 3), (2.5, 5), (5, 5), (5, 8))),
            (MediaAnalysisKinds.Transcript, Transcript([("a", 2.6, 2.6), ("b", 2.7, 2.9), ("c", 5, 5)])),
            (MediaAnalysisKinds.ShotCaptions, Captions(Caption(2.5, 2.5, "zero", "calm"), Caption(0, 8, "wide", "calm"))),
            (MediaAnalysisKinds.SubtitleTrack, Subtitles((4, 4, "zero line"), (1, 6, "long line"))));

        var first = Join(stored);
        var second = Join(stored);

        first.Rows.Select(r => r.GetRawText()).Should().Equal(second.Rows.Select(r => r.GetRawText()));
        var text = string.Concat(first.Rows.Select(r => r.GetRawText()));
        text.Should().NotContain("NaN").And.NotContain("Infinity");
        var speech = Rows(first).Where(r => r["shot"] is not null && r["asr"]?["speech"] is not null)
            .Select(r => r["asr"]!["speech"]!.ToJsonString()).ToList();
        string.Concat(speech).Split("b").Length.Should().Be(2);
    }

    [Fact]
    public void Without_a_transcript_the_rows_carry_no_speech_and_the_header_names_it_not_measured()
    {
        var stored = FilmStored();
        stored.Remove(MediaAnalysisKinds.Transcript);

        var rows = Rows(Join(stored));

        rows.Should().NotContain(r => r["asr"] != null && r["asr"]!["speech"] != null);
        rows.Should().NotContain(r => r["speechAcross"] != null);
        rows[0]["inputs"]!["notMeasured"]!.ToJsonString().Should().Contain(MediaAnalysisKinds.Transcript);
    }

    [Fact]
    public void A_cursor_walk_at_limit_one_and_a_tight_budget_reaches_the_end_without_losing_or_repeating_a_row()
    {
        var document = Join();
        var body = document.Rows.Skip(1).Select(r => r.GetRawText()).ToList();
        var seen = new List<string>();
        var offset = 0;

        for (var guard = 0; guard < 100; guard++)
        {
            var page = ScreeningPaging.Page(document, offset, 1, 400);
            page.Rows.Count.Should().BeLessThanOrEqualTo(2);
            seen.AddRange(page.Rows.Skip(1).Select(r => r.GetRawText()));
            if (!page.HasMore) break;
            offset = int.Parse(page.NextCursor!);
        }

        seen.Should().Equal(body);
    }

    [Fact]
    public void Paging_never_splits_a_row_and_every_page_starts_with_the_header()
    {
        var document = Join();
        var body = document.Rows.Skip(1).Select(r => r.GetRawText()).ToList();
        var seen = new List<string>();
        var offset = 0;
        for (var guard = 0; guard < 20; guard++)
        {
            var page = ScreeningPaging.Page(document, offset, 200, 700);
            var header = Row(page.Rows[0]);
            header.Remove("page");
            header.ToJsonString().Should().Be(Row(document.Rows[0]).ToJsonString());
            seen.AddRange(page.Rows.Skip(1).Select(r => r.GetRawText()));
            if (!page.HasMore) break;
            offset = int.Parse(page.NextCursor!);
        }

        seen.Should().Equal(body);
    }

    [Fact]
    public void A_page_stays_under_the_budget_unless_one_row_alone_is_larger()
    {
        var document = Join();

        var budget = document.Rows[0].GetRawText().Length + 600;

        var page = ScreeningPaging.Page(document, 0, 200, budget);

        page.Rows.Sum(r => r.GetRawText().Length).Should().BeLessThanOrEqualTo(budget);
        page.HasMore.Should().BeTrue();

        var tiny = ScreeningPaging.Page(document, 0, 200, 10);
        tiny.Rows.Should().HaveCount(2);
        tiny.OverCharacters.Should().BeTrue();
    }

    [Fact]
    public void The_limit_counts_body_rows_and_a_cursor_past_the_end_is_an_empty_page()
    {
        var document = Join();

        ScreeningPaging.Page(document, 0, 3).Rows.Should().HaveCount(4);
        var past = ScreeningPaging.Page(document, 99, 3);
        past.Rows.Should().ContainSingle();
        past.HasMore.Should().BeFalse();
    }

    [Fact]
    public void The_stored_kind_pages_read_entries_as_stored_windowed_and_flag_what_was_unreadable()
    {
        var json = Json(new
        {
            shots = new object[]
            {
                new { startSec = 0.0, endSec = 3.0, summary = "a", extra = "kept" },
                new { startSec = 3.0, endSec = 6.0, summary = "b" },
                new { startSec = "x", endSec = 6.0 }
            },
            truncated = false
        });

        var page = ScreeningKindItems.Read(MediaAnalysisKinds.ShotCaptions, json, 2.0, 4.0);

        page.Items.Should().HaveCount(2);
        page.Items[0].GetProperty("extra").GetString().Should().Be("kept");
        page.StoredCount.Should().Be(3);
        page.Degraded.Should().BeTrue();
        FluentActions.Invoking(() => ScreeningKindItems.Read(MediaAnalysisKinds.ShotCaptions, "{\"lines\":[]}", 0, 1)).Should().Throw<JsonException>();
    }
}
