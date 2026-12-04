#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.Billing;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Inference;

/// <summary>
/// The fal.ai ElevenLabs Scribe v2 transcription client: the mapping of the endpoint's result document onto
/// <see cref="TranscriptResult"/>, the queue request it sends, and the errors it surfaces. Every queue test
/// replays hand-written documents shaped like the endpoint's OpenAPI output (read 2026-11-29); no test calls
/// fal except the one gated by <see cref="ScribeLiveFactAttribute"/>.
/// </summary>
public class FalAiScribeTranscriptionClientTests
{
    private const string Model = "fal-ai/elevenlabs/speech-to-text/scribe-v2";
    private const string Source = "https://storage.example.test/source/interview.wav?X-Amz-Signature=abc";

    private const string SpokenResult = """
        {
          "text": "Hello, world!",
          "language_code": "eng",
          "language_probability": 0.99,
          "words": [
            {"type": "word", "text": "Hello,", "start": 0.1, "end": 0.5, "speaker_id": null},
            {"type": "spacing", "text": " ", "start": 0.5, "end": 0.6, "speaker_id": null},
            {"type": "audio_event", "text": "(laughter)", "start": 0.6, "end": 0.9, "speaker_id": null},
            {"type": "word", "text": "world!", "start": 0.9, "end": 1.4, "speaker_id": "speaker_0"}
          ]
        }
        """;

    private static AudioStubHandler Queue(
        string result = SpokenResult, HttpStatusCode resultStatus = HttpStatusCode.OK,
        HttpStatusCode submitStatus = HttpStatusCode.OK, string submitBody = "", string? completed = null)
    {
        Queue<string> statuses = new(["fal-music-status-in-queue.json", "fal-music-status-in-progress.json"]);
        return new AudioStubHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return submitStatus == HttpStatusCode.OK
                    ? AudioFixtures.Json(AudioFixtures.Text("fal-music-submit.json"))
                    : AudioFixtures.Json(submitBody, submitStatus);
            }

            if (request.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal))
            {
                return AudioFixtures.Json(statuses.Count > 0
                    ? AudioFixtures.Text(statuses.Dequeue())
                    : completed ?? AudioFixtures.Text("fal-music-status-completed.json"));
            }

            return AudioFixtures.Json(result, resultStatus);
        });
    }

    private static FalAiScribeTranscriptionClient Client(AudioStubHandler handler, TimeSpan? pollTimeout = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://queue.fal.run") }, AudioFixtures.Key,
            pollInterval: TimeSpan.Zero, pollTimeout: pollTimeout, delay: (_, _) => Task.CompletedTask);

    private static TranscriptResult Map(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return FalAiScribeTranscriptionClient.MapOutput(document.RootElement);
    }

    [Fact]
    public void Words_keep_their_own_bounds_and_punctuation_while_spacing_and_audio_events_are_dropped()
    {
        TranscriptResult result = Map(SpokenResult);

        result.Text.Should().Be("Hello, world!");
        result.Language.Should().Be("eng");
        result.Words.Select(w => w.Text).Should().Equal("Hello,", "world!");
        result.Words[0].StartSec.Should().Be(0.1);
        result.Words[0].EndSec.Should().Be(0.5);
        result.Words[1].StartSec.Should().Be(0.9);
        result.Words[1].EndSec.Should().Be(1.4);
        result.Words[0].Speaker.Should().BeNull();
        result.Words[1].Speaker.Should().Be("speaker_0");
    }

    [Fact]
    public void A_spacing_entry_never_becomes_a_word_and_always_becomes_a_gap()
    {
        TranscriptResult result = Map(SpokenResult);

        result.Words.Select(w => w.Text).Should().Equal("Hello,", "world!");
        result.Gaps.Should().NotBeNull();
        TranscriptGap gap = result.Gaps!.Should().ContainSingle().Subject;
        gap.StartSec.Should().Be(0.5);
        gap.EndSec.Should().Be(0.6);
        gap.DurationSec.Should().BeApproximately(0.1, 1e-9);
    }

    [Fact]
    public void Scribe_reports_no_per_word_confidence_so_each_word_confidence_is_null()
    {
        TranscriptResult result = Map(SpokenResult);

        result.Words.Select(w => w.Confidence).Should().OnlyContain(c => c == null, "Scribe gives no per-word confidence; it is never defaulted");
    }

    [Fact]
    public void A_transcript_without_spacing_reports_an_empty_gap_list_rather_than_an_inferred_one()
    {
        TranscriptResult result = Map("""
            {
              "text": "a b",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "a", "start": 0.0, "end": 0.3, "speaker_id": null},
                {"type": "word", "text": "b", "start": 3.0, "end": 3.4, "speaker_id": null}
              ]
            }
            """);

        result.Gaps.Should().NotBeNull("Scribe reports gaps, and it found none here");
        result.Gaps.Should().BeEmpty("the 2.7 s between the words is not a vendor-measured gap");
    }

    [Fact]
    public void An_inverted_spacing_bound_is_swapped_so_no_gap_runs_backwards()
    {
        TranscriptResult result = Map("""
            {
              "text": "a b",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "a", "start": 0.0, "end": 0.3, "speaker_id": null},
                {"type": "spacing", "text": " ", "start": 1.0, "end": 0.4, "speaker_id": null},
                {"type": "word", "text": "b", "start": 1.0, "end": 1.4, "speaker_id": null}
              ]
            }
            """);

        TranscriptGap gap = result.Gaps!.Should().ContainSingle().Subject;
        gap.StartSec.Should().Be(0.4);
        gap.EndSec.Should().Be(1.0);
    }

    [Fact]
    public void The_full_text_becomes_one_segment_spanning_the_first_word_start_to_the_last_word_end()
    {
        TranscriptResult result = Map(SpokenResult);

        result.Segments.Should().ContainSingle();
        result.Segments[0].Text.Should().Be("Hello, world!");
        result.Segments[0].StartSec.Should().Be(0.1);
        result.Segments[0].EndSec.Should().Be(1.4);
        result.Segments[0].NoSpeechProb.Should().BeNull("Scribe reports no Whisper-style confidence figures");
    }

    [Fact]
    public void An_empty_transcript_has_no_words_and_no_segment()
    {
        TranscriptResult result = Map("""
            {"text": "", "language_code": "ita", "language_probability": 0.0, "words": []}
            """);

        result.Text.Should().BeEmpty();
        result.Words.Should().BeEmpty();
        result.Segments.Should().BeEmpty("a zero-length segment would read as a confident empty result");
        result.Language.Should().Be("ita");
    }

    [Fact]
    public void Unpunctuated_text_is_preserved_verbatim_in_both_text_and_segment()
    {
        const string run = "hello world this is one long run without any punctuation";
        TranscriptResult result = Map("""
            {
              "text": "hello world this is one long run without any punctuation",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "hello", "start": 0.0, "end": 0.4, "speaker_id": null},
                {"type": "word", "text": "punctuation", "start": 3.1, "end": 3.9, "speaker_id": null}
              ]
            }
            """);

        result.Text.Should().Be(run);
        result.Segments.Should().ContainSingle().Which.Text.Should().Be(run);
    }

    [Fact]
    public void A_word_whose_end_crosses_a_silence_gap_keeps_the_vendor_bounds()
    {
        TranscriptResult result = Map("""
            {
              "text": "before after",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "before", "start": 10.0, "end": 12.5, "speaker_id": null},
                {"type": "word", "text": "after", "start": 15.0, "end": 15.8, "speaker_id": null}
              ]
            }
            """);

        result.Words[0].EndSec.Should().Be(12.5);
        result.Words[1].StartSec.Should().Be(15.0);
        result.Segments[0].EndSec.Should().Be(15.8);
    }

    [Fact]
    public void A_word_with_missing_bounds_is_kept_and_bounded_by_its_neighbours()
    {
        TranscriptResult result = Map("""
            {
              "text": "kept ? next",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "kept", "start": 0.0, "end": 0.4, "speaker_id": null},
                {"type": "spacing", "text": " ", "start": 0.4, "end": 0.5, "speaker_id": null},
                {"type": "word", "text": "?", "start": null, "end": null, "speaker_id": null},
                {"type": "word", "text": "next", "start": 0.9, "end": 1.4, "speaker_id": null}
              ]
            }
            """);

        result.Words.Select(w => w.Text).Should().Equal("kept", "?", "next");
        result.Words[1].StartSec.Should().Be(0.5, "the nearest preceding timed entry's end bounds the start");
        result.Words[1].EndSec.Should().Be(0.9, "the nearest following timed entry's start bounds the end");
        result.Segments[0].StartSec.Should().Be(0.0);
        result.Segments[0].EndSec.Should().Be(1.4);
    }

    [Fact]
    public void A_word_with_only_a_missing_start_takes_its_end_from_the_vendor_bounds()
    {
        TranscriptResult result = Map("""
            {
              "text": "here now",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "here", "start": 2.0, "end": 2.4, "speaker_id": null},
                {"type": "word", "text": "now", "start": null, "end": 3.1, "speaker_id": null}
              ]
            }
            """);

        result.Words[1].StartSec.Should().Be(2.4);
        result.Words[1].EndSec.Should().Be(3.1);
    }

    [Fact]
    public void An_inverted_word_bound_is_swapped_so_no_segment_runs_backwards()
    {
        TranscriptResult result = Map("""
            {
              "text": "backwards",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "backwards", "start": 5.0, "end": 2.0, "speaker_id": null}
              ]
            }
            """);

        result.Words[0].StartSec.Should().Be(2.0);
        result.Words[0].EndSec.Should().Be(5.0);
        result.Segments[0].StartSec.Should().Be(2.0);
        result.Segments[0].EndSec.Should().Be(5.0);
    }

    [Fact]
    public void A_negative_word_bound_is_clamped_to_zero()
    {
        TranscriptResult result = Map("""
            {
              "text": "early",
              "language_code": "eng",
              "language_probability": 0.9,
              "words": [
                {"type": "word", "text": "early", "start": -0.7, "end": 0.5, "speaker_id": null}
              ]
            }
            """);

        result.Words[0].StartSec.Should().Be(0.0);
        result.Words[0].EndSec.Should().Be(0.5);
        result.Segments[0].StartSec.Should().Be(0.0);
    }

    [Fact]
    public void A_document_over_the_entry_budget_is_refused_and_names_the_count()
    {
        string json = UntimedWords(FalAiScribeTranscriptionClient.EntrySlack + 1);

        Action map = () => Map(json);

        map.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain((FalAiScribeTranscriptionClient.EntrySlack + 1).ToString());
    }

    [Fact]
    public void A_document_exactly_at_the_entry_budget_is_accepted()
    {
        TranscriptResult result = Map(UntimedWords(FalAiScribeTranscriptionClient.EntrySlack));

        result.Words.Should().HaveCount(FalAiScribeTranscriptionClient.EntrySlack);
    }

    [Fact]
    public void Filling_missing_bounds_is_linear_in_the_entry_count()
    {
        const int count = 100_000;
        string json = TimedWords(count);

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        TranscriptResult result = Map(json);
        watch.Stop();

        result.Words.Should().HaveCount(count);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
            "a per-word rescan would be quadratic and blow this bound on a vendor-controlled list");
    }

    private static string UntimedWords(int count)
    {
        const string entry = "{\"type\":\"word\",\"text\":\"w\",\"start\":null,\"end\":null,\"speaker_id\":null}";
        return "{\"text\":\"words\",\"language_code\":\"eng\",\"language_probability\":0.9,\"words\":["
            + string.Join(",", Enumerable.Repeat(entry, count)) + "]}";
    }

    private static string TimedWords(int count)
    {
        IEnumerable<string> entries = Enumerable.Range(0, count)
            .Select(i => "{\"type\":\"word\",\"text\":\"w\",\"start\":" + i + ",\"end\":" + (i + 0.5) + ",\"speaker_id\":null}");
        return "{\"text\":\"words\",\"language_code\":\"eng\",\"language_probability\":0.9,\"words\":["
            + string.Join(",", entries) + "]}";
    }

    [Theory]
    [InlineData("en", "eng")]
    [InlineData("EN-us", "eng")]
    [InlineData("it-IT", "ita")]
    [InlineData("Italiano", "ita")]
    [InlineData("english", "eng")]
    [InlineData("deu", "deu")]
    [InlineData("fr", "fra")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("klingon", null)]
    public void Our_locale_maps_to_scribes_three_letter_code_and_an_unknown_value_means_detect(
        string language, string? expected)
    {
        FalAiScribeTranscriptionClient.ToLanguageCode(language).Should().Be(expected);
    }

    [Fact]
    public async Task Happy_path_sends_the_expected_body_walks_the_queue_and_maps_the_result()
    {
        AudioStubHandler api = Queue();

        TranscriptResult result = await Client(api).TranscribeAsync(Source, "en", CancellationToken.None);

        HttpRequestMessage submit = api.Requests[0];
        submit.Method.Should().Be(HttpMethod.Post);
        submit.RequestUri!.ToString().Should().Be("https://queue.fal.run/" + Model);
        submit.Headers.GetValues("Authorization").Should().ContainSingle().Which.Should().Be("Key test");

        using JsonDocument body = JsonDocument.Parse(api.Bodies[0]);
        body.RootElement.GetProperty("audio_url").GetString().Should().Be(Source);
        body.RootElement.GetProperty("diarize").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("tag_audio_events").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("language_code").GetString().Should().Be("eng");
        body.RootElement.TryGetProperty("keyterms", out _).Should().BeFalse("keyterms add 30% and are never sent");

        api.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)).Should().Be(3);
        result.Text.Should().Be("Hello, world!");
        result.Words.Should().HaveCount(2);
        result.Language.Should().Be("eng");
    }

    [Fact]
    public async Task A_blank_language_omits_language_code_so_scribe_detects_it()
    {
        AudioStubHandler api = Queue();

        await Client(api).TranscribeAsync(Source, null, CancellationToken.None);

        using JsonDocument body = JsonDocument.Parse(api.Bodies[0]);
        body.RootElement.TryGetProperty("language_code", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://x.test/a.wav")]
    [InlineData("http://x.test/a.wav")]
    [InlineData("https://user:pw@x.test/a.wav")]
    public async Task A_source_that_is_not_an_https_presigned_get_is_refused_before_anything_is_sent(string source)
    {
        AudioStubHandler api = Queue();

        Func<Task> act = () => Client(api).TranscribeAsync(source, "en", CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        api.Requests.Should().BeEmpty();
    }

    [Fact]
    public void A_blank_key_throws_when_the_client_is_built()
    {
        Action build = () => _ = new FalAiScribeTranscriptionClient(new HttpClient(), " ");

        build.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task A_402_at_submit_surfaces_as_a_payment_required_request_exception()
    {
        AudioStubHandler api = Queue(submitStatus: HttpStatusCode.PaymentRequired, submitBody: "{\"detail\":\"Exhausted balance\"}");

        Func<Task> act = () => Client(api).TranscribeAsync(Source, "en", CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
    }

    [Fact]
    public async Task A_5xx_at_submit_surfaces_as_a_request_exception_with_the_status()
    {
        AudioStubHandler api = Queue(submitStatus: HttpStatusCode.InternalServerError, submitBody: "{\"detail\":\"try later\"}");

        Func<Task> act = () => Client(api).TranscribeAsync(Source, "en", CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task A_refused_result_route_throws_naming_the_endpoint()
    {
        AudioStubHandler api = Queue(resultStatus: HttpStatusCode.UnprocessableEntity, result: "{\"detail\":\"cannot fetch\"}");

        Func<Task> act = () => Client(api).TranscribeAsync(Source, "en", CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(Model);
    }

    [Fact]
    public async Task Exhausting_the_poll_budget_is_a_timeout_that_is_not_retried()
    {
        AudioStubHandler api = Queue(completed: "{\"status\":\"IN_PROGRESS\"}");

        Func<Task> act = () => Client(api, pollTimeout: TimeSpan.Zero).TranscribeAsync(Source, "en", CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [ScribeLiveFact]
    public async Task A_real_call_behind_the_live_flag_transcribes_audio()
    {
        string key = ScribeLiveEnvironment.Require(ScribeLiveEnvironment.Key);
        string audioUrl = ScribeLiveEnvironment.Require(ScribeLiveEnvironment.AudioUrl);

        using HttpClient http = new() { BaseAddress = new Uri("https://queue.fal.run"), Timeout = TimeSpan.FromMinutes(15) };
        FalAiScribeTranscriptionClient client = new(http, key, pollTimeout: TimeSpan.FromMinutes(10));

        TranscriptResult result = await client.TranscribeAsync(audioUrl, "en", CancellationToken.None);

        result.Text.Should().NotBeNullOrWhiteSpace();
        result.Words.Should().NotBeEmpty();
    }

    [Fact]
    public void The_price_book_prefills_the_published_per_second_scribe_price()
    {
        SuggestedPrice price = PriceBook.SuggestFor(
            InferenceProviderKind.FalAi, InferenceProviderCapability.Transcription,
            FalAiScribeTranscriptionClient.DefaultModel).Single();

        price.Unit.Should().Be(UsageKind.AsrAudioSeconds);
        price.CostUsdPerUnit.Should().Be(0.000133333333m);
        price.Notes.Should().Contain("$0.008 per minute of input audio").And.Contain("published vendor list price");
    }

    [Fact]
    public void A_fal_transcription_usage_with_no_price_row_fails_closed()
    {
        DateTime at = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        PricedCapability capability = new(Guid.NewGuid(), Guid.NewGuid(), null,
            InferenceProviderKind.FalAi, InferenceProviderCapability.Transcription,
            FalAiScribeTranscriptionClient.DefaultModel);
        ModelPriceSnapshot snapshot = new([capability], [], []);

        Action price = () => ModelPriceService.Price(snapshot, new PriceRequest(
            capability.Id, null, InferenceProviderKind.FalAi, InferenceProviderCapability.Transcription,
            FalAiScribeTranscriptionClient.DefaultModel, UsageKind.AsrAudioSeconds, null, UsageBillingMode.Platform, 60m), at);

        price.Should().Throw<UnpricedUsageException>();
    }
}

/// <summary>
/// Skips the one real Scribe call at discovery time unless <c>REELBOLT_SCRIBE_LIVE=1</c>, <c>FAL_KEY</c>
/// and <c>REELBOLT_SCRIBE_LIVE_AUDIO_URL</c> (a presigned GET of the audio to transcribe) are all set, so
/// the ordinary suite never depends on the network or on a funded fal.ai account.
/// </summary>
public sealed class ScribeLiveFactAttribute : FactAttribute
{
    public ScribeLiveFactAttribute()
    {
        string[] missing = ScribeLiveEnvironment.MissingVariables();
        if (missing.Length > 0)
        {
            Skip = "Requires REELBOLT_SCRIBE_LIVE=1 plus a funded fal.ai key and a presigned audio URL. Missing: "
                + string.Join(", ", missing) + ".";
        }
    }
}

/// <summary>The environment contract of the gated Scribe live call.</summary>
public static class ScribeLiveEnvironment
{
    public const string Flag = "REELBOLT_SCRIBE_LIVE";
    public const string Key = "FAL_KEY";
    public const string AudioUrl = "REELBOLT_SCRIBE_LIVE_AUDIO_URL";

    private static readonly string[] RequiredVariables = [Flag, Key, AudioUrl];

    public static string[] MissingVariables() =>
        RequiredVariables
            .Where(name => name == Flag
                ? Environment.GetEnvironmentVariable(name) != "1"
                : string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            .ToArray();

    public static string Require(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException(
                $"Environment variable {name} is not set. This test should have been skipped.");
}
