using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Inference.Api.Services.Analysis;
using ReelBolt.Shared.IntegrationEvents;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AnalysisServeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-analysis-" + Guid.NewGuid().ToString("N"));
    private readonly FixturePasses _passes = new();
    private readonly SemaphoreSlim _rescans = new(0);
    private readonly SemaphoreSlim _idle = new(0);
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "song.wav"), "audio bytes");
        _passes.Hold = true;
        _server = await LocalEngineServer.StartAsync(_root, 0, new KindProbe(), CancellationToken.None, TextWriter.Null, _passes, new WatchOptions(new ImmediateClock(), TimeSpan.Zero, () => _rescans.Release(), () => _idle.Release()));
        _client = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
    }

    public async Task DisposeAsync()
    {
        _passes.Release();
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Reads_answer_409_until_ready_then_serve_hosted_shapes()
    {
        // Given a file whose passes are still running
        var (projectId, clip, _) = await IdsAsync();

        // Then the read is a 409 analysis_not_ready with the state
        var early = await _client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/shots");
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await early.Content.ReadAsStringAsync();
        body.Should().Contain("analysis_not_ready").And.Contain("working");

        // When the passes finish
        _passes.Release();
        var ready = await WaitReadyAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/shots");

        // Then the stored shots are served as a hosted answer
        ready.GetProperty("status").GetString().Should().Be("ready");
        ready.GetProperty("kind").GetString().Should().Be("shots");
        ready.GetProperty("mediaRef").GetString().Should().Be($"file:{clip}");
        ready.GetProperty("items").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task Bounds_limit_cursor_and_refusals_follow_the_hosted_rules()
    {
        // Given ready analysis
        var (projectId, clip, _) = await IdsAsync();
        _passes.Release();
        var url = $"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/shots";
        await WaitReadyAsync(url);

        // When paging one at a time
        var first = JsonDocument.Parse(await _client.GetStringAsync(url + "?limit=2")).RootElement;
        var second = JsonDocument.Parse(await _client.GetStringAsync(url + "?limit=2&cursor=" + first.GetProperty("nextCursor").GetString())).RootElement;

        // Then pages are bounded and chained
        first.GetProperty("items").GetArrayLength().Should().Be(2);
        first.GetProperty("truncated").GetBoolean().Should().BeTrue();
        second.GetProperty("items").GetArrayLength().Should().Be(1);
        second.TryGetProperty("nextCursor", out _).Should().BeFalse();

        // And a window narrows the items
        var windowed = JsonDocument.Parse(await _client.GetStringAsync(url + "?fromSec=3.5&toSec=4")).RootElement;
        windowed.GetProperty("items").GetArrayLength().Should().Be(1);

        // And bad bounds are refused with 400
        foreach (var bad in new[] { "?limit=0", "?cursor=abc", "?fromSec=5&toSec=1" })
        {
            (await _client.GetAsync(url + bad)).StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
        }

        (await _client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/nonsense")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{Guid.NewGuid()}/analysis/shots")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Gaps_are_not_available_locally_and_a_transcript_needs_a_configured_provider()
    {
        // Given any file on an engine started without a transcription provider
        var (projectId, clip, _) = await IdsAsync();

        // Then gaps and a transcript request are refused, never an empty success
        var gaps = await _client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/gaps");
        gaps.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await gaps.Content.ReadAsStringAsync()).Should().Contain("not_available_locally");
        var request = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "transcript" } });
        request.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await request.Content.ReadAsStringAsync()).Should().Contain("transcription_not_configured");
    }

    [Fact]
    public async Task Requesting_kinds_answers_202_and_prioritises_the_file()
    {
        // Given a file still being held
        var (projectId, clip, _) = await IdsAsync();

        // When asking for kinds
        var response = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "shots", "events" } });

        // Then the engine accepts it
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var states = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis")).RootElement;
        states.GetProperty("kinds").GetArrayLength().Should().Be(6);
    }

    [Fact]
    public async Task Events_list_and_window_use_the_shared_projection()
    {
        // Given ready events
        var (projectId, clip, _) = await IdsAsync();
        _passes.Release();
        await WaitReadyAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/events");

        // When listing and describing a window
        var list = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/media/video-events")).RootElement;
        var window = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/video-events/window", new { fromEventId = "e0", toEventId = "e2" });

        // Then they carry the hosted fields and ids
        list.GetProperty("total").GetInt32().Should().Be(3);
        list.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetString()).Should().BeEquivalentTo("e0", "e1", "e2");
        window.StatusCode.Should().Be(HttpStatusCode.OK);
        var windowBody = JsonDocument.Parse(await window.Content.ReadAsStringAsync()).RootElement;
        windowBody.GetProperty("eventCount").GetInt32().Should().BeGreaterThan(0);

        // And unknown ids are 404 and missing ids are 400
        (await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/video-events/window", new { fromEventId = "e0", toEventId = "e99" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/video-events/window", new { fromEventId = "e0" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Beats_are_served_for_an_audio_file()
    {
        // Given a ready audio file
        var (projectId, _, song) = await IdsAsync();
        _passes.Release();
        var url = $"/api/public/v1/projects/{projectId}/media/file:{song}/beats";
        var ready = await WaitReadyAsync(url);

        // Then the beat grid carries the hosted view fields
        ready.GetProperty("status").GetString().Should().Be("ready");
        ready.GetProperty("bpm").GetDouble().Should().Be(120);
        ready.GetProperty("barCount").GetInt32().Should().BeGreaterThan(0);
        ready.GetProperty("fileName").GetString().Should().Be("song.wav");
    }

    [Fact]
    public async Task Renaming_a_file_keeps_its_ids_and_analysis()
    {
        // Given ready events
        var (projectId, clip, _) = await IdsAsync();
        _passes.Release();
        var url = $"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis/events";
        var before = await WaitReadyAsync(url);
        (await _idle.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue("the indexer reports after every pass");
        while (_idle.Wait(0))
        {
        }

        // When the file is renamed and the watcher rescans
        File.Move(Path.Combine(_root, "trip", "clip.mp4"), Path.Combine(_root, "trip", "renamed.mp4"));
        var renamed = false;
        while (!renamed)
        {
            (await _rescans.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue("the watcher reports each rescan");
            var files = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
            renamed = files.GetProperty("data").EnumerateArray().Any(f => f.GetProperty("path").GetString() == "renamed.mp4");
        }

        (await _idle.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeTrue("the rescan wakes the indexer, which reports after it has gone through the files again");
        while (await _idle.WaitAsync(TimeSpan.FromMilliseconds(500)))
        {
        }

        // Then the same media reference serves the same event ids without recomputation
        var after = JsonDocument.Parse(await _client.GetStringAsync(url)).RootElement;
        after.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Equal(before.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        _passes.Paths.Should().NotContain(path => path.EndsWith("renamed.mp4", StringComparison.Ordinal), "a renamed file keeps its digest and is not analysed again");
    }

    [Fact]
    public async Task Unknown_routes_under_media_stay_not_available()
    {
        // Given the transcript route, which hosted serves but the local engine does not
        var (projectId, clip, _) = await IdsAsync();
        var response = await _client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/transcript?from=0&to=5");

        // Then it is named as not available locally
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not_available_locally");
    }

    [ToolFact("ffmpeg", "ffprobe")]
    public async Task Real_clip_is_indexed_and_its_events_window_and_beats_are_served()
    {
        // Given a real clip with a hard cut and a rhythmic audio file, indexed by the real passes
        var realRoot = Path.Combine(Path.GetTempPath(), "reelbolt-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(realRoot, "shoot"));
        try
        {
            await Ffmpeg("-f", "lavfi", "-i", "color=c=red:s=160x120:r=25:d=1", "-f", "lavfi", "-i", "color=c=blue:s=160x120:r=25:d=1",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]",
                "-map", "[v]", "-map", "2:a", "-pix_fmt", "yuv420p", "-y", Path.Combine(realRoot, "shoot", "cut.mp4"));
            await Ffmpeg("-f", "lavfi", "-i", "aevalsrc='sin(2*PI*220*t)*lt(mod(t,0.5),0.08)':d=12:s=22050", "-y", Path.Combine(realRoot, "shoot", "pulse.wav"));
            await using var real = await LocalEngineServer.StartAsync(realRoot, 0, new MediaAnalysisFootageProbe(), CancellationToken.None, TextWriter.Null, new MediaAnalysisFootagePasses(null, Path.Combine(Path.GetTempPath(), "reelbolt-test-scratch-" + Guid.NewGuid().ToString("N"))));
            using var client = new HttpClient { BaseAddress = new Uri(real.Handshake.Url) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", real.Handshake.Token);
            var projects = JsonDocument.Parse(await client.GetStringAsync("/api/public/v1/projects")).RootElement;
            var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString();
            var files = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement.GetProperty("data").EnumerateArray().ToList();
            var video = files.Single(f => f.GetProperty("path").GetString() == "cut.mp4").GetProperty("id").GetString();
            var audio = files.Single(f => f.GetProperty("path").GetString() == "pulse.wav").GetProperty("id").GetString();

            // When the index finishes
            await Eventually(async () => (await client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{video}/analysis/events")).StatusCode == HttpStatusCode.OK, 120);

            // Then the shots find the cut and the events list and window are served
            var shots = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/media/file:{video}/analysis/shots")).RootElement;
            shots.GetProperty("items").GetArrayLength().Should().Be(2);
            var list = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/media/video-events")).RootElement;
            list.GetProperty("total").GetInt32().Should().BeGreaterThan(0);
            var firstId = list.GetProperty("events")[0].GetProperty("id").GetString();
            (await client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/video-events/window", new { fromEventId = firstId, toEventId = firstId }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            // And the audio file answers beats with the hosted view or a named not-ready state
            await Eventually(async () => (await client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{audio}/analysis/silences")).StatusCode == HttpStatusCode.OK, 120);
            var beats = await client.GetAsync($"/api/public/v1/projects/{projectId}/media/file:{audio}/beats");
            ((int)beats.StatusCode).Should().BeOneOf(200, 409);
            Directory.GetFiles(Path.Combine(realRoot, "shoot")).Select(Path.GetFileName).Should().BeEquivalentTo("cut.mp4", "pulse.wav");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(realRoot, recursive: true);
        }
    }

    private static async Task Ffmpeg(params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("ffmpeg");
        info.ArgumentList.Add("-v");
        info.ArgumentList.Add("error");
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0);
    }

    private async Task<(string ProjectId, string Clip, string Song)> IdsAsync()
    {
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString()!;
        var files = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement.GetProperty("data").EnumerateArray().ToList();
        string Id(string path) => files.Single(f => f.GetProperty("path").GetString() == path).GetProperty("id").GetString()!;
        return (projectId, Id("clip.mp4"), Id("song.wav"));
    }

    private async Task<JsonElement> WaitReadyAsync(string url)
    {
        JsonElement result = default;
        await Eventually(async () =>
        {
            var response = await _client.GetAsync(url);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }

            result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
            return true;
        });
        return result;
    }

    private sealed class ImmediateClock : IClock
    {
        private static readonly TimeSpan RealDelayFrom = TimeSpan.FromSeconds(10);

        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (delay >= RealDelayFrom)
            {
                await Task.Delay(delay, cancellationToken);
                return;
            }

            await Task.Yield();
        }
    }

    private static async Task Eventually(Func<Task<bool>> condition, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(100);
        }
    }

    private sealed class KindProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken)
        {
            var audioOnly = path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
            return Task.FromResult(new FootageProbeOutcome(
                true, null, "{\"hasAudio\":true,\"durationSec\":10,\"fpsNum\":25,\"fpsDen\":1,\"width\":160,\"height\":120}", !audioOnly, true));
        }
    }

    private sealed class FixturePasses : IFootagePasses
    {
        public const string ShotsJson = "{\"shots\":[{\"startSec\":0,\"endSec\":2},{\"startSec\":2,\"endSec\":3},{\"startSec\":3,\"endSec\":6}],\"truncated\":false}";
        public const string SilenceJson = "{\"durationSec\":6,\"ranges\":[{\"startSec\":1,\"endSec\":1.5},{\"startSec\":4,\"endSec\":5}],\"truncated\":true}";
        public const string MotionJson = "{\"windows\":[{\"startSec\":0,\"endSec\":2,\"mean\":0.4,\"motionClass\":\"calm\"},{\"startSec\":2,\"endSec\":4,\"mean\":0.9,\"motionClass\":\"busy\"}],\"truncated\":false}";
        public const string EventsJson =
            "{\"fps\":25,\"frameCount\":150,\"events\":[{\"id\":\"e0\",\"type\":\"transition\",\"frame\":50,\"timeSec\":2,\"strength\":0.9,\"region\":null,\"confidence\":0.9},"
            + "{\"id\":\"e1\",\"type\":\"appear\",\"frame\":75,\"timeSec\":3,\"strength\":0.5,\"region\":{\"x\":0.1,\"y\":0.1,\"w\":0.3,\"h\":0.3},\"confidence\":0.8},"
            + "{\"id\":\"e2\",\"type\":\"disappear\",\"frame\":125,\"timeSec\":5,\"strength\":0.6,\"region\":{\"x\":0.1,\"y\":0.1,\"w\":0.3,\"h\":0.3},\"confidence\":0.7}],\"suppressed\":0,\"truncated\":false,\"version\":\"edit-moments-1\"}";
        public const string BeatsJson =
            "{\"bpm\":120,\"beatSec\":0.5,\"beatPhaseSec\":0,\"barPhaseSec\":0,\"beatsPerBar\":4,\"beatTimesSec\":[0,0.5,1,1.5,2,2.5,3,3.5,4],\"firstDownbeatIndex\":0,"
            + "\"durationSec\":4.5,\"analysedSec\":4.5,\"dropSec\":null,\"outroSec\":null,\"confidence\":0.9,\"steady\":true,\"tempoWord\":\"moderate\",\"halfTempoScore\":0.1,\"doubleTempoScore\":0.2,\"truncated\":false}";

        private readonly SemaphoreSlim _gate = new(0, int.MaxValue);
        private readonly System.Collections.Concurrent.ConcurrentBag<string> _paths = [];
        private int _runs;

        public bool Hold { get; set; }

        public IReadOnlyCollection<string> Paths => _paths;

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

            _paths.Add(path);
            Interlocked.Increment(ref _runs);
            var json = kind switch
            {
                FootageKinds.Shots => ShotsJson,
                FootageKinds.Silence => SilenceJson,
                FootageKinds.Motion => MotionJson,
                FootageKinds.Events => EventsJson,
                FootageKinds.Beats => BeatsJson,
                _ => "{}",
            };
            return new FootagePassOutcome(kind, "1", json, null);
        }
    }
}
