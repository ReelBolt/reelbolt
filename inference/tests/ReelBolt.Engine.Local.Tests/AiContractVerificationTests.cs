using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Inference;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiContractVerificationTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string FakeKey = "fake-key-not-real-0123456789";
    private const string OwnKeyVideoStart = """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":10}}""";
    private const string VideoStart = """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true,"acceptedEstimate":{"kind":"credits","high":10}}""";
    private const string VideoNotAccepted = """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768P","aspectRatio":"16:9"}}""";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ai-verify-" + Guid.NewGuid().ToString("N"));
    private readonly List<StubHttp> _stubs = [];
    private LocalEngineServer? _server;
    private HttpClient _cookie = null!;
    private string _root = null!;
    private string _project = null!;

    private string Ai => $"/api/v1/projects/{_project}/local/ai";

    public Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(Path.Combine(_base, "export", "editor", "local"));
        File.WriteAllText(Path.Combine(_base, "export", "editor", "local", "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        File.WriteAllBytes(Path.Combine(_root, "trip", "clip.mp4"), new byte[1000]);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        foreach (var stub in _stubs)
        {
            await stub.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Start_without_consent_or_without_accepting_the_estimate_never_reaches_the_provider()
    {
        var video = new StubVideoClient();
        await StartAsync(OwnKeyVideoConfig(null), new StubOperations(video));

        var noConsent = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var notAccepted = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoNotAccepted));
        var acceptedFalse = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart.Replace("\"acceptEstimate\":true", "\"acceptEstimate\":false")));

        await ExpectRefusal(noConsent, "ai_consent_required");
        await ExpectRefusal(notAccepted, "ai_estimate_not_accepted");
        await ExpectRefusal(acceptedFalse, "ai_estimate_not_accepted");
        video.Submitted.Should().Be(0);
    }

    [Fact]
    public async Task Cloud_start_without_consent_makes_no_broker_call()
    {
        var broker = await StubHttp.StartAsync(_ => (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":1,"balanceCredits":5,"affordable":true}""")));
        _stubs.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", VideoStart)));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        estimate["code"]!.GetValue<string>().Should().Be("ai_consent_required");
        await ExpectRefusal(start, "ai_consent_required");
        broker.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_from_own_key_to_cloud_invalidates_the_consent()
    {
        await StartAsync(OwnKeyVideoConfig(null), new StubOperations(new StubVideoClient()));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        await StopAsync();

        await StartAsync(AiConfig.Parse("""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"http://127.0.0.1:9","brokerToken":"t"}}"""));
        var status = Json(await _cookie.GetAsync($"{Ai}/video"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        status["consent"]!.GetValue<bool>().Should().BeFalse();
        status["consentedTo"]!.GetValue<string>().Should().Be("api.example.test");
        status["providerHost"].Should().BeNull();
        status["capUsd"].Should().BeNull();
        await ExpectRefusal(start, "ai_consent_required");
    }

    [Fact]
    public async Task Cloud_consent_is_bound_to_reelbolt_cloud()
    {
        await StartAsync(AiConfig.Parse("""{"voice":{"mode":"cloud"},"cloud":{"brokerUrl":"http://127.0.0.1:9","brokerToken":"t"}}"""));

        var status = Json(await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent")));

        status["consent"]!.GetValue<bool>().Should().BeTrue();
        status["consentedTo"]!.GetValue<string>().Should().Be("reelbolt-cloud");
        status["mode"]!.GetValue<string>().Should().Be("cloud");
    }

    [Fact]
    public async Task A_succeeded_result_is_listed_by_the_files_route_as_video()
    {
        await StartAsync(OwnKeyVideoConfig(null), new StubOperations(new StubVideoClient()));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var job = await StartAndWaitAsync();

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/files"))!.AsArray();
        var file = files.Single(f => f!["id"]!.GetValue<string>() == job["fileId"]!.GetValue<string>())!;
        file["fileName"]!.GetValue<string>().Should().StartWith("generated-clip-").And.EndWith(".mp4");
        file["mimeType"]!.GetValue<string>().Should().StartWith("video/");
    }

    [Fact]
    public async Task A_failed_provider_job_leaves_no_file()
    {
        await StartAsync(OwnKeyVideoConfig(null), new StubOperations(new StubVideoClient { Fails = true }));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var job = await StartAndWaitAsync();

        job["state"]!.GetValue<string>().Should().Be("failed");
        job["errorCode"]!.GetValue<string>().Should().Be("ai_provider_failed");
        job["fileId"].Should().BeNull();
        job.ToJsonString().Should().NotContain("provider secret text");
        Directory.Exists(Path.Combine(_root, "trip", "AI")).Should().BeFalse();
    }

    [Fact]
    public async Task A_download_that_breaks_midway_leaves_no_file_and_no_staging_part()
    {
        await StartAsync(OwnKeyVideoConfig(null), new StubOperations(new StubVideoClient { BrokenDownload = true }));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var job = await StartAndWaitAsync();

        job["state"]!.GetValue<string>().Should().Be("failed");
        Directory.Exists(Path.Combine(_root, "trip", "AI")).Should().BeFalse();
        var staging = Path.Combine(_root, LocalStore.StateDirectoryName, "ai-work");
        (Directory.Exists(staging) ? Directory.GetFiles(staging) : []).Should().BeEmpty();
    }

    [Fact]
    public async Task A_content_blocked_cloud_refusal_keeps_its_code_and_hosted_text()
    {
        var broker = await CloudRefusingAsync(400, """{"code":"CONTENT_BLOCKED","message":"This prompt may violate the content policy."}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "CONTENT_BLOCKED", "This prompt may violate the content policy.");
    }

    [Fact]
    public async Task A_too_many_jobs_cloud_refusal_keeps_its_code()
    {
        var broker = await CloudRefusingAsync(429, """{"code":"CLOUD_TOO_MANY_JOBS","message":"Too many cloud jobs are running for this workspace. Wait for one to finish or cancel it."}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "CLOUD_TOO_MANY_JOBS");
    }

    [Fact]
    public async Task A_device_owner_without_access_is_not_reported_as_a_plan_refusal()
    {
        var broker = await CloudRefusingAsync(403, """{"error":"device_owner_lacks_access","message":"The person who connected this computer can no longer change projects in this workspace."}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        var body = JsonNode.Parse(await start.Content.ReadAsStringAsync())!;
        body["code"]!.GetValue<string>().Should().NotBe("PLAN_NOT_ENTITLED");
    }

    [Theory]
    [InlineData(400, "CLOUD_RESOLUTION_UNKNOWN", "This resolution is not offered for that clip.")]
    [InlineData(400, "CLOUD_VOICE_NOT_ALLOWED", "That voice is not allowed on your plan.")]
    [InlineData(503, "CLOUD_CREDITS_UNAVAILABLE", "Credits cannot be checked right now. Try again in a moment.")]
    public async Task A_hosted_refusal_with_its_own_code_keeps_that_code_and_sentence(int status, string code, string message)
    {
        var broker = await CloudRefusingAsync(status, $$"""{"code":"{{code}}","message":"{{message}}"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, code, message);
    }

    [Theory]
    [InlineData("ai_cloud_response_too_large", "ReelBolt sent back more data than this computer accepts.")]
    [InlineData("ai_cloud_unreachable", "Couldn't reach ReelBolt. Check your internet connection and try again.")]
    public async Task A_broker_problem_keeps_its_code_and_sentence(string code, string message)
    {
        var broker = await CloudRefusingAsync(502, $$"""{"code":"{{code}}","message":"{{message}}"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, code, message);
    }

    [Fact]
    public async Task A_broker_response_too_large_without_text_still_gets_a_plain_sentence()
    {
        var broker = await CloudRefusingAsync(502, """{"code":"ai_cloud_response_too_large"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "ai_cloud_response_too_large", "ReelBolt sent back more data than this computer accepts.");
    }

    [Fact]
    public async Task An_unsupported_resolution_for_the_cloud_is_named_at_estimate_and_at_start_before_the_accepted_estimate()
    {
        var broker = await CloudRefusingAsync(400, """{"code":"CONTENT_BLOCKED"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        const string Params = """{"params":{"prompt":"a fox","durationSec":5,"resolution":"999p","aspectRatio":"16:9"}""";

        var estimate = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", Params + "}"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Params + ""","acceptEstimate":true}"""));

        foreach (var response in new[] { estimate, start })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("ai_resolution_unsupported");
        }

        broker.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hosted_job_not_found_keeps_its_code_and_sentence()
    {
        var broker = await CloudRefusingAsync(404, """{"code":"CLOUD_JOB_NOT_FOUND","message":"No such cloud job."}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "CLOUD_JOB_NOT_FOUND", "No such cloud job.");
    }

    [Theory]
    [InlineData("poll")]
    [InlineData("result")]
    public async Task A_hosted_job_not_found_on_poll_or_result_keeps_its_code_and_sentence_on_the_job(string failingStep)
    {
        var notFound = (404, "application/json", Encoding.UTF8.GetBytes("""{"code":"CLOUD_JOB_NOT_FOUND","message":"No such cloud job."}"""));
        var broker = await StubHttp.StartAsync(request => request.Path.EndsWith("/estimate")
            ? (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":10,"balanceCredits":100,"affordable":true}"""))
            : request.Path.EndsWith("/start")
            ? (200, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"cloudjob1"}"""))
            : request.Path.EndsWith("/result")
            ? notFound
            : failingStep == "poll"
            ? notFound
            : (200, "application/json", Encoding.UTF8.GetBytes("""{"state":"succeeded"}""")));
        _stubs.Add(broker);
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("failed");
        job["errorCode"]!.GetValue<string>().Should().Be("CLOUD_JOB_NOT_FOUND");
        job["message"]!.GetValue<string>().Should().Be("No such cloud job.");
    }

    [Fact]
    public async Task A_device_the_cloud_no_longer_accepts_is_sent_to_the_this_computer_page()
    {
        var broker = await CloudRefusingAsync(401, """{"code":"ai_device_not_accepted"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "ai_device_not_accepted");
        (await start.Content.ReadAsStringAsync()).Should().Contain("Settings > This computer");
    }

    [Fact]
    public async Task A_cloud_job_interrupted_on_the_hosted_side_keeps_its_code_and_sentence()
    {
        var broker = await StubHttp.StartAsync(request => request.Path.EndsWith("/estimate")
            ? (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":10,"balanceCredits":100,"affordable":true}"""))
            : request.Path.EndsWith("/start")
            ? (200, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"cloudjob1"}"""))
            : (200, "application/json", Encoding.UTF8.GetBytes("""{"state":"failed","errorCode":"CLOUD_JOB_INTERRUPTED","message":"The job was interrupted. Your credits were returned."}""")));
        _stubs.Add(broker);
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("failed");
        job["errorCode"]!.GetValue<string>().Should().Be("CLOUD_JOB_INTERRUPTED");
        job["message"]!.GetValue<string>().Should().Be("The job was interrupted. Your credits were returned.");
    }

    [Fact]
    public async Task A_plan_refusal_at_start_passes_through_with_the_hosted_text()
    {
        var broker = await CloudRefusingAsync(403, """{"code":"PLAN_NOT_ENTITLED","message":"Your plan does not include video generation.","feature":"videoGeneration"}""");
        await StartAsync(CloudVideo(broker));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", VideoStart));

        await ExpectRefusal(start, "PLAN_NOT_ENTITLED", "Your plan does not include video generation.");
    }

    [Fact]
    public void The_runner_document_shape_parses_with_empty_models_and_null_sections()
    {
        var json = $$"""{"transcription":{"endpoint":"https://api.openai.example/v1","model":"","apiKey":"{{FakeKey}}"},"voice":{"mode":"key","provider":{"kind":"openai-compatible","endpoint":"https://tts.example/v1","model":"","apiKey":"{{FakeKey}}"},"capUsd":null},"video":{"mode":"off","provider":null,"capUsd":null},"cloud":null}""";

        var config = AiConfig.Parse(json);

        config.Transcription.Should().NotBeNull();
        config.Voice.Mode.Should().Be("key");
        config.Voice.Provider!.Model.Should().BeNull();
        config.Voice.CapUsd.Should().BeNull();
        config.Video.Mode.Should().Be("off");
        config.Cloud.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"http://api.fish.example/","apiKey":"KEY"}}}""")]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://u:KEY@api.fish.example/","apiKey":"KEY"}}}""")]
    [InlineData("""{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://a.example/","model":"KEY\u0001","apiKey":"KEY"}}}""")]
    [InlineData("""{"voice":{"mode":"key","capUsd":"KEY","provider":{"kind":"fish-audio","endpoint":"https://a.example/","apiKey":"KEY"}}}""")]
    [InlineData("""{"cloud":{"brokerUrl":"http://127.0.0.1:1/?KEY","brokerToken":"KEY"}}""")]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"nope","endpoint":"https://a.example/","apiKey":"KEY"}}} KEY""")]
    public void A_refused_configuration_never_repeats_the_key(string template)
    {
        var json = template.Replace("KEY", FakeKey);

        var refused = Assert.Throws<AiConfigException>(() => AiConfig.Parse(json));

        refused.Code.Should().StartWith("ai_");
        refused.Message.Should().NotContain(FakeKey);
        refused.ToString().Should().NotContain(FakeKey);
    }

    [Fact]
    public async Task The_stdin_reader_accepts_a_configuration_line_longer_than_the_old_key_limit_and_leaves_the_rest()
    {
        var line = "{\"pad\":\"" + new string('x', 10000) + "\"}";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(line + "\nremaining"));

        var read = await TranscriptionKeyInput.ReadFirstLineAsync(input, TimeSpan.FromSeconds(5), CancellationToken.None, AiConfig.MaxChars);
        var rest = new StreamReader(input).ReadToEnd();

        read.Should().Be(line);
        rest.Should().Be("remaining");
    }

    [Fact]
    public async Task The_stdin_reader_refuses_a_line_over_the_ai_limit()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', AiConfig.MaxChars + 1) + "\n"));

        var read = await TranscriptionKeyInput.ReadFirstLineAsync(input, TimeSpan.FromSeconds(5), CancellationToken.None, AiConfig.MaxChars);

        read.Should().BeNull();
    }

    [Fact]
    public async Task No_response_body_ever_echoes_the_key_or_the_provider_text()
    {
        var tts = await StubHttp.StartAsync(_ => (500, "text/plain", Encoding.UTF8.GetBytes("upstream says " + FakeKey)));
        _stubs.Add(tts);
        await StartAsync(AiConfig.Parse("{\"voice\":{\"mode\":\"key\",\"provider\":{\"kind\":\"openai-compatible\",\"endpoint\":\"" + tts.Url + "/v1\",\"apiKey\":\"" + FakeKey + "\"}}}"));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent"))).EnsureSuccessStatusCode();

        var bodies = new List<string>
        {
            await _cookie.GetStringAsync("/api/v1/local/capabilities"),
            await _cookie.GetStringAsync($"{Ai}/voice"),
            await (await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/estimate", """{"params":{"text":"hi"}}"""))).Content.ReadAsStringAsync(),
        };
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", """{"params":{"text":"hi"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0}}"""));
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());
        bodies.Add(job.ToJsonString());

        job["state"]!.GetValue<string>().Should().Be("failed");
        bodies.Should().OnlyContain(b => !b.Contains(FakeKey) && !b.Contains("upstream says"));
    }

    private static AiConfig OwnKeyVideoConfig(decimal? cap) =>
        AiConfig.Parse("{\"video\":{\"mode\":\"key\",\"capUsd\":" + (cap?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")
            + ",\"provider\":{\"kind\":\"minimax\",\"endpoint\":\"https://api.example.test/\",\"model\":\"MiniMax-H3-Max\",\"apiKey\":\"" + FakeKey + "\"}}}");

    private static AiConfig CloudVideo(StubHttp broker) =>
        AiConfig.Parse($$$"""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}""");

    private async Task<StubHttp> CloudRefusingAsync(int status, string refusal)
    {
        var broker = await StubHttp.StartAsync(request => request.Path.EndsWith("/estimate")
            ? (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":10,"balanceCredits":100,"affordable":true}"""))
            : (status, "application/json", Encoding.UTF8.GetBytes(refusal)));
        _stubs.Add(broker);
        return broker;
    }

    private async Task<JsonObject> StartAndWaitAsync()
    {
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", OwnKeyVideoStart));
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        return await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());
    }

    private async Task<JsonObject> WaitAsync(string jobId)
    {
        for (var i = 0; i < 400; i++)
        {
            var job = Json(await _cookie.GetAsync($"{Ai}/jobs/{jobId}"));
            if (job["state"]!.GetValue<string>() is "succeeded" or "failed" or "cancelled")
            {
                return job;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The job did not finish.");
    }

    private static JsonObject Json(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
    }

    private static async Task ExpectRefusal(HttpResponseMessage response, string code, string? message = null)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        var body = JsonNode.Parse(text)!;
        body["code"]!.GetValue<string>().Should().Be(code);
        if (message is not null)
        {
            body["message"]!.GetValue<string>().Should().Be(message);
        }
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body = "{}")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", _server!.Handshake.Url);
        return request;
    }

    private async Task StartAsync(AiConfig config, IAiOperations? operations = null)
    {
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new Probe(), CancellationToken.None, TextWriter.Null, null, new WatchOptions(new FastClock(), TimeSpan.Zero), Path.Combine(_base, "export"),
            ai: config, aiOperations: operations, aiPollInterval: TimeSpan.FromMilliseconds(5));
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _project = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
    }

    private async Task StopAsync()
    {
        await _server!.DisposeAsync();
        _server = null;
        SqliteConnection.ClearAllPools();
    }

    private sealed class StubOperations(StubVideoClient video) : IAiOperations
    {
        private readonly OwnKeyVideoOperation _operation = new(
            AiProviderSettings.Create("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", FakeKey), new StubVideoFactory(video));

        public IAiOperation? For(string capability) => capability == AiCapabilityIds.Video ? _operation : null;
    }

    private sealed class StubVideoFactory(StubVideoClient client) : IVideoGenerationClientFactory
    {
        public IVideoGenerationClient Get(ResolvedVideoGenerationProvider provider) => client;
    }

    private sealed class StubVideoClient : IVideoGenerationClient
    {
        private int _submitted;

        public bool Fails { get; init; }

        public bool BrokenDownload { get; init; }

        public int Submitted => Volatile.Read(ref _submitted);

        public Task<ExternalJobHandle> SubmitAsync(VideoGenerationRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _submitted);
            return Task.FromResult(new ExternalJobHandle("remote-1"));
        }

        public Task<ExternalJobStatus> PollAsync(ExternalJobHandle handle, CancellationToken ct) =>
            Task.FromResult(Fails
                ? new ExternalJobStatus(ExternalJobState.Failed, null, "provider secret text")
                : new ExternalJobStatus(ExternalJobState.Succeeded, "https://cdn.example.test/clip.mp4", null));

        public Task<VideoGenerationProbeResult> ProbeAsync(CancellationToken ct) => Task.FromResult(new VideoGenerationProbeResult(true, false, null));

        public Task<Stream> DownloadAsync(string downloadUrl, CancellationToken ct) =>
            Task.FromResult<Stream>(BrokenDownload ? new BreakingStream() : new MemoryStream(Encoding.ASCII.GetBytes("clipbytes")));

        public VideoGenerationCapabilities Describe(string model) =>
            new(new Dictionary<string, decimal> { ["768P"] = 0.01m }, 5, 15, ["16:9", "1:1"]);
    }

    private sealed class BreakingStream : MemoryStream
    {
        private int _reads;

        public BreakingStream()
            : base(new byte[200000])
        {
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ++_reads > 1 ? throw new IOException("connection reset") : base.ReadAsync(buffer, cancellationToken);
    }

    private sealed class Probe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(
                true, null, "{\"hasAudio\":true,\"durationSec\":10,\"fpsNum\":25,\"fpsDen\":1,\"width\":160,\"height\":120}", true, true));
    }

    private sealed class FastClock : IClock
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
            await Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
    }

    private sealed record Seen(string Path, string Authorization, string Body);

    private sealed class StubHttp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<Seen> _requests = new();

        private StubHttp(WebApplication app, string url)
        {
            _app = app;
            Url = url;
        }

        public string Url { get; }

        public IReadOnlyCollection<Seen> Requests => _requests;

        public static async Task<StubHttp> StartAsync(Func<Seen, (int Status, string ContentType, byte[] Body)> respond)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var holder = new StubHttp[1];
            app.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var seen = new Seen(context.Request.Path.Value!, context.Request.Headers.Authorization.ToString(), await reader.ReadToEndAsync());
                holder[0]._requests.Enqueue(seen);
                var (status, contentType, body) = respond(seen);
                context.Response.StatusCode = status;
                context.Response.ContentType = contentType;
                await context.Response.Body.WriteAsync(body);
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            holder[0] = new StubHttp(app, $"http://127.0.0.1:{new Uri(address).Port}");
            return holder[0];
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
