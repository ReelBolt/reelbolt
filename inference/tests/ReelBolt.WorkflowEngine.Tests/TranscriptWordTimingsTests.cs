#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

/// <summary>
/// Word timings reach the sentence pass: the OpenAI-compatible parser reads both recorded response shapes, and a segment-only
/// transcript (what the production provider returns) drives the same pass from segments plus pauses, naming its unit source.
/// </summary>
public class TranscriptWordTimingsTests
{
    // Recorded shapes (trimmed): OpenAI verbose_json puts words at the top level; speaches nests them in each segment.
    private const string TopLevelWords = """
        {"task":"transcribe","language":"english","duration":4.0,"text":"Hello there. How are you",
         "segments":[{"id":0,"text":" Hello there. How are you","start":0.0,"end":4.0}],
         "words":[{"word":"Hello","start":0.0,"end":0.4},{"word":"there.","start":0.5,"end":1.0}]}
        """;

    private const string NestedWords = """
        {"task":"transcribe","language":"en","duration":4.0,"text":"Hello there.",
         "segments":[{"id":0,"text":" Hello there.","start":0.0,"end":1.0,
           "words":[{"word":"Hello","start":0.0,"end":0.4,"probability":0.9},{"word":"there.","start":0.5,"end":1.0,"probability":0.8}]}]}
        """;

    private const string SegmentsOnly = """
        {"text":"Hello there.","duration":1.0,"segments":[{"text":"Hello there.","start":0.0,"end":1.0}],"language_code":"en"}
        """;

    private static Func<string?> _lastBody = () => null;

    private static async Task<TranscriptResult> Run(string body, string baseUrl = "http://host:9002/v1/")
    {
        var handler = new Inference.FishAudioSpeechSynthesisClientTests.MockHttpMessageHandler(body, null, HttpStatusCode.OK);
        _lastBody = () => handler.LastRequestBody;
        var http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };
        var client = new TranscriptionClientFactory.RawHttpAudioTranscriptionClient(http, "m");
        TranscriptResult result = await client.TranscribeAsync(new MemoryStream([1, 2]), "a.wav", null, true, CancellationToken.None);
        handler.LastRequestBody.Should().Contain("verbose_json").And.Contain("timestamp_granularities[]").And.Contain("word");
        return result;
    }

    [Theory]
    [InlineData("https://api.openai.com/v1/", false)]
    [InlineData("https://eu.api.openai.com/v1/", false)]
    [InlineData("https://openai.com/v1/", false)]
    [InlineData("https://api.openai.com.evil.example/v1/", true)]
    [InlineData("https://notopenai.com/v1/", true)]
    [InlineData("https://res.openai.azure.com/openai/", true)]
    [InlineData("http://whisper:8000/v1/", true)]
    public async Task The_vad_filter_field_is_sent_only_to_servers_that_accept_it(string baseUrl, bool sent)
    {
        await Run(SegmentsOnly, baseUrl);
        (_lastBody() ?? string.Empty).Contains("vad_filter", StringComparison.Ordinal).Should().Be(sent);
    }

    [Fact]
    public async Task Nested_words_with_a_null_or_non_number_time_are_skipped_not_fatal()
    {
        const string body = """
            {"text":"a b c","segments":[{"id":0,"text":"a b c","start":0.0,"end":1.0,
              "words":[{"word":"a","start":null,"end":0.3},{"word":"b","start":"0.3","end":0.6},{"word":"c","start":0.6,"end":1.0}]}]}
            """;
        TranscriptResult r = await Run(body);
        r.Words.Select(w => w.Text).Should().Equal("c");
    }

    [Fact]
    public async Task Top_level_words_are_parsed()
    {
        TranscriptResult r = await Run(TopLevelWords);
        r.Words.Select(w => w.Text).Should().Equal("Hello", "there.");
    }

    [Fact]
    public async Task Words_nested_in_segments_are_parsed()
    {
        TranscriptResult r = await Run(NestedWords);
        r.Words.Should().HaveCount(2);
        r.Words[1].EndSec.Should().Be(1.0);
    }

    [Fact]
    public async Task A_provider_that_reports_word_confidence_keeps_it()
    {
        TranscriptResult r = await Run(NestedWords);
        r.Words.Select(w => w.Confidence).Should().Equal(0.9, 0.8);
    }

    [Fact]
    public async Task A_provider_that_reports_no_word_confidence_leaves_it_null()
    {
        TranscriptResult r = await Run(TopLevelWords);
        r.Words.Select(w => w.Confidence).Should().OnlyContain(c => c == null, "an absent confidence is not defaulted to 1.0");
    }

    [Fact]
    public async Task A_segment_only_response_has_no_words()
    {
        TranscriptResult r = await Run(SegmentsOnly);
        r.Words.Should().BeEmpty();
        r.Segments.Should().HaveCount(1);
    }

    [Fact]
    public async Task Another_provider_reports_no_gaps_member()
    {
        TranscriptResult r = await Run(TopLevelWords);
        r.Gaps.Should().BeNull("only a provider that measures silences reports gaps; this one does not");
    }

    private static VideoAnalysisArtifact Artifact(IReadOnlyList<VideoAnalysisSegment> segments, IReadOnlyList<VideoAnalysisWord> words, IReadOnlyList<VideoAnalysisSilenceSpan> silences)
    {
        VideoAnalysisMedia media = new(60, 30, 1, 1920, 1080, "h264", "aac");
        return new VideoAnalysisArtifact(
            2, media, [new VideoAnalysisShot("s1", 0, 60)], silences, segments, words, [], new VideoAnalysisProvenance(VideoTranscriptionMode.Optional, true, false));
    }

    [Fact]
    public void Words_drive_the_units_and_are_reported_as_words()
    {
        var artifact = Artifact([], [new("w1", 1, 1.5, "Hello"), new("w2", 1.6, 2, "there."), new("w3", 2.2, 2.8, "Bye.")], []);
        Dictionary<int, (string Source, string? Reason)> report = [];
        var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report);
        units[0].Should().HaveCount(2);
        report[0].Should().Be(("words", null));
    }

    [Fact]
    public void Segments_without_words_use_pauses_and_report_the_reason()
    {
        // Two unpunctuated segments with a 0.6 s measured pause inside the first: three units, cut only at segment and pause edges.
        var segments = new List<VideoAnalysisSegment>
        {
            new("g1", null, 1, 6, "so we started the day early and then"),
            new("g2", null, 6.1, 9, "we left")
        };
        var silences = new List<VideoAnalysisSilenceSpan> { new("sil1", 3, 3.6) };
        var artifact = Artifact(segments, [], silences);
        Dictionary<int, (string Source, string? Reason)> report = [];
        var units = VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report);
        units[0].Select(u => (u.StartSec, u.EndSec)).Should().Equal((1, 3), (3.6, 9));
        report[0].Should().Be(("segments+pauses", "no_word_timings"));
        VideoCompileStepExecutor.BuildSentenceUnitsNode(report)!["sources"]!["0"]!["unitSource"]!.GetValue<string>().Should().Be("segments+pauses");
    }

    [Fact]
    public void A_source_with_no_transcript_is_reported_not_skipped_silently()
    {
        var artifact = Artifact([], [], []);
        Dictionary<int, (string Source, string? Reason)> report = [];
        VideoCompileStepExecutor.BuildSentenceUnits(artifact, [0], new HashSet<int>(), report).Should().BeEmpty();
        report[0].Should().Be(("none", "no_transcript"));
    }
}
