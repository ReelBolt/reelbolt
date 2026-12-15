using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Agentic;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TranscriptionServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string NotConfigured = "Add a transcription key in the ReelBolt app: Settings > AI keys.";
    private const string ConsentRequired = "Transcribing sends this video's audio to api.example.test. Allow it for this project first.";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-transcription-serve-" + Guid.NewGuid().ToString("N"));
    private readonly TranscriptPasses _passes = new();
    private string _root = null!;
    private LocalEngineServer? _server;
    private HttpClient _cookie = null!;
    private HttpClient _bearer = null!;
    private string _project = null!;
    private string _clip = null!;
    private string _configuredEndpoint = "https://api.example.test/v1";

    private string Editor => $"/api/v1/projects/{_project}";

    private string Public => $"/api/public/v1/projects/{_project}";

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
        await StopAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Without_a_provider_everything_about_transcription_is_a_named_refusal()
    {
        await StartAsync(configured: false);

        var status = Json(await _cookie.GetAsync($"{Editor}/local/transcription"));
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));
        var estimate = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"transcript\"]}"));
        var viaPublic = await _bearer.PostAsJsonAsync($"{Public}/media/file:{_clip}/analysis", new { kinds = new[] { "transcript" } });
        var capabilities = Json(await _cookie.GetAsync("/api/v1/local/capabilities"));

        status["configured"]!.GetValue<bool>().Should().BeFalse();
        status["providerHost"].Should().BeNull();
        status["model"].Should().BeNull();
        status["consent"]!.GetValue<bool>().Should().BeFalse();
        status["consentedAt"].Should().BeNull();
        await ExpectRefusal(consent, "transcription_not_configured", NotConfigured);
        await ExpectRefusal(start, "transcription_not_configured", NotConfigured);
        var estimated = Json(estimate);
        estimated["billingEnabled"]!.GetValue<bool>().Should().BeFalse();
        estimated["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimated["unavailableReason"]!.GetValue<string>().Should().Be(NotConfigured);
        viaPublic.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var enveloped = JsonNode.Parse(await viaPublic.Content.ReadAsStringAsync())!["error"]!;
        enveloped["code"]!.GetValue<string>().Should().Be("transcription_not_configured");
        enveloped["message"]!.GetValue<string>().Should().Be(NotConfigured);
        capabilities["features"]!["transcription"]!["available"]!.GetValue<bool>().Should().BeFalse();
        capabilities["features"]!["transcription"]!["reason"]!.GetValue<string>().Should().Be(NotConfigured);
        capabilities["features"]!["ai-helpers"]!["available"]!.GetValue<bool>().Should().BeFalse();
        (await StatesAsync())["transcript"].Should().Be("not_applicable");
        _passes.TranscriptRuns.Should().Be(0);
    }

    [Fact]
    public async Task An_unreadable_saved_key_is_its_own_named_refusal_with_the_apps_sentence()
    {
        await StartAsync(configured: false, keyUnavailable: true);
        const string message = "The ReelBolt app could not read your saved key from the computer's credential store. Open Settings > AI keys and enter it again.";

        var capabilities = Json(await _cookie.GetAsync("/api/v1/local/capabilities"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));
        var viaPublic = await _bearer.PostAsJsonAsync($"{Public}/media/file:{_clip}/analysis", new { kinds = new[] { "transcript" } });
        var consent = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"transcript\"]}")));
        var status = Json(await _cookie.GetAsync($"{Editor}/local/transcription"));

        capabilities["features"]!["transcription"]!["available"]!.GetValue<bool>().Should().BeFalse();
        capabilities["features"]!["transcription"]!["reason"]!.GetValue<string>().Should().Be(message);
        JsonNode.DeepEquals(capabilities["features"]!["transcription"], FixtureJson("capabilities.transcription-key-unavailable.json")["features"]!["transcription"]).Should().BeTrue();
        await ExpectRefusal(start, "transcription_key_unavailable", message);
        await ExpectRefusal(consent, "transcription_key_unavailable", message);
        viaPublic.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(await viaPublic.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>().Should().Be("transcription_key_unavailable");
        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["unavailableReason"]!.GetValue<string>().Should().Be(message);
        status["configured"]!.GetValue<bool>().Should().BeFalse();
        status["keyUnavailable"]!.GetValue<bool>().Should().BeTrue();
        Json(await _cookie.GetAsync($"{Editor}/local/transcription")).ContainsKey("keyUnavailable").Should().BeTrue();
        _passes.TranscriptRuns.Should().Be(0);
    }

    [Fact]
    public async Task A_configured_provider_without_consent_refuses_and_never_transcribes()
    {
        await StartAsync(configured: true);
        await WaitUntilAsync(async () => (await StatesAsync())["shots"] == "ready");

        var status = Json(await _cookie.GetAsync($"{Editor}/local/transcription"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"transcript\"]}")));
        var viaPublic = await _bearer.PostAsJsonAsync($"{Public}/media/file:{_clip}/analysis", new { kinds = new[] { "transcript" } });
        var capabilities = Json(await _cookie.GetAsync("/api/v1/local/capabilities"));

        status["configured"]!.GetValue<bool>().Should().BeTrue();
        status["providerHost"]!.GetValue<string>().Should().Be("api.example.test");
        status["model"]!.GetValue<string>().Should().Be("whisper-1");
        status["consent"]!.GetValue<bool>().Should().BeFalse();
        await ExpectRefusal(start, "transcription_consent_required", ConsentRequired);
        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["unavailableReason"]!.GetValue<string>().Should().Be(ConsentRequired);
        viaPublic.StatusCode.Should().Be(HttpStatusCode.Conflict);
        JsonNode.Parse(await viaPublic.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<string>().Should().Be("transcription_consent_required");
        capabilities["features"]!["transcription"]!["available"]!.GetValue<bool>().Should().BeTrue();
        (await StatesAsync())["transcript"].Should().Be("none");
        _passes.TranscriptRuns.Should().Be(0);
    }

    [Fact]
    public async Task With_consent_the_transcript_is_made_stored_summarised_and_read_back_in_windows()
    {
        await StartAsync(configured: true);

        var allowed = Json(await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent")));
        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"transcript\"]}")));
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));

        allowed["consent"]!.GetValue<bool>().Should().BeTrue();
        allowed["consentedAt"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        estimate["billingEnabled"]!.GetValue<bool>().Should().BeFalse();
        estimate["affordable"]!.GetValue<bool>().Should().BeTrue();
        estimate["credits"].Should().BeNull();
        estimate["unavailableReason"].Should().BeNull();
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitUntilAsync(async () => (await StatesAsync())["transcript"] == "ready");
        _passes.TranscriptRuns.Should().Be(1);
        var summary = JsonNode.Parse(await _cookie.GetStringAsync($"{Editor}/media/file:{_clip}/analysis"))!["kinds"]!["transcript"]!["summary"]!;
        summary["wordCount"]!.GetValue<int>().Should().Be(3);
        summary["estimatedWordCount"]!.GetValue<int>().Should().Be(1);
        summary["measuredWordCount"]!.GetValue<int>().Should().Be(2);
        summary["language"]!.GetValue<string>().Should().Be("en");
        Json(await _cookie.GetAsync($"{Editor}/media/file:{_clip}/analysis/transcript"))["language"]!.GetValue<string>().Should().Be("en");

        var service = LocalMcpService.Open(_root, _project);
        var early = await ReadTranscriptAsync(service, 0, 6);
        var late = await ReadTranscriptAsync(service, 8, 10);
        var paged = await ReadTranscriptAsync(service, 0, 10, limit: 1);
        var next = await ReadTranscriptAsync(service, 0, 10, limit: 1, cursor: paged["nextCursor"]!.GetValue<string>());
        var unknown = await ReadTranscriptAsync(service, 0, 10, mediaRef: $"file:{Guid.NewGuid():D}");

        early["ok"]!.GetValue<bool>().Should().BeTrue();
        early["language"]!.GetValue<string>().Should().Be("en");
        early["items"]!.AsArray().Select(w => w!["text"]!.GetValue<string>()).Should().Equal("hello", "world");
        early["items"]![0]!["confidence"]!.GetValue<double>().Should().Be(0.9);
        early["items"]![0]!["estimated"]!.GetValue<bool>().Should().BeFalse();
        late["items"]!.AsArray().Select(w => w!["text"]!.GetValue<string>()).Should().Equal("later");
        late["items"]![0]!["estimated"]!.GetValue<bool>().Should().BeTrue();
        paged["items"]!.AsArray().Count.Should().Be(1);
        paged["truncated"]!.GetValue<bool>().Should().BeTrue();
        next["items"]![0]!["text"]!.GetValue<string>().Should().Be("world");
        unknown["ok"]!.GetValue<bool>().Should().BeFalse();
        unknown["status"]!.GetValue<string>().Should().Be("notFound");
    }

    [Fact]
    public async Task Consent_is_kept_per_project_across_restarts_and_withdrawn_by_delete()
    {
        await StartAsync(configured: true);
        await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        var projectId = Guid.Parse(_project);
        await StopAsync();
        new TranscriptionConsentStore(new LocalStore(_root)).Get(projectId).Should().NotBeNull();

        await StartAsync(configured: true);
        Json(await _cookie.GetAsync($"{Editor}/local/transcription"))["consent"]!.GetValue<bool>().Should().BeTrue();
        var withdrawn = Json(await _cookie.SendAsync(Write(HttpMethod.Delete, $"{Editor}/local/transcription-consent")));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));

        withdrawn["consent"]!.GetValue<bool>().Should().BeFalse();
        withdrawn["consentedAt"].Should().BeNull();
        await ExpectRefusal(start, "transcription_consent_required", ConsentRequired);
        new TranscriptionConsentStore(new LocalStore(_root)).Get(projectId).Should().BeNull();
    }

    [Fact]
    public async Task Consent_given_for_another_provider_host_does_not_count_and_the_status_names_it()
    {
        await StartAsync(configured: true);
        await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        await StopAsync();

        _configuredEndpoint = "https://other.example.test/v1";
        await StartAsync(configured: true);
        var status = Json(await _cookie.GetAsync($"{Editor}/local/transcription"));
        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));

        status["providerHost"]!.GetValue<string>().Should().Be("other.example.test");
        status["consent"]!.GetValue<bool>().Should().BeFalse();
        status["consentedAt"].Should().BeNull();
        status["consentedHost"]!.GetValue<string>().Should().Be("api.example.test");
        await ExpectRefusal(start, "transcription_consent_required", ConsentRequired.Replace("api.example.test", "other.example.test"));
    }

    [Fact]
    public async Task Writing_the_consent_needs_the_same_origin_and_the_cookie()
    {
        await StartAsync(configured: true);

        var foreign = await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent", origin: "https://evil.example"));
        var anonymous = await _bearer.PutAsync($"{Editor}/local/transcription-consent", null);

        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Json(await _cookie.GetAsync($"{Editor}/local/transcription"))["consent"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task An_unknown_project_is_a_404_on_every_transcription_route()
    {
        await StartAsync(configured: true);
        var other = $"/api/v1/projects/{Guid.NewGuid()}";

        (await _cookie.GetAsync($"{other}/local/transcription")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{other}/local/transcription-consent"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _cookie.SendAsync(Write(HttpMethod.Delete, $"{other}/local/transcription-consent"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_failed_transcript_says_so_and_a_new_request_makes_it_again()
    {
        await StartAsync(configured: true);
        await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        _passes.FailTranscript = true;

        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));
        await WaitUntilAsync(async () => (await StatesAsync())["transcript"] == "failed");
        _passes.FailTranscript = false;
        var again = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Editor}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));

        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitUntilAsync(async () => (await StatesAsync())["transcript"] == "ready");
        _passes.TranscriptRuns.Should().Be(2);
    }

    [Fact]
    public async Task Consent_withdrawn_before_the_indexer_gets_to_the_file_stops_the_transcript()
    {
        await StartAsync(configured: true);
        await _cookie.SendAsync(Write(HttpMethod.Put, $"{Editor}/local/transcription-consent"));
        var store = new TranscriptionConsentStore(new LocalStore(_root));
        var access = new TranscriptionAccess(TranscriptionSettings.Create("https://api.example.test/v1", null, "k"), store);

        store.Revoke(Guid.Parse(_project));

        access.Refusal(Guid.Parse(_project))!.Code.Should().Be("transcription_consent_required");
    }

    private static JsonNode FixtureJson(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "design", "local-editor-contract.md")))
        {
            directory = directory.Parent;
        }

        return JsonNode.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;
    }

    private static async Task ExpectRefusal(HttpResponseMessage response, string code, string message)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        body["code"]!.GetValue<string>().Should().Be(code);
        body["message"]!.GetValue<string>().Should().Be(message);
    }

    private async Task<JsonObject> ReadTranscriptAsync(LocalMcpService service, double from, double to, int? limit = null, string? cursor = null, string? mediaRef = null)
    {
        var arguments = new Dictionary<string, JsonElement>
        {
            ["mediaRef"] = JsonSerializer.SerializeToElement(mediaRef ?? $"file:{_clip}"),
            ["fromSec"] = JsonSerializer.SerializeToElement(from),
            ["toSec"] = JsonSerializer.SerializeToElement(to),
        };
        if (limit is not null)
        {
            arguments["limit"] = JsonSerializer.SerializeToElement(limit);
        }

        if (cursor is not null)
        {
            arguments["cursor"] = JsonSerializer.SerializeToElement(cursor);
        }

        return JsonNode.Parse(await service.InvokeAsync(TimelineToolNames.ReadProjectTranscript, arguments, CancellationToken.None))!.AsObject();
    }

    private static JsonObject Json(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
    }

    private async Task<Dictionary<string, string>> StatesAsync()
    {
        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Editor}/media/file:{_clip}/analysis"))!["kinds"]!.AsObject();
        return body.ToDictionary(k => k.Key, k => k.Value!["state"]!.GetValue<string>());
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body = "{}", string? origin = "self")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin == "self" ? _server!.Handshake.Url : origin);
        }

        return request;
    }

    private async Task StartAsync(bool configured, bool keyUnavailable = false)
    {
        var settings = configured ? TranscriptionSettings.Create(_configuredEndpoint, null, "never-sent") : null;
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new Probe(), CancellationToken.None, TextWriter.Null, _passes, new WatchOptions(new FastClock(), TimeSpan.Zero), Path.Combine(_base, "export"), transcription: settings, transcriptionKeyUnavailable: keyUnavailable);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        _bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await _bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _project = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
        _clip = new LocalStore(_root).ListFiles(Guid.Parse(_project)).Single(f => f.RelPath == "clip.mp4").Id.ToString("D");
    }

    private async Task StopAsync()
    {
        if (_server is null)
        {
            return;
        }

        _cookie.Dispose();
        _bearer.Dispose();
        await _server.DisposeAsync();
        _server = null;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(50);
        }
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

    private sealed class TranscriptPasses : IFootagePasses
    {
        private int _transcriptRuns;

        public bool FailTranscript { get; set; }

        public int TranscriptRuns => Volatile.Read(ref _transcriptRuns);

        public string VersionOf(string kind) => MediaAnalysisFootagePasses.VersionOfKind(kind);

        public Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken)
        {
            var version = VersionOf(kind);
            if (kind == FootageKinds.Transcript)
            {
                Interlocked.Increment(ref _transcriptRuns);
                return Task.FromResult(FailTranscript
                    ? new FootagePassOutcome(kind, version, null, FootageErrorCodes.PassFailed)
                    : new FootagePassOutcome(kind, version, MediaAnalysisJson.Serialize(StoredTranscript), null));
            }

            var json = kind switch
            {
                FootageKinds.Shots => "{\"shots\":[],\"truncated\":false}",
                FootageKinds.Silence => "{\"durationSec\":10,\"ranges\":[],\"truncated\":false}",
                FootageKinds.Motion => "{\"windows\":[],\"truncated\":false}",
                _ => "{\"fps\":25,\"frameCount\":250,\"events\":[],\"suppressed\":0,\"truncated\":false}",
            };
            return Task.FromResult(new FootagePassOutcome(kind, version, json, null));
        }

        private static AnalysisTranscriptResult StoredTranscript => new(
            "en",
            [
                new AnalysisWord("hello", 1.0, 1.4, false, 0.9),
                new AnalysisWord("world", 1.5, 2.0, false),
                new AnalysisWord("later", 9.0, 9.5, true),
            ],
            false);
    }
}
