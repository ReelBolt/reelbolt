using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class EditorAnalysisServeTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private static readonly string[] FreeKinds = ["silence", "shots", "motion", "events"];
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-editor-analysis-" + Guid.NewGuid().ToString("N"));
    private readonly EditorAnalysisPasses _passes = new();
    private string _root = null!;
    private string _ui = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _cookie = null!;
    private string _projectId = null!;
    private string _clip = null!;
    private string _song = null!;
    private string _pic = null!;

    private string Project => $"/api/v1/projects/{_projectId}";

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        _ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(_ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "local", "index.html"), "<html></html>");
        var trip = Path.Combine(_root, "trip");
        Directory.CreateDirectory(trip);
        await File.WriteAllBytesAsync(Path.Combine(trip, "clip.mp4"), new byte[1000]);
        await File.WriteAllBytesAsync(Path.Combine(trip, "song.mp3"), [.. "ID3"u8.ToArray(), .. new byte[997]]);
        await File.WriteAllBytesAsync(Path.Combine(trip, "pic.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[992]]);
        _passes.Hold = true;
        await StartAsync();
    }

    public async Task DisposeAsync()
    {
        await StopAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Analysing_a_video_answers_202_and_every_free_kind_is_served_in_the_hosted_shape()
    {
        // Given a video of a folder project whose passes have not run yet
        // When the editor starts every kind it offers for a video
        _passes.Release();
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"silence\",\"shots\",\"motion\",\"events\"],\"language\":null}"));

        // Then the engine accepts it with the hosted start shape
        started.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = JsonNode.Parse(await started.Content.ReadAsStringAsync())!.AsObject();
        Guid.TryParse(body["requestId"]!.GetValue<string>(), out _).Should().BeTrue();
        body["mediaRef"]!.GetValue<string>().Should().Be($"file:{_clip}");
        body["states"]!.AsObject().Select(s => s.Key).Should().BeEquivalentTo(FreeKinds);

        // And once the passes finish each kind answers its stored result
        await WaitUntilAsync(async () => (await StatesAsync(_clip)).All(k => FreeKinds.Contains(k.Key) is false || k.Value == "ready"));
        var silence = await DataAsync(_clip, "silence");
        var shots = await DataAsync(_clip, "shots");
        var motion = await DataAsync(_clip, "motion");
        var events = await DataAsync(_clip, "events");
        silence["ranges"]!.AsArray().Count.Should().Be(2);
        shots["shots"]!.AsArray().Count.Should().Be(3);
        motion["windows"]!.AsArray().Count.Should().Be(2);
        events["events"]!.AsArray().Count.Should().Be(3);
    }

    [Fact]
    public async Task The_states_carry_the_counts_the_editor_prints_and_never_a_null_summary_for_a_ready_kind()
    {
        _passes.Release();
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["events"] == "ready" && (await StatesAsync(_clip))["motion"] == "ready");

        var kinds = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_clip}/analysis"))!["kinds"]!;

        kinds["silence"]!["summary"]!["rangeCount"]!.GetValue<int>().Should().Be(2);
        kinds["silence"]!["summary"]!["totalSeconds"]!.GetValue<double>().Should().Be(1.5);
        kinds["shots"]!["summary"]!["shotCount"]!.GetValue<int>().Should().Be(3);
        kinds["motion"]!["summary"]!["windowCount"]!.GetValue<int>().Should().Be(2);
        kinds["events"]!["summary"]!["eventCount"]!.GetValue<int>().Should().Be(3);
        kinds["events"]!["summary"]!["byType"]!["appear"]!.GetValue<int>().Should().Be(1);
        kinds["transcript"]!["summary"].Should().BeNull();
    }

    [Fact]
    public async Task A_ready_result_that_cannot_be_read_is_reported_failed_and_not_as_an_empty_success()
    {
        _passes.Release();
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["shots"] == "ready");
        var store = new LocalStore(_root);
        var clip = store.ListFiles(Guid.Parse(_projectId)).Single(f => f.RelPath == "clip.mp4");
        store.SaveAnalysis(new AnalysisRecord(clip.Sha256, "shots", "1", "[1,2,3]", null, DateTimeOffset.UtcNow));

        var state = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{_clip}/analysis"))!["kinds"]!["shots"]!;

        state["state"]!.GetValue<string>().Should().Be("failed");
        state["reason"]!.GetValue<string>().Should().Contain("could not be read");
    }

    [Fact]
    public async Task An_audio_file_serves_beats_and_a_video_says_beats_do_not_apply()
    {
        _passes.Release();
        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_song}/analysis", "{\"kinds\":[\"beats\",\"silence\"]}"));
        await WaitUntilAsync(async () => (await StatesAsync(_song))["beats"] == "ready");

        var beats = await DataAsync(_song, "beats");
        var onVideo = await _cookie.GetAsync($"{Project}/media/file:{_clip}/analysis/beats");

        beats["bpm"]!.GetValue<double>().Should().Be(120);
        beats["beatTimesSec"]!.AsArray().Count.Should().Be(9);
        onVideo.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await onVideo.Content.ReadAsStringAsync())!["state"]!.GetValue<string>().Should().Be("not_applicable");
    }

    [Fact]
    public async Task A_kind_that_is_not_ready_is_a_409_with_its_state_and_never_a_404()
    {
        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}"));

        var early = await _cookie.GetAsync($"{Project}/media/file:{_clip}/analysis/shots");

        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = JsonNode.Parse(await early.Content.ReadAsStringAsync())!.AsObject();
        body["code"]!.GetValue<string>().Should().Be("analysis_not_ready");
        body["state"]!.GetValue<string>().Should().Be("queued");
        _passes.Release();
    }

    [Fact]
    public async Task A_started_kind_reads_queued_until_the_passes_finish()
    {
        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}"));

        var state = JsonNode.Parse(await started.Content.ReadAsStringAsync())!["states"]!["shots"]!["state"]!.GetValue<string>();
        state.Should().BeOneOf("queued", "running");
        _passes.Release();
    }

    [Fact]
    public async Task A_failed_kind_runs_again_when_the_editor_asks_for_it_again()
    {
        _passes.FailOnce = "shots";
        _passes.Release();
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["shots"] == "failed");
        _passes.Hold = true;

        var again = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}"));

        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
        JsonNode.Parse(await again.Content.ReadAsStringAsync())!["states"]!["shots"]!["state"]!.GetValue<string>().Should().Be("queued");
        _passes.Release();
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["shots"] == "ready");
    }

    [Fact]
    public async Task Without_a_provider_the_transcript_is_refused_with_a_named_code_and_a_plain_message()
    {
        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"transcript\"]}"));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body["code"]!.GetValue<string>().Should().Be("transcription_not_configured");
        body["message"]!.GetValue<string>().Should().Be("Add a transcription key in the ReelBolt app: Settings > AI keys.");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"kinds\":[]}")]
    [InlineData("{\"kinds\":[\"nonsense\"]}")]
    [InlineData("{\"kinds\":[\"shots\"],\"language\":\"not a language!!\"}")]
    public async Task A_request_that_names_no_valid_kind_is_a_400_that_says_what_is_wrong(string body)
    {
        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("invalid_request");
    }

    [Fact]
    public async Task An_unknown_file_is_a_404_and_an_image_is_a_400_not_a_missing_file()
    {
        var unknown = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{Guid.NewGuid()}/analysis", "{\"kinds\":[\"shots\"]}"));
        var image = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_pic}/analysis", "{\"kinds\":[\"shots\"]}"));
        var data = await _cookie.GetAsync($"{Project}/media/file:{Guid.NewGuid()}/analysis/shots");

        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        data.StatusCode.Should().Be(HttpStatusCode.NotFound);
        image.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await image.Content.ReadAsStringAsync())!["message"]!.GetValue<string>().Should().Contain("Only video and audio");
    }

    [Fact]
    public async Task An_unknown_kind_on_the_read_is_a_400_and_not_the_missing_file_message()
    {
        var response = await _cookie.GetAsync($"{Project}/media/file:{_clip}/analysis/nonsense");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("invalid_request");
    }

    [Fact]
    public async Task The_estimate_of_a_free_kind_is_free_and_the_transcript_says_why_it_is_unavailable()
    {
        var free = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"events\"]}"));
        var transcript = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis/estimate", "{\"kinds\":[\"transcript\"]}"));

        free.StatusCode.Should().Be(HttpStatusCode.OK);
        var freeBody = JsonNode.Parse(await free.Content.ReadAsStringAsync())!.AsObject();
        freeBody["billingEnabled"]!.GetValue<bool>().Should().BeFalse();
        freeBody["affordable"]!.GetValue<bool>().Should().BeTrue();
        transcript.StatusCode.Should().Be(HttpStatusCode.OK);
        var transcriptBody = JsonNode.Parse(await transcript.Content.ReadAsStringAsync())!.AsObject();
        transcriptBody["affordable"]!.GetValue<bool>().Should().BeFalse();
        transcriptBody["unavailableReason"]!.GetValue<string>().Should().Be("Add a transcription key in the ReelBolt app: Settings > AI keys.");
    }

    [Fact]
    public async Task After_an_engine_restart_the_same_media_ref_still_analyses_and_serves_the_stored_result()
    {
        _passes.Release();
        await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}"));
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["shots"] == "ready");

        await StopAsync();
        await StartAsync();

        (await StatesAsync(_clip))["shots"].Should().Be("ready");
        (await DataAsync(_clip, "shots"))["shots"]!.AsArray().Count.Should().Be(3);
        var again = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\",\"motion\"]}"));
        again.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitUntilAsync(async () => (await StatesAsync(_clip))["motion"] == "ready");
    }

    [Fact]
    public async Task A_file_deleted_from_the_folder_is_a_404_for_every_analysis_route_after_the_next_scan()
    {
        _passes.Release();
        File.Delete(Path.Combine(_root, "trip", "clip.mp4"));
        await WaitUntilAsync(async () => (await _cookie.GetAsync($"{Project}/media/file:{_clip}/analysis")).StatusCode == HttpStatusCode.NotFound);

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}"));
        var data = await _cookie.GetAsync($"{Project}/media/file:{_clip}/analysis/shots");

        start.StatusCode.Should().Be(HttpStatusCode.NotFound);
        data.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.Parse(await start.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("not_found");
    }

    [Fact]
    public async Task The_analysis_writes_need_the_cookie_and_a_same_origin()
    {
        var crossOrigin = Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}", "https://evil.example");
        var noOrigin = Write(HttpMethod.Post, $"{Project}/media/file:{_clip}/analysis", "{\"kinds\":[\"shots\"]}", null);

        (await _cookie.SendAsync(crossOrigin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _cookie.SendAsync(noOrigin)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _passes.Runs.Should().Be(0);
    }

    private async Task StartAsync()
    {
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new EditorProbe(), CancellationToken.None, TextWriter.Null, _passes, new WatchOptions(new FastClock(), TimeSpan.Zero), _ui);
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        bearer.Dispose();
        _projectId = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
        var files = new LocalStore(_root).ListFiles(Guid.Parse(_projectId));
        _clip = files.Single(f => f.RelPath == "clip.mp4").Id.ToString("D");
        _song = files.Single(f => f.RelPath == "song.mp3").Id.ToString("D");
        _pic = files.Single(f => f.RelPath == "pic.png").Id.ToString("D");
    }

    private async Task StopAsync()
    {
        _cookie.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<Dictionary<string, string>> StatesAsync(string file)
    {
        var body = JsonNode.Parse(await _cookie.GetStringAsync($"{Project}/media/file:{file}/analysis"))!["kinds"]!.AsObject();
        return body.ToDictionary(k => k.Key, k => k.Value!["state"]!.GetValue<string>());
    }

    private async Task<JsonObject> DataAsync(string file, string kind)
    {
        var response = await _cookie.GetAsync($"{Project}/media/file:{file}/analysis/{kind}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private HttpRequestMessage Write(HttpMethod method, string path, string body, string? origin = "self")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin == "self" ? _server.Handshake.Url : origin);
        }

        return request;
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

    private sealed class EditorProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            var audioOnly = path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(new FootageProbeOutcome(
                true, null, "{\"hasAudio\":true,\"durationSec\":10,\"fpsNum\":25,\"fpsDen\":1,\"width\":160,\"height\":120}", !audioOnly, true));
        }
    }

    private sealed class FastClock : IClock
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
            await Task.Delay(delay > TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : delay, cancellationToken);
    }

    private sealed class EditorAnalysisPasses : IFootagePasses
    {
        private const string Shots = "{\"shots\":[{\"startSec\":0,\"endSec\":2},{\"startSec\":2,\"endSec\":3},{\"startSec\":3,\"endSec\":6}],\"truncated\":false}";
        private const string Silence = "{\"durationSec\":6,\"ranges\":[{\"startSec\":1,\"endSec\":1.5},{\"startSec\":4,\"endSec\":5}],\"truncated\":false}";
        private const string Motion = "{\"windows\":[{\"startSec\":0,\"endSec\":2,\"mean\":0.4,\"motionClass\":\"calm\"},{\"startSec\":2,\"endSec\":4,\"mean\":0.9,\"motionClass\":\"busy\"}],\"truncated\":false}";
        private const string Events =
            "{\"fps\":25,\"frameCount\":150,\"events\":[{\"id\":\"e0\",\"type\":\"transition\",\"frame\":50,\"timeSec\":2,\"strength\":0.9,\"region\":null,\"confidence\":0.9},"
            + "{\"id\":\"e1\",\"type\":\"appear\",\"frame\":75,\"timeSec\":3,\"strength\":0.5,\"region\":null,\"confidence\":0.8},"
            + "{\"id\":\"e2\",\"type\":\"disappear\",\"frame\":125,\"timeSec\":5,\"strength\":0.6,\"region\":null,\"confidence\":0.7}],\"suppressed\":0,\"truncated\":false,\"version\":\"edit-moments-1\"}";
        private const string Beats =
            "{\"bpm\":120,\"beatSec\":0.5,\"beatPhaseSec\":0,\"barPhaseSec\":0,\"beatsPerBar\":4,\"beatTimesSec\":[0,0.5,1,1.5,2,2.5,3,3.5,4],\"firstDownbeatIndex\":0,"
            + "\"durationSec\":4.5,\"analysedSec\":4.5,\"dropSec\":null,\"outroSec\":null,\"confidence\":0.9,\"steady\":true,\"tempoWord\":\"moderate\",\"halfTempoScore\":0.1,\"doubleTempoScore\":0.2,\"truncated\":false}";

        private readonly SemaphoreSlim _gate = new(0, int.MaxValue);
        private int _runs;
        private string? _failOnce;

        private volatile bool _hold;

        public bool Hold
        {
            get => _hold;
            set
            {
                _hold = value;
                if (value)
                {
                    while (_gate.Wait(0))
                    {
                    }
                }
            }
        }

        public string? FailOnce
        {
            get => Volatile.Read(ref _failOnce);
            set => Volatile.Write(ref _failOnce, value);
        }

        public int Runs => Volatile.Read(ref _runs);

        public void Release()
        {
            Hold = false;
            _gate.Release(100);
        }

        public string VersionOf(string kind) => "1";

        public async Task<FootagePassOutcome> RunAsync(string path, string probeJson, string kind, CancellationToken cancellationToken)
        {
            if (Hold)
            {
                await _gate.WaitAsync(cancellationToken);
            }

            Interlocked.Increment(ref _runs);
            if (Interlocked.CompareExchange(ref _failOnce, null, kind) == kind)
            {
                return new FootagePassOutcome(kind, "1", null, FootageErrorCodes.PassFailed);
            }

            var json = kind switch
            {
                FootageKinds.Shots => Shots,
                FootageKinds.Silence => Silence,
                FootageKinds.Motion => Motion,
                FootageKinds.Events => Events,
                FootageKinds.Beats => Beats,
                _ => "{}",
            };
            return new FootagePassOutcome(kind, "1", json, null);
        }
    }
}
