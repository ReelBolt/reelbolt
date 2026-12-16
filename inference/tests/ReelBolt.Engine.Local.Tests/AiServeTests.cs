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

public sealed class AiServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string FakeKey = "fake-key-not-real";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ai-serve-" + Guid.NewGuid().ToString("N"));
    private readonly List<FakeHttp> _fakes = [];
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

        foreach (var fake in _fakes)
        {
            await fake.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public void The_configuration_document_names_every_capability_and_refuses_unusable_endpoints()
    {
        var config = AiConfig.Parse("""
            {"transcription":null,"voice":{"mode":"key","capUsd":0.5,"provider":{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":"s2-pro","apiKey":"fake-key-not-real"}},
             "video":{"mode":"cloud","provider":null,"capUsd":null},"cloud":{"brokerUrl":"http://127.0.0.1:5000","brokerToken":"t"}}
            """);

        config.Voice.Provider!.ProviderHost.Should().Be("api.fish.example");
        config.Voice.CapUsd.Should().Be(0.5m);
        config.Video.Mode.Should().Be("cloud");
        config.Cloud!.ToString().Should().NotContain("t").And.Be("127.0.0.1:5000");
        config.Voice.Provider.ToString().Should().NotContain(FakeKey);

        Code("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"http://api.fish.example/","apiKey":"k"}}}""").Should().Be("ai_endpoint_insecure");
        Code("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://10.0.0.5/","apiKey":"k"}}}""").Should().Be("ai_endpoint_internal");
        Code("""{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://a.example/","apiKey":"k"}}}""").Should().Be("ai_model_invalid");
        Code("""{"voice":{"mode":"key","provider":{"kind":"nope","endpoint":"https://a.example/","apiKey":"k"}}}""").Should().Be("ai_provider_kind_invalid");
        Code("""{"voice":{"mode":"sometimes"}}""").Should().Be("ai_mode_invalid");
        Code("""{"voice":{"mode":"key","capUsd":-1}}""").Should().Be("ai_cap_invalid");
        Code("""{"cloud":{"brokerUrl":"https://example.test","brokerToken":"t"}}""").Should().Be("ai_cloud_invalid");
        Code("not json").Should().Be("ai_config_invalid");
    }

    [Fact]
    public async Task Without_setup_capabilities_are_unavailable_and_every_action_is_a_named_refusal()
    {
        await StartAsync(AiConfig.Empty);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!;
        var status = Json(await _cookie.GetAsync($"{Ai}/voice"));
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", """{"params":{"text":"hi"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0}}"""));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", """{"params":{}}""")));

        caps["voice"]!["available"]!.GetValue<bool>().Should().BeFalse();
        caps["voice"]!["mode"]!.GetValue<string>().Should().Be("off");
        caps["video-generation"]!["reason"]!.GetValue<string>().Should().Contain("switched off");
        status["available"]!.GetValue<bool>().Should().BeFalse();
        await ExpectRefusal(consent, "ai_not_configured");
        await ExpectRefusal(start, "ai_not_configured");
        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be("ai_not_configured");
        (await _cookie.GetAsync($"{Ai.Replace("/voice", string.Empty)}/music")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Own_key_voice_estimates_asks_consent_then_stores_the_audio_as_a_project_file()
    {
        var tts = await FakeHttp.StartAsync(_ => (200, "audio/wav", Encoding.ASCII.GetBytes("RIFFfakewav")));
        _fakes.Add(tts);
        await StartAsync(AiConfig.Parse(Config("voice", "openai-compatible", tts.Url + "/v1", null, 0.5m)));
        var body = """{"params":{"text":"Hello there"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0}}""";

        var before = Json(await _cookie.GetAsync($"{Ai}/voice"));
        var refused = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", body));
        var consented = Json(await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent")));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/estimate", """{"params":{"text":"Hello there"}}""")));
        var notAccepted = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", """{"params":{"text":"Hello there"}}"""));
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", body));

        Keys(before).Should().BeEquivalentTo(Keys(Fixture("ai-status.json")));
        Keys(estimate).Should().BeEquivalentTo(Keys(Fixture("ai-estimate.json")));
        Keys(estimate["estimate"]!).Should().BeEquivalentTo(Keys(Fixture("ai-estimate.json")["estimate"]!));
        Keys(JsonNode.Parse(await refused.Content.ReadAsStringAsync())!).Should().BeEquivalentTo(Keys(Fixture("ai-refusal.json")));
        before["mode"]!.GetValue<string>().Should().Be("key");
        before["providerHost"]!.GetValue<string>().Should().Be(tts.Authority);
        before["consent"]!.GetValue<bool>().Should().BeFalse();
        before["capUsd"]!.GetValue<decimal>().Should().Be(0.5m);
        await ExpectRefusal(refused, "ai_consent_required");
        consented["consent"]!.GetValue<bool>().Should().BeTrue();
        estimate["affordable"]!.GetValue<bool>().Should().BeTrue();
        estimate["estimate"]!["kind"]!.GetValue<string>().Should().Be("provider-usd");
        estimate["estimate"]!["high"]!.GetValue<decimal>().Should().Be(0m);
        await ExpectRefusal(notAccepted, "ai_estimate_not_accepted");
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());
        job["state"]!.GetValue<string>().Should().Be("succeeded");
        Keys(job).Should().BeEquivalentTo(Keys(Fixture("ai-job.json")));
        var fileId = job["fileId"]!.GetValue<string>();
        JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/media"))!.AsArray().Any(i => i!["mediaRef"]!.GetValue<string>().Contains(fileId)).Should().BeTrue();
        tts.Requests.Single().Authorization.Should().Be("Bearer " + FakeKey);
        (await _cookie.SendAsync(Write(HttpMethod.Delete, $"{Ai}/voice/consent"))).EnsureSuccessStatusCode();
        Json(await _cookie.GetAsync($"{Ai}/voice"))["consent"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Own_key_consent_is_bound_to_the_provider_host()
    {
        var first = await FakeHttp.StartAsync(_ => (200, "audio/wav", [1]));
        var second = await FakeHttp.StartAsync(_ => (200, "audio/wav", [1]));
        _fakes.AddRange([first, second]);
        await StartAsync(AiConfig.Parse(Config("voice", "openai-compatible", first.Url + "/v1", null, null)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent"))).EnsureSuccessStatusCode();
        await StopAsync();

        await StartAsync(AiConfig.Parse(Config("voice", "openai-compatible", second.Url + "/v1", null, null)));

        var status = Json(await _cookie.GetAsync($"{Ai}/voice"));
        status["consent"]!.GetValue<bool>().Should().BeFalse();
        status["consentedTo"]!.GetValue<string>().Should().Be(first.Authority);
    }

    [Fact]
    public async Task A_cap_below_the_estimate_refuses_with_the_named_cap_code()
    {
        var video = new FakeVideoClient(0.80m);
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", 0.25m)), new FakeOperations(video));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var request = """{"params":{"prompt":"a fox","durationSec":10,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0.80}}""";

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", request)));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", request));

        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be("ai_spend_cap_exceeded");
        estimate["message"]!.GetValue<string>().Should().Be("This would cost about $0.80, which is over your limit of $0.25 per action. Change the limit in the ReelBolt app: Settings > Voice and video.");
        await ExpectRefusal(start, "ai_spend_cap_exceeded");
        video.Submitted.Should().Be(0);
    }

    [Fact]
    public async Task Own_key_video_polls_the_provider_and_registers_the_clip()
    {
        var video = new FakeVideoClient(0.80m);
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(video));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var request = """{"params":{"prompt":"a fox","durationSec":10,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0.80}}""";

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", request));
        var invalid = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", """{"params":{"prompt":"x","durationSec":10,"resolution":"768P","aspectRatio":"banana"}}"""));

        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());
        job["state"]!.GetValue<string>().Should().Be("succeeded");
        video.Polls.Should().BeGreaterThan(1);
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-clip-*.mp4").Should().ContainSingle();
    }

    [Fact]
    public async Task A_cancelled_job_ends_cancelled_and_adds_no_file()
    {
        var video = new FakeVideoClient(0.10m) { NeverFinishes = true };
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(video));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"480P","aspectRatio":"1:1"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0.10}}"""));
        var id = JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>();

        var cancelled = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/jobs/{id}/cancel")));

        cancelled["state"]!.GetValue<string>().Should().Be("cancelled");
        Directory.Exists(Path.Combine(_root, "trip", "AI")).Should().BeFalse();
    }

    [Fact]
    public async Task Cloud_mode_goes_through_the_broker_with_its_token_and_passes_cloud_refusals_through()
    {
        var jobPolls = 0;
        var broker = await FakeHttp.StartAsync(request =>
        {
            if (request.Path.EndsWith("/video/estimate"))
            {
                return (200, "application/json", Encoding.UTF8.GetBytes("""{"credits":40,"creditsLow":30,"creditsHigh":40,"balanceCredits":100,"affordable":true}"""));
            }

            if (request.Path.EndsWith("/video/start"))
            {
                return request.Body.Contains("\"acceptCredits\":40")
                    ? (202, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"job-1"}"""))
                    : (409, "application/json", Encoding.UTF8.GetBytes("""{"code":"ESTIMATE_NOT_ACCEPTED","message":"Accept the estimate."}"""));
            }

            if (request.Path.EndsWith("/jobs/job-1"))
            {
                return (200, "application/json", Encoding.UTF8.GetBytes(Interlocked.Increment(ref jobPolls) < 2 ? """{"state":"running"}""" : """{"state":"succeeded"}"""));
            }

            return request.Path.EndsWith("/jobs/job-1/result") ? (200, "video/mp4", Encoding.ASCII.GetBytes("mp4bytes")) : (404, "text/plain", []);
        });
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"video":{"mode":"cloud","provider":null,"capUsd":null},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"broker-token"}}"""));

        var status = Json(await _cookie.GetAsync($"{Ai}/video"));
        var early = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", Video("a fox")));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", Video("a fox"))));
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox")));

        status["mode"]!.GetValue<string>().Should().Be("cloud");
        status["cloud"]!.GetValue<bool>().Should().BeTrue();
        Json(early)["code"]!.GetValue<string>().Should().Be("ai_consent_required");
        estimate["estimate"]!["kind"]!.GetValue<string>().Should().Be("credits");
        estimate["estimate"]!["low"]!.GetValue<decimal>().Should().Be(30m);
        estimate["estimate"]!["balanceCredits"]!.GetValue<decimal>().Should().Be(100m);
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var job = await WaitAsync(JsonNode.Parse(await started.Content.ReadAsStringAsync())!["jobId"]!.GetValue<string>());
        job["state"]!.GetValue<string>().Should().Be("succeeded");
        broker.Requests.Should().OnlyContain(r => r.Authorization == "Bearer broker-token" && r.Path.StartsWith("/api/v1/device/cloud/"));
        File.ReadAllText(Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "*.mp4").Single()).Should().Be("mp4bytes");
    }

    [Fact]
    public async Task Cloud_start_forwards_the_accepted_amount_and_refuses_a_price_above_it()
    {
        var high = 30;
        var startBodies = new List<string>();
        var broker = await FakeHttp.StartAsync(request =>
        {
            if (request.Path.EndsWith("/video/estimate"))
            {
                return (200, "application/json", Encoding.UTF8.GetBytes($$"""{"credits":{{high}},"creditsLow":{{high}},"creditsHigh":{{high}},"balanceCredits":100,"affordable":true}"""));
            }

            if (request.Path.EndsWith("/video/start"))
            {
                startBodies.Add(request.Body);
                return (202, "application/json", Encoding.UTF8.GetBytes("""{"jobId":"job-1"}"""));
            }

            return (200, "application/json", Encoding.UTF8.GetBytes("""{"state":"running"}"""));
        });
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var cheaper = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox")));
        high = 55;
        var dearer = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox")));
        var otherKind = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox", "provider-usd", "100")));
        var missing = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true}"""));

        cheaper.StatusCode.Should().Be(HttpStatusCode.Accepted);
        startBodies.Should().ContainSingle().Which.Should().Contain("\"acceptCredits\":40");
        await ExpectRefusal(dearer, "ai_estimate_changed");
        await ExpectRefusal(otherKind, "ai_estimate_changed");
        await ExpectRefusal(missing, "ai_estimate_not_accepted");
        var changed = JsonNode.Parse(await dearer.Content.ReadAsStringAsync())!;
        changed["estimate"]!["kind"]!.GetValue<string>().Should().Be("credits");
        changed["estimate"]!["high"]!.GetValue<decimal>().Should().Be(55m);
        changed["message"]!.GetValue<string>().Should().Contain("55").And.Contain("40");
    }

    [Fact]
    public async Task Own_key_start_refuses_a_price_above_the_accepted_one_and_sends_nothing()
    {
        var video = new FakeVideoClient(0.80m);
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(video));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var refused = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox", "provider-usd", "0.30")));

        await ExpectRefusal(refused, "ai_estimate_changed");
        video.Submitted.Should().Be(0);
    }

    [Theory]
    [InlineData("0.25", "ai_spend_cap_exceeded")]
    [InlineData("null", "ai_estimate_changed")]
    public async Task An_unknown_fresh_price_is_refused_whatever_high_the_caller_accepted(string cap, string code)
    {
        var video = new FakeVideoClient(0.80m) { NoPrices = true };
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", cap == "null" ? null : 0.25m)), new FakeOperations(video));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var refused = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox", "provider-usd", "0.01")));

        await ExpectRefusal(refused, code);
        video.Submitted.Should().Be(0);
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"voice":{"mode":"off","mode":"key"}}""")]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://a.example/","apiKey":"k","apiKey":"j"}}}""")]
    public void A_duplicate_key_degrades_every_ai_part_with_the_config_invalid_reason_and_never_throws(string json)
    {
        var config = AiConfig.ParseLenient(json);

        config.Voice.InvalidReason.Should().NotBeNullOrWhiteSpace();
        config.Video.InvalidReason.Should().NotBeNullOrWhiteSpace();
        config.DegradedSummary().Should().NotBeNullOrWhiteSpace();
        Assert.Throws<AiConfigException>(() => AiConfig.Parse(json)).Code.Should().Be("ai_config_invalid");
    }

    [Fact]
    public async Task The_video_status_lists_the_accepted_labels_and_a_voice_status_does_not()
    {
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(new FakeVideoClient(0.80m)));

        var video = Json(await _cookie.GetAsync($"{Ai}/video"));

        video["resolutions"]!.AsArray().Select(label => label!.GetValue<string>()).Should().Equal("768p", "480p");
        video["aspectRatios"]!.AsArray().Select(label => label!.GetValue<string>()).Should().Equal("16:9", "1:1");
        video["consent"]!.GetValue<bool>().Should().BeFalse();
        Keys(video).Should().BeEquivalentTo(Keys(Fixture("ai-status-video.json")));
    }

    [Fact]
    public async Task An_unavailable_video_status_has_null_label_lists()
    {
        await StartAsync(AiConfig.Empty);

        var video = Json(await _cookie.GetAsync($"{Ai}/video"));

        video["available"]!.GetValue<bool>().Should().BeFalse();
        video["resolutions"].Should().BeNull();
        video["aspectRatios"].Should().BeNull();
    }

    [Fact]
    public async Task A_label_the_model_does_not_offer_answers_a_named_400_and_a_different_casing_is_accepted()
    {
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(new FakeVideoClient(0.80m)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var refused = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"1080p","aspectRatio":"16:9"}}"""));
        var accepted = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768p","aspectRatio":"16:9"}}"""));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
        body["code"]!.GetValue<string>().Should().Be("ai_resolution_unsupported");
        body["message"]!.GetValue<string>().Should().Be("1080p is not offered; this model offers 768p, 480p.");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_resolution_label_longer_than_sixteen_characters_is_refused_before_it_can_be_echoed()
    {
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(new FakeVideoClient(0.80m)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();
        var label = new string('9', 17);

        var long17 = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", $$$"""{"params":{"prompt":"a fox","durationSec":5,"resolution":"{{{label}}}","aspectRatio":"16:9"}}"""));
        var exactly16 = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", $$$"""{"params":{"prompt":"a fox","durationSec":5,"resolution":"{{{label[..16]}}}","aspectRatio":"16:9"}}"""));

        long17.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await long17.Content.ReadAsStringAsync()).Should().NotContain(label);
        exactly16.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await exactly16.Content.ReadAsStringAsync()).Should().Contain(label[..16] + " is not offered");
    }

    [Fact]
    public async Task An_unsupported_resolution_at_start_is_named_before_the_missing_accepted_estimate()
    {
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(new FakeVideoClient(0.80m)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"999p","aspectRatio":"16:9"},"acceptEstimate":true}"""));

        start.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await start.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("ai_resolution_unsupported");
    }

    [Fact]
    public async Task A_key_mode_capability_the_runner_marked_key_missing_is_unavailable_and_names_the_page()
    {
        var config = AiConfig.ParseLenient("""{"voice":{"mode":"key","provider":null,"capUsd":null,"reason":"ai_key_missing"}}""");
        await StartAsync(config);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!["voice"]!;
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent"));

        caps["available"]!.GetValue<bool>().Should().BeFalse();
        caps["mode"]!.GetValue<string>().Should().Be("key");
        caps["reason"]!.GetValue<string>().Should().Contain("Settings > Voice and video");
        await ExpectRefusal(consent, "ai_not_configured");
        config.DegradedSummary().Should().Contain("voice: ai_key_missing");
    }

    [Fact]
    public async Task Without_consent_the_status_says_so_and_the_estimate_keeps_its_consent_refusal()
    {
        await StartAsync(AiConfig.Parse(Config("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", null)), new FakeOperations(new FakeVideoClient(0.80m)));

        var status = Json(await _cookie.GetAsync($"{Ai}/video"));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", """{"params":{"prompt":"a fox","durationSec":5,"resolution":"768P","aspectRatio":"16:9"}}""")));

        status["available"]!.GetValue<bool>().Should().BeTrue();
        status["consent"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be("ai_consent_required");
        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public void Reserving_a_slot_is_atomic_and_a_released_slot_can_be_taken_again()
    {
        var jobs = new AiJobs(null!, null!);

        var taken = Enumerable.Range(0, 8).Select(_ => jobs.TryReserve(AiCapabilityIds.Video)).Count(reserved => reserved);
        jobs.Release(AiCapabilityIds.Video);

        taken.Should().Be(AiJobs.MaxActivePerCapability);
        jobs.TryReserve(AiCapabilityIds.Video).Should().BeTrue();
        jobs.TryReserve(AiCapabilityIds.Video).Should().BeFalse();
        jobs.TryReserve(AiCapabilityIds.Voice).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"","model":"m","apiKey":"k"}}}""")]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":"m","apiKey":""}}}""")]
    [InlineData("""{"voice":{"mode":"key","capUsd":5000,"provider":{"kind":"fish-audio","endpoint":"https://api.fish.example/","model":"m","apiKey":"k"}}}""")]
    [InlineData("""{"voice":{"mode":"key","provider":{"kind":"banana","endpoint":"https://api.fish.example/","model":"m","apiKey":"k"}}}""")]
    public async Task A_bad_capability_setup_leaves_that_capability_unavailable_with_a_named_reason_and_the_editor_serving(string json)
    {
        await StartAsync(AiConfig.ParseLenient(json));

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!;
        var status = Json(await _cookie.GetAsync($"{Ai}/voice"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/voice/start", """{"params":{"text":"hi"}}"""));

        caps["voice"]!["available"]!.GetValue<bool>().Should().BeFalse();
        caps["voice"]!["reason"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        status["available"]!.GetValue<bool>().Should().BeFalse();
        status["reason"]!.GetValue<string>().Should().Be(caps["voice"]!["reason"]!.GetValue<string>());
        await ExpectRefusal(start, "ai_config_invalid");
        caps["video-generation"]!["available"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task A_bad_video_model_or_transcription_section_degrades_only_that_part()
    {
        var config = AiConfig.ParseLenient("""
            {"transcription":{"endpoint":"","model":null,"apiKey":""},
             "video":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://api.example.test/","model":null,"apiKey":"k"}},
             "voice":{"mode":"cloud"}}
            """);
        await StartAsync(config);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!;

        caps["transcription"]!["available"]!.GetValue<bool>().Should().BeFalse();
        caps["transcription"]!["reason"]!.GetValue<string>().Should().Contain("transcription");
        caps["video-generation"]!["reason"]!.GetValue<string>().Should().Contain("model");
        config.Voice.Mode.Should().Be("cloud");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public async Task An_unreadable_document_turns_every_ai_part_off_with_a_reason_and_still_serves(string json)
    {
        await StartAsync(AiConfig.ParseLenient(json));

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!;

        caps["voice"]!["reason"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        caps["transcription"]!["available"]!.GetValue<bool>().Should().BeFalse();
        (await _cookie.GetAsync("/api/v1/local/capabilities")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("voice", "voice", "key", """{"voice":{"mode":"key","provider":{"kind":"nope","endpoint":"https://a.example/","apiKey":"k"}}}""")]
    [InlineData("video", "video-generation", "cloud", """{"video":{"mode":"cloud"},"cloud":{"brokerUrl":"http://example.com/","brokerToken":"t"}}""")]
    public async Task An_invalid_setup_reports_the_chosen_mode_as_unavailable_with_the_config_invalid_refusal(string capability, string feature, string mode, string json)
    {
        await StartAsync(AiConfig.ParseLenient(json));

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]![feature]!;
        var status = Json(await _cookie.GetAsync($"{Ai}/{capability}"));
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/{capability}/consent"));

        caps["mode"]!.GetValue<string>().Should().Be(mode);
        caps["available"]!.GetValue<bool>().Should().BeFalse();
        status["mode"]!.GetValue<string>().Should().Be(mode);
        status["available"]!.GetValue<bool>().Should().BeFalse();
        await ExpectRefusal(consent, "ai_config_invalid");
    }

    [Fact]
    public async Task A_capability_the_runner_marked_settings_invalid_is_off_with_the_config_invalid_refusal()
    {
        var config = AiConfig.ParseLenient("""{"voice":{"mode":"off","provider":null,"capUsd":null,"reason":"ai_settings_invalid"}}""");
        await StartAsync(config);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!["voice"]!;
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/voice/consent"));

        caps["available"]!.GetValue<bool>().Should().BeFalse();
        caps["reason"]!.GetValue<string>().Should().Contain("Settings > Voice and video").And.NotContain("switched off");
        await ExpectRefusal(consent, "ai_config_invalid");
    }

    [Theory]
    [InlineData("video-generation", """{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"","model":"m","apiKey":""},"keyUnavailable":true}}""", "endpoint missing")]
    [InlineData("video-generation", """{"video":{"mode":"key","provider":{"kind":"minimax","endpoint":"https://a.example/","model":"","apiKey":""},"keyUnavailable":true}}""", "model missing")]
    [InlineData("transcription", """{"transcription":{"endpoint":"","model":"whisper-1","keyUnavailable":true}}""", "endpoint missing")]
    public async Task A_missing_endpoint_or_model_is_named_instead_of_blaming_the_credential_store(string feature, string json, string expected)
    {
        await StartAsync(AiConfig.ParseLenient(json));

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]![feature]!;

        caps["available"]!.GetValue<bool>().Should().BeFalse();
        caps["reason"]!.GetValue<string>().Should().Contain(expected).And.NotContain("credential store");
    }

    [Fact]
    public async Task A_transcription_section_marked_key_unavailable_gives_the_credential_store_reason()
    {
        var config = AiConfig.ParseLenient("""{"transcription":{"endpoint":"https://api.example.test/v1","model":"whisper-1","keyUnavailable":true}}""");
        await StartAsync(config);

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!;

        config.TranscriptionKeyUnavailable.Should().BeTrue();
        caps["transcription"]!["available"]!.GetValue<bool>().Should().BeFalse();
        caps["transcription"]!["reason"]!.GetValue<string>().Should().Be(TranscriptionAccess.KeyUnavailableMessage);
    }

    [Fact]
    public async Task The_estimate_refusal_for_a_missing_cloud_sign_in_has_the_published_shape()
    {
        await StartAsync(AiConfig.Parse("""{"video":{"mode":"cloud"}}"""));

        var refused = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", Video("a fox"))));

        Keys(refused).Should().BeEquivalentTo(Keys(Fixture("ai-estimate-refused.json")));
        refused["estimate"].Should().BeNull();
        refused["affordable"]!.GetValue<bool>().Should().BeFalse();
        refused["code"]!.GetValue<string>().Should().Be("ai_not_signed_in");
    }

    [Fact]
    public async Task Cloud_refusals_and_a_missing_sign_in_keep_their_names()
    {
        var broker = await FakeHttp.StartAsync(request => request.Path.EndsWith("/estimate")
            ? (402, "application/json", Encoding.UTF8.GetBytes("""{"code":"INSUFFICIENT_CREDITS","message":"You need 20 more credits.","missing":20}"""))
            : (404, "text/plain", []));
        _fakes.Add(broker);
        await StartAsync(AiConfig.Parse($$$"""{"video":{"mode":"cloud"},"voice":{"mode":"cloud"},"cloud":{"brokerUrl":"{{{broker.Url}}}","brokerToken":"t"}}"""));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"))).EnsureSuccessStatusCode();

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/estimate", Video("a fox"))));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/video/start", Video("a fox")));
        await StopAsync();
        await StartAsync(AiConfig.Parse("""{"video":{"mode":"cloud"}}"""));
        var signedOut = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/video/consent"));

        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be("INSUFFICIENT_CREDITS");
        estimate["message"]!.GetValue<string>().Should().Be("You need 20 more credits.");
        await ExpectRefusal(start, "INSUFFICIENT_CREDITS");
        await ExpectRefusal(signedOut, "ai_not_signed_in");
    }

    [Fact]
    public async Task An_unreadable_saved_key_is_named_for_that_capability()
    {
        await StartAsync(AiConfig.Parse("""{"voice":{"mode":"key","keyUnavailable":true}}"""));

        var caps = Json(await _cookie.GetAsync("/api/v1/local/capabilities"))["features"]!["voice"]!;

        caps["available"]!.GetValue<bool>().Should().BeFalse();
        caps["reason"]!.GetValue<string>().Should().Be(AiAccess.KeyUnavailableMessage);
    }

    [Fact]
    public async Task The_own_key_transport_refuses_a_name_that_resolves_to_an_internal_address_and_follows_no_redirect()
    {
        var redirect = await FakeHttp.StartAsync(_ => (307, "text/plain", []));
        _fakes.Add(redirect);
        using var internalHost = new HttpClient(OwnKeyHttp.CreateHandler("ai_endpoint_internal", (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.1.2.3") })));
        using var local = new HttpClient(OwnKeyHttp.CreateHandler("ai_endpoint_internal"));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => internalHost.GetAsync("https://provider.example.test/"));
        var answered = await local.GetAsync(redirect.Url + "/x");

        refused.Message.Should().StartWith("ai_endpoint_internal");
        answered.StatusCode.Should().Be(HttpStatusCode.TemporaryRedirect);
    }

    private static IEnumerable<string> Keys(JsonNode node) => node.AsObject().Select(p => p.Key);

    private static JsonNode Fixture(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "design", "local-editor-contract.md")))
        {
            directory = directory.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;
    }

    private static string Video(string prompt, string kind = "credits", string high = "40") =>
        $$$"""{"params":{"prompt":"{{{prompt}}}","durationSec":5,"resolution":"768P","aspectRatio":"16:9"},"acceptEstimate":true,"acceptedEstimate":{"kind":"{{{kind}}}","high":{{{high}}}}}""";

    private static string Config(string capability, string kind, string endpoint, string? model, decimal? cap)
    {
        var limit = cap is null ? "null" : cap.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var name = model is null ? "null" : "\"" + model + "\"";
        var provider = "{\"kind\":\"" + kind + "\",\"endpoint\":\"" + endpoint + "\",\"model\":" + name + ",\"apiKey\":\"" + FakeKey + "\"}";
        return "{\"" + capability + "\":{\"mode\":\"key\",\"capUsd\":" + limit + ",\"provider\":" + provider + "}}";
    }

    private static string Code(string json) => Assert.Throws<AiConfigException>(() => AiConfig.Parse(json)).Code;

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

    private static async Task ExpectRefusal(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be(code);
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

    private sealed class FakeOperations(FakeVideoClient video) : IAiOperations
    {
        public IAiOperation? For(string capability) => capability == AiCapabilityIds.Video
            ? new OwnKeyVideoOperation(
                AiProviderSettings.Create("video", "minimax", "https://api.example.test/", "MiniMax-H3-Max", FakeKey), new FakeVideoFactory(video))
            : null;
    }

    private sealed class FakeVideoFactory(FakeVideoClient client) : IVideoGenerationClientFactory
    {
        public IVideoGenerationClient Get(ResolvedVideoGenerationProvider provider) => client;
    }

    private sealed class FakeVideoClient(decimal total) : IVideoGenerationClient
    {
        private int _polls;
        private int _submitted;

        public bool NeverFinishes { get; init; }

        public bool NoPrices { get; init; }

        public int Polls => Volatile.Read(ref _polls);

        public int Submitted => Volatile.Read(ref _submitted);

        public Task<ExternalJobHandle> SubmitAsync(VideoGenerationRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _submitted);
            return Task.FromResult(new ExternalJobHandle("remote-1"));
        }

        public Task<ExternalJobStatus> PollAsync(ExternalJobHandle handle, CancellationToken ct) =>
            Task.FromResult(NeverFinishes || Interlocked.Increment(ref _polls) < 3
                ? new ExternalJobStatus(ExternalJobState.Running, null, null)
                : new ExternalJobStatus(ExternalJobState.Succeeded, "https://cdn.example.test/clip.mp4", null));

        public Task<VideoGenerationProbeResult> ProbeAsync(CancellationToken ct) => Task.FromResult(new VideoGenerationProbeResult(true, false, null));

        public Task<Stream> DownloadAsync(string downloadUrl, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(Encoding.ASCII.GetBytes("clipbytes")));

        public VideoGenerationCapabilities Describe(string model) =>
            new(NoPrices ? new Dictionary<string, decimal>() : new Dictionary<string, decimal> { ["768P"] = total / 10m, ["480P"] = total / 10m }, 5, 15, ["16:9", "1:1"]);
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

    private sealed class FakeHttp : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ConcurrentQueue<Seen> _requests = new();

        private FakeHttp(WebApplication app, string url)
        {
            _app = app;
            Url = url;
        }

        public string Url { get; }

        public string Authority => new Uri(Url).Authority;

        public IReadOnlyCollection<Seen> Requests => _requests;

        public static async Task<FakeHttp> StartAsync(Func<Seen, (int Status, string ContentType, byte[] Body)> respond)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var holder = new FakeHttp[1];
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
            holder[0] = new FakeHttp(app, $"http://127.0.0.1:{new Uri(address).Port}");
            return holder[0];
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
