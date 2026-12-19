using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class TransitionsStartServeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-transitions-start-" + Guid.NewGuid().ToString("N"));
    private readonly FixturePasses _passes = new();
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        _passes.Hold = true;
        _server = await LocalEngineServer.StartAsync(_root, 0, new KindProbe(), CancellationToken.None, TextWriter.Null, _passes, screeningEnabled: true);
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
    public async Task A_start_of_the_transitions_kind_is_the_named_not_built_conflict_like_the_cloud()
    {
        var (projectId, clip) = await IdsAsync();

        var request = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "transitions" } });

        request.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await request.Content.ReadAsStringAsync()).Should().Contain(ScreeningCodes.KindNotBuilt);

        var unknown = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "no_such_kind" } });
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_start_of_the_cutpoints_kind_on_the_local_engine_is_the_named_not_built_conflict()
    {
        var (projectId, clip) = await IdsAsync();

        var request = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "cutpoints" } });

        request.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await request.Content.ReadAsStringAsync()).Should().Contain(ScreeningCodes.KindNotBuilt);
    }

    [Fact]
    public async Task A_start_of_the_text_kind_on_the_local_engine_is_the_named_not_built_conflict()
    {
        var (projectId, clip) = await IdsAsync();

        var request = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/media/file:{clip}/analysis", new { kinds = new[] { "text" } });

        request.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await request.Content.ReadAsStringAsync()).Should().Contain(ScreeningCodes.KindNotBuilt);
    }

    private async Task<(string ProjectId, string Clip)> IdsAsync()
    {
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString()!;
        var files = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement.GetProperty("data");
        return (projectId, files.EnumerateArray().Single(f => f.GetProperty("path").GetString() == "clip.mp4").GetProperty("id").GetString()!);
    }

    private sealed class KindProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{\"hasAudio\":true,\"durationSec\":10,\"fpsNum\":25,\"fpsDen\":1,\"width\":160,\"height\":120}", false, true));
    }

    private sealed class FixturePasses : IFootagePasses
    {
        private readonly SemaphoreSlim _gate = new(0, int.MaxValue);

        public bool Hold { get; set; }

        public IReadOnlyCollection<string> Paths => [];

        public int Runs => 0;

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

            return new FootagePassOutcome(kind, "1", "{}", null);
        }
    }
}
