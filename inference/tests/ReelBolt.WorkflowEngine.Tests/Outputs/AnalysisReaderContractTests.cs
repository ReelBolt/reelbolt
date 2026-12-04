#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing.Silence;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Tenancy;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Outputs;

/// <summary>
/// The readers behind <c>GetMediaAnalysis</c> and <c>ReadProjectTranscript</c>: the honesty states, the closed kind
/// enum, the window and page bounds, project isolation, and that no answer carries a storage key.
/// </summary>
public sealed class AnalysisReaderContractTests
{
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    public static IEnumerable<object[]> Kinds() => MediaAnalysisKindNames.All.Select(k => new object[] { k });

    public static IEnumerable<object[]> StoredKinds()
    {
        yield return [MediaAnalysisKindNames.Shots, MediaAnalysisKindNames.Shots];
        yield return [MediaAnalysisKindNames.Silences, MediaAnalysisKinds.Silence];
        yield return [MediaAnalysisKindNames.Motion, MediaAnalysisKindNames.Motion];
        yield return [MediaAnalysisKindNames.Events, MediaAnalysisKindNames.Events];
        yield return [MediaAnalysisKindNames.Beats, MediaAnalysisKindNames.Beats];
    }

    [Theory]
    [MemberData(nameof(StoredKinds))]
    public async Task Every_kind_says_it_was_not_analysed_and_names_the_analysis_to_request(string wire, string stored)
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, wire));

        answer.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        answer.Items.Should().BeNull("an empty array would read as a detector that found nothing");
        answer.NextStep.Should().NotBeNull();
        answer.NextStep!.Kind.Should().Be(stored);
        answer.NextStep.Cost.Should().Be(AnalysisCost.Free);
        answer.NextStep.Instruction.Should().NotBeNullOrWhiteSpace();
        answer.Note.Should().Contain("has been run");
    }

    [Theory]
    [MemberData(nameof(StoredKinds))]
    public async Task An_empty_stored_result_is_ready_and_says_the_detector_found_nothing(string wire, string stored)
    {
        using World w = new();
        w.SeedReady(stored, EmptyResult(wire));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, wire));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        answer.Items.Should().NotBeNull().And.BeEmpty();
        answer.NextStep.Should().BeNull();
        answer.Note.Should().Contain("found no");
    }

    [Theory]
    [MemberData(nameof(StoredKinds))]
    public async Task A_cut_short_stored_result_is_degraded_and_still_carries_its_items(string wire, string stored)
    {
        using World w = new();
        w.SeedReady(stored, OneItemResult(wire, truncated: true));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, wire));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().NotBeNull().And.HaveCount(1);
        answer.Note.Should().Contain("cut short");
    }

    [Fact]
    public async Task An_events_result_marked_degraded_is_reported_degraded()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Events, EventsResult(1, degraded: true));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Events));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().HaveCount(1);
        answer.Note.Should().Contain("event detection failed");
    }

    [Fact]
    public async Task A_result_made_by_an_older_event_detector_is_degraded_and_offered_again()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Events, JsonSerializer.Serialize(new
        {
            fps = 30,
            frameCount = 1,
            suppressed = 0,
            truncated = false,
            version = "edit-moments-0",
            events = new[] { new { id = "e1", type = "appear", frame = 0, timeSec = 0.5, strength = 1.0, confidence = 1.0 } }
        }, Json), summaryJson: "{}");

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Events));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Note.Should().Contain("older detector");
        answer.NextStep!.Kind.Should().Be(MediaAnalysisKindNames.Events);
    }

    [Fact]
    public async Task A_queued_kind_is_working_and_a_failed_kind_carries_its_plain_reason()
    {
        using World w = new();
        w.Seed(MediaAnalysisKindNames.Shots, MediaAnalysisStates.Queued);
        w.Seed(MediaAnalysisKindNames.Motion, MediaAnalysisStates.Failed, reason: "The analysis didn't finish.");

        MediaAnalysisAnswer queued = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots));
        MediaAnalysisAnswer failed = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Motion));

        queued.Status.Should().Be(AnalysisAnswerStatus.Working);
        queued.Items.Should().BeNull();
        failed.Status.Should().Be(AnalysisAnswerStatus.Failed);
        failed.Note.Should().Be("The analysis didn't finish.");
        failed.NextStep.Should().NotBeNull();
    }

    [Fact]
    public async Task A_not_applicable_kind_is_its_own_answer_with_the_sentence_and_no_request()
    {
        using World w = new();
        w.Seed(MediaAnalysisKinds.Silence, MediaAnalysisStates.NotApplicable, reason: MediaAnalysisMessages.NoAudio);
        w.Seed(MediaAnalysisKinds.Transcript, MediaAnalysisStates.NotApplicable, reason: MediaAnalysisMessages.NoAudio);

        MediaAnalysisAnswer silences = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Silences));
        MediaAnalysisAnswer gaps = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));
        TranscriptAnswer transcript = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 60));

        silences.Status.Should().Be(AnalysisAnswerStatus.NotApplicable);
        silences.Note.Should().Be(MediaAnalysisMessages.NoAudio);
        silences.NextStep.Should().BeNull();
        silences.Items.Should().BeNull();
        gaps.Status.Should().Be(AnalysisAnswerStatus.NotApplicable);
        gaps.Note.Should().Be(MediaAnalysisMessages.NoAudio);
        gaps.NextStep.Should().BeNull();
        transcript.Status.Should().Be(AnalysisAnswerStatus.NotApplicable);
        transcript.Note.Should().Be(MediaAnalysisMessages.NoAudio);
        transcript.NextStep.Should().BeNull();
    }

    [Theory]
    [InlineData("all")]
    [InlineData("loudness")]
    [InlineData("scene")]
    [InlineData("shot_captions")]
    [InlineData(null)]
    public async Task A_kind_outside_the_closed_enum_is_refused(string? kind)
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, kind!));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Items.Should().BeNull();
        answer.NextStep.Should().BeNull();
        answer.Note.Should().Contain("not an analysis kind");
    }

    [Fact]
    public async Task The_window_filters_items_and_the_cursor_pages_them()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Shots, ShotsResult([(0, 1), (10, 11), (20, 21), (30, 31), (40, 41)]));

        MediaAnalysisAnswer first = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, FromSec: 10, ToSec: 40, Limit: 2));

        first.Items.Should().HaveCount(2);
        first.Items![0].GetProperty("startSec").GetDouble().Should().Be(10);
        first.Items[1].GetProperty("startSec").GetDouble().Should().Be(20);
        first.Truncated.Should().BeTrue();
        first.NextCursor.Should().NotBeNullOrEmpty();

        MediaAnalysisAnswer second = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, FromSec: 10, ToSec: 40, Limit: 2, Cursor: first.NextCursor));

        second.Items.Should().HaveCount(1);
        second.Items![0].GetProperty("startSec").GetDouble().Should().Be(30);
        second.Truncated.Should().BeFalse();
        second.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task The_limit_is_capped_at_the_reader_bound()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Shots, ShotsResult(Enumerable.Range(0, AnalysisReaderBounds.MaxLimit + 10)
            .Select(i => ((double)i * 2, (double)i * 2 + 1)).ToArray()));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, Limit: 10_000));

        answer.Items.Should().HaveCount(AnalysisReaderBounds.MaxLimit);
        answer.Truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task A_limit_below_one_is_refused(int limit)
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, Limit: limit));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Note.Should().Contain("limit");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public async Task A_cursor_this_reader_did_not_give_is_refused(string cursor)
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, Cursor: cursor));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Note.Should().Contain("cursor");
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(10, 9)]
    public async Task A_window_that_ends_before_it_starts_is_refused(double from, double to)
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots, FromSec: from, ToSec: to));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Note.Should().Contain("toSec");
    }

    [Fact]
    public async Task A_foreign_project_or_media_token_is_not_found()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Shots, ShotsResult([(0, 1)]));

        MediaAnalysisAnswer foreignProject = await w.Reader.GetMediaAnalysisAsync(
            Guid.NewGuid(), new(w.MediaRef, MediaAnalysisKindNames.Shots));
        MediaAnalysisAnswer foreignMedia = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new($"file:{Guid.NewGuid()}", MediaAnalysisKindNames.Shots));

        foreignProject.Status.Should().Be(AnalysisAnswerStatus.NotFound);
        foreignProject.Items.Should().BeNull();
        foreignMedia.Status.Should().Be(AnalysisAnswerStatus.NotFound);
        foreignMedia.Items.Should().BeNull();
    }

    [Fact]
    public async Task Another_projects_analysis_is_never_served_for_this_project()
    {
        using World w = new();
        string otherRef = w.AddForeignProjectWithShots();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(otherRef, MediaAnalysisKindNames.Shots));

        answer.Status.Should().Be(AnalysisAnswerStatus.NotFound);
        answer.Items.Should().BeNull();
    }

    [Fact]
    public async Task No_analysis_answer_carries_a_storage_key()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Shots, ShotsResult([(0, 1)]));
        w.SeedReady(MediaAnalysisKinds.Transcript, TranscriptResult(("hello", 0, 1, false)));

        string analysis = JsonSerializer.Serialize(
            await w.Reader.GetMediaAnalysisAsync(w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Shots)), Json);
        string transcript = JsonSerializer.Serialize(
            await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 10)), Json);

        analysis.Should().NotContain("userFiles").And.NotContain("storageKey").And.NotContain("projects/");
        transcript.Should().NotContain("userFiles").And.NotContain("storageKey").And.NotContain("projects/");
    }

    [Fact]
    public async Task Transcript_words_carry_their_own_start_end_estimate_and_a_null_confidence()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, TranscriptResult(("hello", 1.0, 1.4, false), ("um", 1.4, 1.6, true)));

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 5));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        answer.Language.Should().Be("en");
        answer.Words.Should().HaveCount(2);
        TranscriptWord first = answer.Words![0];
        (first.Text, first.StartSec, first.EndSec, first.Estimated, first.Confidence).Should().Be(("hello", 1.0, 1.4, false, null));
        answer.Words[1].Estimated.Should().BeTrue();
    }

    [Fact]
    public async Task Transcript_words_are_filtered_by_the_window_and_paged()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, TranscriptResult(
            ("one", 0.0, 0.5, false), ("two", 1.0, 1.5, false), ("three", 2.0, 2.5, false)));

        TranscriptAnswer window = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0.4, 2.0));
        window.Words!.Select(x => x.Text).Should().Equal("one", "two");

        TranscriptAnswer first = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 3, Limit: 1));
        first.Words.Should().HaveCount(1);
        first.Truncated.Should().BeTrue();
        TranscriptAnswer second = await w.TranscriptReader.ReadProjectTranscriptAsync(
            w.ProjectId, new(w.MediaRef, 0, 3, first.NextCursor, Limit: 2));
        second.Words!.Select(x => x.Text).Should().Equal("two", "three");
        second.Truncated.Should().BeFalse();
    }

    [Fact]
    public async Task A_file_with_no_transcript_is_not_analysed_and_the_next_step_is_the_metered_request()
    {
        using World w = new();

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        answer.Words.Should().BeNull();
        answer.NextStep!.Kind.Should().Be(MediaAnalysisKinds.Transcript);
        answer.NextStep.Cost.Should().Be(AnalysisCost.Metered);
        answer.Note.Should().Contain("No transcript");
    }

    [Fact]
    public async Task A_transcript_with_no_words_is_ready_and_says_no_speech_was_found()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, TranscriptResult());

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        answer.Words.Should().NotBeNull().And.BeEmpty();
        answer.Note.Should().Contain("found no speech");
    }

    [Fact]
    public async Task A_cut_short_transcript_is_degraded()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, TranscriptResult(truncated: true, ("hello", 0, 1, false)));

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Words.Should().HaveCount(1);
        answer.Note.Should().Contain("cut short");
    }

    [Fact]
    public async Task A_transcript_window_that_ends_before_it_starts_is_refused()
    {
        using World w = new();

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 5, 5));

        answer.Status.Should().Be(AnalysisAnswerStatus.Refused);
        answer.Words.Should().BeNull();
    }

    [Fact]
    public async Task Transcript_words_read_the_confidence_the_recogniser_stored()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, GappedTranscript([("hello", 1.0, 1.4, false, 0.77)], null));

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(w.ProjectId, new(w.MediaRef, 0, 5));

        answer.Words.Should().HaveCount(1);
        answer.Words![0].Confidence.Should().Be(0.77);
    }

    [Fact]
    public async Task The_gaps_kind_returns_the_ranges_the_transcript_stored()
    {
        using World w = new();
        string transcript = GappedTranscript([("hi", 0.1, 0.4, false, 0.9)], [(1.0, 1.5), (2.0, 2.4)]);
        w.SeedReady(MediaAnalysisKinds.Transcript, transcript);
        AnalysisGap[] plannerRanges = MediaAnalysisAccess.ReadStoredGaps(transcript).Gaps!.ToArray();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Kind.Should().Be(MediaAnalysisKindNames.Gaps);
        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        answer.Items.Should().HaveCount(plannerRanges.Length);
        answer.Items![0].GetProperty("startSec").GetDouble().Should().Be(plannerRanges[0].StartSec);
        answer.Items[1].GetProperty("endSec").GetDouble().Should().Be(plannerRanges[1].EndSec);
        answer.Items[0].GetProperty("durationSec").GetDouble().Should().Be(plannerRanges[0].DurationSec);
        answer.NextStep.Should().BeNull();
    }

    [Fact]
    public async Task The_gaps_kind_and_the_silence_planner_read_one_stored_gap_list()
    {
        using World w = new();
        const string transcript =
            """{"language":"en","truncated":false,"words":[],"gaps":[{"startSec":1.0,"endSec":1.5},{"startSec":"bad","endSec":3},{"startSec":4,"endSec":5}]}""";
        w.SeedReady(MediaAnalysisKinds.Transcript, transcript);
        AnalysisGap[] plannerGaps = MediaAnalysisAccess.ReadStoredGaps(transcript).Gaps!.ToArray();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        plannerGaps.Should().HaveCount(2);
        answer.Items!.Select(item => (item.GetProperty("startSec").GetDouble(), item.GetProperty("endSec").GetDouble()))
            .Should().Equal(plannerGaps.Select(gap => (gap.StartSec, gap.EndSec)));
    }

    [Fact]
    public async Task The_gaps_kind_honours_the_time_window()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, GappedTranscript([], [(0, 1), (10, 12), (20, 22)]));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps, FromSec: 5, ToSec: 21));

        answer.Items.Should().HaveCount(2);
        answer.Items![0].GetProperty("startSec").GetDouble().Should().Be(10);
        answer.Items[1].GetProperty("startSec").GetDouble().Should().Be(20);
    }

    [Fact]
    public async Task An_empty_stored_gaps_list_is_ready_and_says_none_were_reported()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, GappedTranscript([], []));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.Ready);
        answer.Items.Should().NotBeNull().And.BeEmpty();
        answer.Note.Should().Contain("found no gaps");
    }

    [Fact]
    public async Task A_transcript_stored_without_gaps_is_degraded_with_no_items()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, GappedTranscript([("hi", 0.1, 0.4, false, null)], null));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().BeNull("a transcript without gaps is not a transcript with no gaps");
        answer.Note.Should().Contain("without measured gaps");
        answer.NextStep!.Kind.Should().Be(MediaAnalysisKinds.Transcript);
        answer.NextStep.Cost.Should().Be(AnalysisCost.Metered);
    }

    [Fact]
    public async Task More_stored_gaps_than_the_planner_cap_is_degraded_and_never_truncated()
    {
        using World w = new();
        string gaps = string.Join(",", Enumerable.Range(0, SilenceTrimmer.MaxGapsPerSource + 1)
            .Select(i => $$"""{"startSec":{{i}},"endSec":{{i + 0.5}}}"""));
        w.SeedReady(MediaAnalysisKinds.Transcript, $$"""{"language":"en","truncated":false,"words":[],"gaps":[{{gaps}}]}""");

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().BeNull("an over-cap list is not truncated into a shorter, plausible one");
        answer.Note.Should().Contain("more than 20,000").And.NotContain("20,001");
    }

    [Fact]
    public async Task A_stored_gap_with_a_non_finite_bound_answers_degraded_rather_than_throwing()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript,
            """{"language":"en","truncated":false,"words":[],"gaps":[{"startSec":1e400,"endSec":2}]}""");

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().BeNull();
        answer.Note.Should().Contain("could not be read");
    }

    [Fact]
    public async Task A_stored_gap_whose_duration_overflows_answers_degraded_rather_than_throwing()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript,
            """{"language":"en","truncated":false,"words":[],"gaps":[{"startSec":-1e308,"endSec":1e308}]}""");

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Items.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_word_with_a_non_finite_confidence_answers_degraded_rather_than_throwing()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript,
            """{"language":"en","truncated":false,"words":[{"text":"hi","startSec":0.1,"endSec":0.4,"estimated":false,"confidence":1e400}]}""");

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(
            w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Words.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_transcript_without_a_words_member_is_degraded_not_found_no_speech()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript, """{"language":"en","truncated":false}""");

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(
            w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Words.Should().BeNull();
        answer.Note.Should().Contain("no words list");
    }

    [Fact]
    public void The_answer_statuses_and_kind_names_are_the_documented_wire_strings()
    {
        AnalysisAnswerStatus.Ready.Should().Be("ready");
        AnalysisAnswerStatus.Degraded.Should().Be("degraded");
        AnalysisAnswerStatus.NotAnalysed.Should().Be("notAnalysed");
        AnalysisAnswerStatus.Working.Should().Be("working");
        AnalysisAnswerStatus.Failed.Should().Be("failed");
        AnalysisAnswerStatus.Refused.Should().Be("refused");
        AnalysisAnswerStatus.Forbidden.Should().Be("forbidden");
        AnalysisAnswerStatus.NotFound.Should().Be("notFound");
        AnalysisAnswerStatus.Unavailable.Should().Be("unavailable");
        MediaAnalysisKindNames.All.Should().Equal("shots", "silences", "motion", "events", "beats", "gaps");
        MediaAnalysisKindNames.TryParse("transcript", out _).Should().BeFalse("transcript words are read through ReadProjectTranscript, not as an analysis kind");
    }

    [Fact]
    public async Task An_item_larger_than_the_page_character_cap_is_returned_whole_and_marked_truncated()
    {
        using World w = new();
        string huge = new('x', AnalysisReaderBounds.MaxCharacters + 1000);
        w.SeedReady(MediaAnalysisKindNames.Events, MediaAnalysisJson.Serialize(new AnalysisEventsResult(
            30, 1, [new AnalysisEvent("e0", huge, 0, 0.5, 1.0, null, 1.0)], 0, false)));

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Events));

        answer.Items.Should().HaveCount(1);
        answer.Truncated.Should().BeTrue();
        answer.Note.Should().Contain("character cap");
    }

    [Fact]
    public async Task A_word_larger_than_the_page_character_cap_is_returned_whole_and_marked_truncated()
    {
        using World w = new();
        string huge = new('x', AnalysisReaderBounds.MaxCharacters + 1000);
        w.SeedReady(MediaAnalysisKinds.Transcript, GappedTranscript([(huge, 0.0, 1.0, false, null)], null));

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(
            w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Words.Should().HaveCount(1);
        answer.Truncated.Should().BeTrue();
        answer.Note.Should().Contain("character cap");
    }

    [Fact]
    public async Task A_stored_word_with_a_non_finite_bound_answers_degraded_rather_than_throwing()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKinds.Transcript,
            """{"language":"en","truncated":false,"words":[{"text":"hi","startSec":1e400,"endSec":2,"estimated":false}]}""");

        TranscriptAnswer answer = await w.TranscriptReader.ReadProjectTranscriptAsync(
            w.ProjectId, new(w.MediaRef, 0, 10));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.Words.Should().BeNull();
    }

    [Fact]
    public async Task A_stored_beat_grid_with_a_non_finite_value_answers_degraded_rather_than_throwing()
    {
        using World w = new();
        w.SeedReady(MediaAnalysisKindNames.Beats, """{"bpm":1e400,"beatTimesSec":[0.5,1.0]}""");

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Beats));

        answer.Status.Should().Be(AnalysisAnswerStatus.Degraded);
        answer.BeatGrid.Should().BeNull();
    }

    [Fact]
    public async Task No_transcript_means_the_gaps_have_not_been_measured_yet()
    {
        using World w = new();

        MediaAnalysisAnswer answer = await w.Reader.GetMediaAnalysisAsync(
            w.ProjectId, new(w.MediaRef, MediaAnalysisKindNames.Gaps));

        answer.Status.Should().Be(AnalysisAnswerStatus.NotAnalysed);
        answer.Items.Should().BeNull();
        answer.Note.Should().Contain("no measured gaps");
        answer.NextStep!.Kind.Should().Be(MediaAnalysisKinds.Transcript);
        answer.NextStep.Cost.Should().Be(AnalysisCost.Metered);
    }

    private static string GappedTranscript(
        IReadOnlyList<(string Text, double Start, double End, bool Estimated, double? Confidence)> words,
        IReadOnlyList<(double Start, double End)>? gaps, bool truncated = false) =>
        MediaAnalysisJson.Serialize(new AnalysisTranscriptResult(
            "en",
            words.Select(x => new AnalysisWord(x.Text, x.Start, x.End, x.Estimated, x.Confidence)).ToList(),
            truncated,
            gaps?.Select(g => new AnalysisGap(g.Start, g.End)).ToList()));

    private static string EmptyResult(string wire) => wire switch
    {
        MediaAnalysisKindNames.Shots => ShotsResult([]),
        MediaAnalysisKindNames.Silences => SilencesResult([]),
        MediaAnalysisKindNames.Motion => MotionResult([]),
        MediaAnalysisKindNames.Events => EventsResult(0),
        _ => BeatsResult([])
    };

    private static string OneItemResult(string wire, bool truncated) => wire switch
    {
        MediaAnalysisKindNames.Shots => ShotsResult([(0, 1)], truncated),
        MediaAnalysisKindNames.Silences => SilencesResult([(0, 1)], truncated),
        MediaAnalysisKindNames.Motion => MotionResult([(0, 1)], truncated),
        MediaAnalysisKindNames.Events => EventsResult(1, truncated: truncated),
        _ => BeatsResult([0.5], truncated)
    };

    private static string ShotsResult(IReadOnlyList<(double Start, double End)> shots, bool truncated = false) =>
        MediaAnalysisJson.Serialize(new AnalysisShotsResult(shots.Select(s => new AnalysisRange(s.Start, s.End)).ToList(), truncated));

    private static string SilencesResult(IReadOnlyList<(double Start, double End)> ranges, bool truncated = false) =>
        MediaAnalysisJson.Serialize(new AnalysisSilenceResult(10, ranges.Select(r => new AnalysisRange(r.Start, r.End)).ToList(), truncated));

    private static string MotionResult(IReadOnlyList<(double Start, double End)> windows, bool truncated = false) =>
        MediaAnalysisJson.Serialize(new AnalysisMotionResult(
            windows.Select(r => new AnalysisMotionWindow(r.Start, r.End, 0.5, "low")).ToList(), truncated));

    private static string EventsResult(int count, bool truncated = false, bool degraded = false) =>
        MediaAnalysisJson.Serialize(new AnalysisEventsResult(
            30, count, Enumerable.Range(0, count)
                .Select(i => new AnalysisEvent($"e{i}", "appear", i, i * 0.5, 1.0, null, 1.0)).ToList(),
            0, truncated, MediaAnalysisJson.EventsVersion, degraded));

    private static string BeatsResult(IReadOnlyList<double> beats, bool truncated = false) =>
        MediaAnalysisJson.Serialize(new AnalysisBeatsResult(
            120, 0.5, 0, 0, 4, beats, 0, 10, 10, null, null, 1.0, true, "steady", 1.0, 1.0, truncated));

    private static string TranscriptResult(params (string Text, double Start, double End, bool Estimated)[] words) =>
        TranscriptResult(false, words);

    private static string TranscriptResult(bool truncated, params (string Text, double Start, double End, bool Estimated)[] words) =>
        JsonSerializer.Serialize(new
        {
            language = "en",
            truncated,
            words = words.Select(x => new { text = x.Text, startSec = x.Start, endSec = x.End, estimated = x.Estimated })
        }, Json);

    private sealed class World : IDisposable
    {
        private readonly Guid _organizationId;

        public InferenceApiDbContext Db { get; }
        public Guid ProjectId { get; }
        public Guid OwnerId { get; }
        public string MediaRef { get; }
        public MediaAnalysisReader Reader { get; }
        public ProjectTranscriptReader TranscriptReader { get; }

        public World()
        {
            DbContextOptions<InferenceApiDbContext> options = new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase($"analysis-readers-{Guid.NewGuid()}")
                .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            Db = new(options);
            OwnerId = Guid.NewGuid();
            _organizationId = TestTenancy.OrgOf(OwnerId);
            Project project = NewProject(_organizationId, OwnerId);
            Db.Projects.Add(project);
            ProjectFile file = AddFile(project.Id);
            Db.SaveChanges();
            ProjectId = project.Id;
            MediaRef = $"file:{file.Id}";

            Mock<ICurrentUser> user = new();
            user.SetupGet(u => u.UserId).Returns(OwnerId);
            user.SetupGet(u => u.OrganizationId).Returns(_organizationId);
            user.SetupGet(u => u.OrgRole).Returns(OrganizationRole.Owner);
            user.SetupGet(u => u.Email).Returns("owner@example.com");
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            user.SetupGet(u => u.EmailVerified).Returns(true);
            IProjectAccessService access = TestTenancy.Access(Db, user.Object);
            Reader = new(Db, access);
            TranscriptReader = new(Db, access);
        }

        public void SeedReady(string kind, string resultJson, string? summaryJson = null)
        {
            MediaAnalysisResult result = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = _organizationId,
                Digest = Guid.NewGuid().ToString("N"),
                Kind = kind,
                Language = kind == MediaAnalysisKinds.Transcript ? "en" : string.Empty,
                ResultJson = resultJson,
                SummaryJson = summaryJson ?? (kind == MediaAnalysisKinds.Events
                    ? $"{{\"version\":\"{MediaAnalysisJson.EventsVersion}\"}}"
                    : "{}"),
                CreatedAt = DateTime.UtcNow
            };
            Db.MediaAnalysisResults.Add(result);
            Seed(kind, MediaAnalysisStates.Ready, result);
        }

        public MediaAnalysisRequest Seed(string kind, string state, MediaAnalysisResult? result = null, string? reason = null)
        {
            DateTime now = DateTime.UtcNow;
            MediaAnalysisRequest row = new()
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = ProjectId,
                OrganizationId = _organizationId,
                MediaRef = MediaRef,
                Kind = kind,
                Language = kind == MediaAnalysisKinds.Transcript ? "en" : string.Empty,
                State = state,
                Reason = reason,
                ResultId = result?.Id,
                CreatedAt = now,
                UpdatedAt = now
            };
            Db.MediaAnalysisRequests.Add(row);
            Db.SaveChanges();
            return row;
        }

        public string AddForeignProjectWithShots()
        {
            Project other = NewProject(TestTenancy.OrgOf(Guid.NewGuid()), Guid.NewGuid());
            Db.Projects.Add(other);
            ProjectFile file = AddFile(other.Id);
            MediaAnalysisResult result = new()
            {
                Id = Guid.NewGuid(),
                OrganizationId = other.OrganizationId,
                Digest = Guid.NewGuid().ToString("N"),
                Kind = MediaAnalysisKindNames.Shots,
                ResultJson = ShotsResult([(0, 1)]),
                SummaryJson = "{}",
                CreatedAt = DateTime.UtcNow
            };
            Db.MediaAnalysisResults.Add(result);
            Db.MediaAnalysisRequests.Add(new MediaAnalysisRequest
            {
                Id = Guid.NewGuid(),
                RequestId = Guid.NewGuid(),
                ProjectId = other.Id,
                OrganizationId = other.OrganizationId,
                MediaRef = $"file:{file.Id}",
                Kind = MediaAnalysisKindNames.Shots,
                State = MediaAnalysisStates.Ready,
                ResultId = result.Id,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
            Db.SaveChanges();
            return $"file:{file.Id}";
        }

        private static Project NewProject(Guid organizationId, Guid ownerId) => new()
        {
            Id = Guid.NewGuid(),
            Name = "P",
            OwnerId = ownerId,
            OrganizationId = organizationId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        private ProjectFile AddFile(Guid projectId)
        {
            ProjectFile file = new()
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                OriginalFileName = "talk.mp4",
                MimeType = "video/mp4",
                StorageKey = $"projects/{projectId}/userFiles/talk.mp4",
                StorageBucket = "b",
                SizeBytes = 10,
                CsamStatus = CsamScanStatus.Clean
            };
            Db.ProjectFiles.Add(file);
            Db.MediaDerivatives.Add(new MediaDerivative
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                SourceProjectFileId = file.Id,
                SourceKind = MediaSourceKind.ProjectFile,
                SourceStorageKey = file.StorageKey,
                CacheKey = Guid.NewGuid().ToString("N"),
                Kind = MediaDerivativeKind.Thumbnail,
                StorageKey = "x",
                StorageBucket = "b",
                SourceProbeJson = new MediaSourceProbe(90, 30, 1, 1920, 1080, "h264", "aac", "mp4", 2, 48000, null, true).ToJson()
            });
            return file;
        }

        public void Dispose() => Db.Dispose();
    }
}
