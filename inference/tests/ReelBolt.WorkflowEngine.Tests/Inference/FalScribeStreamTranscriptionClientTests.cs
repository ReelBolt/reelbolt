#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.Inference;

/// <summary>
/// The stream-to-URL adapter and factory arm for fal Scribe: the WAV is uploaded to fal's own CDN, the returned
/// <c>file_url</c> is what Scribe transcribes, and a row the factory cannot build never becomes a client. Every
/// test replays hand-written documents shaped like the vendor's own SDK/queue documents; nothing calls fal.
/// </summary>
public class FalScribeStreamTranscriptionClientTests
{
    private const string Model = "fal-ai/elevenlabs/speech-to-text/scribe-v2";
    private const string UploadUrl = "https://v3b.fal.media/upload/abc?sig=1";
    private const string FileUrl = "https://v3b.fal.media/files/audio.wav";

    private const string SpokenResult = """
        {
          "text": "hello there",
          "language_code": "eng",
          "language_probability": 0.99,
          "words": [
            {"type": "word", "text": "hello", "start": 0.1, "end": 0.4, "speaker_id": null},
            {"type": "word", "text": "there", "start": 0.4, "end": 0.9, "speaker_id": null}
          ]
        }
        """;

    private static AudioStubHandler Handler(
        HttpStatusCode initiateStatus = HttpStatusCode.OK,
        string initiateBody = "",
        HttpStatusCode putStatus = HttpStatusCode.OK,
        string? uploadUrl = null,
        string? fileUrl = null)
    {
        Queue<string> statuses = new(["fal-music-status-in-queue.json", "fal-music-status-in-progress.json"]);
        return new AudioStubHandler(request =>
        {
            string host = request.RequestUri!.Host;
            if (host == "rest.fal.ai")
            {
                string body = initiateStatus == HttpStatusCode.OK
                    ? "{\"upload_url\":\"" + (uploadUrl ?? UploadUrl) + "\",\"file_url\":\"" + (fileUrl ?? FileUrl) + "\"}"
                    : initiateBody;
                return AudioFixtures.Json(body, initiateStatus);
            }

            if (request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(putStatus);
            }

            if (request.Method == HttpMethod.Post)
            {
                return AudioFixtures.Json(AudioFixtures.Text("fal-music-submit.json"));
            }

            if (request.RequestUri.AbsolutePath.EndsWith("/status", StringComparison.Ordinal))
            {
                return AudioFixtures.Json(statuses.Count > 0
                    ? AudioFixtures.Text(statuses.Dequeue())
                    : AudioFixtures.Text("fal-music-status-completed.json"));
            }

            return AudioFixtures.Json(SpokenResult);
        });
    }

    private static FalScribeStreamTranscriptionClient Adapter(AudioStubHandler handler)
    {
        HttpClient queue = new(handler) { BaseAddress = new Uri("https://queue.fal.run") };
        HttpClient upload = new(handler) { BaseAddress = new Uri("https://rest.fal.ai") };
        FalAiScribeTranscriptionClient scribe = new(
            queue, AudioFixtures.Key, pollInterval: TimeSpan.Zero, delay: (_, _) => Task.CompletedTask);
        return new FalScribeStreamTranscriptionClient(scribe, upload, AudioFixtures.Key);
    }

    [Fact]
    public async Task The_wav_is_uploaded_to_fals_cdn_and_scribe_is_given_the_returned_file_url()
    {
        AudioStubHandler api = Handler();

        TranscriptResult result = await Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "chunk-0.wav", "en", wordTimestamps: true, CancellationToken.None);

        HttpRequestMessage initiate = api.Requests.Find(r => r.RequestUri!.Host == "rest.fal.ai")!;
        initiate.Method.Should().Be(HttpMethod.Post);
        initiate.RequestUri!.PathAndQuery.Should().Be("/storage/upload/initiate?storage_type=fal-cdn-v3");
        initiate.Headers.GetValues("Authorization").Should().ContainSingle().Which.Should().Be("Key test");
        initiate.Headers.GetValues("X-Fal-Object-Lifecycle").Should().ContainSingle()
            .Which.Should().Be("{\"expiration_duration_seconds\":3600}");
        using (JsonDocument body = JsonDocument.Parse(api.Bodies[api.Requests.IndexOf(initiate)]))
        {
            body.RootElement.GetProperty("content_type").GetString().Should().Be("audio/wav");
            body.RootElement.GetProperty("file_name").GetString().Should().Be("audio.wav");
        }

        HttpRequestMessage put = api.Requests.Find(r => r.Method == HttpMethod.Put)!;
        put.RequestUri!.ToString().Should().Be(UploadUrl);
        put.Headers.Contains("Authorization").Should().BeFalse("the key must never reach the CDN host");
        put.Content!.Headers.ContentType!.MediaType.Should().Be("audio/wav");

        HttpRequestMessage submit = api.Requests.Find(r => r.Method == HttpMethod.Post && r.RequestUri!.Host == "queue.fal.run")!;
        using (JsonDocument body = JsonDocument.Parse(api.Bodies[api.Requests.IndexOf(submit)]))
        {
            body.RootElement.GetProperty("audio_url").GetString().Should().Be(FileUrl);
            body.RootElement.GetProperty("diarize").GetBoolean().Should().BeFalse();
            body.RootElement.GetProperty("language_code").GetString().Should().Be("eng");
        }

        result.Text.Should().Be("hello there");
        result.Words.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_refused_upload_initiate_surfaces_its_status_and_never_submits()
    {
        AudioStubHandler api = Handler(initiateStatus: HttpStatusCode.Forbidden, initiateBody: "{\"detail\":\"balance\"}");

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "queue.fal.run");
    }

    [Fact]
    public async Task A_failed_put_surfaces_as_a_request_exception_and_never_submits()
    {
        AudioStubHandler api = Handler(putStatus: HttpStatusCode.InternalServerError);

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "queue.fal.run");
    }

    [Fact]
    public async Task An_upload_url_on_a_private_address_is_refused_before_the_bytes_are_sent()
    {
        AudioStubHandler api = Handler(uploadUrl: "https://10.0.0.5/upload");

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "10.0.0.5");
    }

    [Fact]
    public async Task An_upload_url_on_a_foreign_public_host_is_refused_before_the_bytes_are_sent()
    {
        AudioStubHandler api = Handler(uploadUrl: "https://evil.example/upload");

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "evil.example");
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "queue.fal.run");
    }

    [Fact]
    public async Task A_file_url_on_a_foreign_public_host_is_refused_before_scribe_is_called()
    {
        AudioStubHandler api = Handler(fileUrl: "https://evil.example/audio.wav");

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        api.Requests.Should().NotContain(r => r.Method == HttpMethod.Put);
        api.Requests.Should().NotContain(r => r.RequestUri!.Host == "queue.fal.run");
    }

    [Fact]
    public async Task An_initiate_document_without_file_url_is_refused()
    {
        AudioStubHandler api = Handler(fileUrl: "");

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(AudioFixtures.Silence), "a.wav", null, true, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("file_url");
    }

    [Fact]
    public async Task An_empty_stream_is_refused_before_any_request()
    {
        AudioStubHandler api = Handler();

        Func<Task> act = () => Adapter(api).TranscribeAsync(
            new MemoryStream(), "a.wav", null, true, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        api.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(InferenceProviderKind.AzureOpenAI, true)]
    [InlineData(InferenceProviderKind.OpenAICompatible, true)]
    [InlineData(InferenceProviderKind.FishAudio, true)]
    [InlineData(InferenceProviderKind.FalAi, true)]
    [InlineData(InferenceProviderKind.Anthropic, false)]
    [InlineData(InferenceProviderKind.Gemini, false)]
    [InlineData(InferenceProviderKind.DeepSeek, false)]
    [InlineData(InferenceProviderKind.ElevenLabs, false)]
    public void CanConstruct_matches_the_factory_arms(InferenceProviderKind kind, bool expected)
    {
        TranscriptionClientFactory.CanConstruct(kind).Should().Be(expected);
    }

    [Fact]
    public void The_factory_builds_and_caches_a_fal_scribe_client()
    {
        TranscriptionClientFactory factory = new();
        ResolvedTranscriptionProvider provider = FalProvider("key");

        ITranscriptionClient first = factory.Get(provider);
        ITranscriptionClient second = factory.Get(provider);

        first.Should().NotBeNull();
        first.Should().BeSameAs(second);
    }

    [Fact]
    public void A_fal_row_with_no_key_is_refused_rather_than_reading_the_environment()
    {
        TranscriptionClientFactory factory = new();

        Action build = () => factory.Get(FalProvider(""));

        build.Should().Throw<InvalidOperationException>();
    }

    private static ResolvedTranscriptionProvider FalProvider(string key) =>
        new(Guid.NewGuid(), "fal-scribe", InferenceProviderKind.FalAi, "https://queue.fal.run", Model, key, 60);
}
