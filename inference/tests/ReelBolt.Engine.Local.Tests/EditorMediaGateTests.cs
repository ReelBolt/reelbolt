using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class EditorMediaGateTests : IAsyncLifetime
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-gate-" + Guid.NewGuid().ToString("N"));
    private LocalEngineServer _server = null!;
    private string _project = null!;
    private string _file = null!;

    public async Task InitializeAsync()
    {
        var root = Path.Combine(_base, "root");
        var ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(ui, "editor", "local", "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(root, "trip", "clip.mp4"), "0123456789");
        _server = await LocalEngineServer.StartAsync(
            root, 0, new GateProbe(), CancellationToken.None, uiDirectory: ui, watch: new WatchOptions { SkipUiGate = true });
        using var bearer = Bearer();
        _project = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]![0]!["id"]!.GetValue<string>();
        _file = JsonNode.Parse(await bearer.GetStringAsync($"/api/public/v1/projects/{_project}/files"))!["data"]![0]!["id"]!.GetValue<string>();
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Without_the_gate_middleware_every_media_route_still_refuses_a_bearer_and_no_credential()
    {
        using var bearer = Bearer();
        using var anonymous = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        foreach (var path in Paths())
        {
            var withBearer = await bearer.GetAsync(path);
            var bare = await anonymous.GetAsync(path);

            withBearer.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
            bare.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
            JsonNode.Parse(await withBearer.Content.ReadAsStringAsync())!["code"]!.GetValue<string>().Should().Be("unauthorized");
        }
    }

    [Fact]
    public async Task Without_the_gate_middleware_a_valid_cookie_opens_the_routes()
    {
        using var client = Bearer();
        client.DefaultRequestHeaders.Add("Cookie", $"reelbolt_engine_token={_server.UiCookieValue}");

        var pool = await client.GetAsync($"/api/v1/projects/{_project}/media");
        var wrong = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/projects/{_project}/media");
        wrong.Headers.Add("Cookie", "reelbolt_engine_token=nope");
        using var bearer = Bearer();
        var refused = await bearer.SendAsync(wrong);

        pool.StatusCode.Should().Be(HttpStatusCode.OK);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private IEnumerable<string> Paths()
    {
        var p = $"/api/v1/projects/{_project}";
        return
        [
            $"{p}/media", $"{p}/files", $"{p}/files/{_file}/media", $"{p}/files/{_file}/content", $"{p}/files/{_file}/download",
            $"{p}/media/file:{_file}/derivatives", $"{p}/media/file:{_file}/filmstrip", $"{p}/media/file:{_file}/analysis",
            $"{p}/media/derivatives/{Guid.NewGuid()}/content", $"{p}/media/derivatives/{Guid.NewGuid()}/sheet/0/content",
            $"{p}/media/bins", $"{p}/media/annotations", "/api/v1/workflows/events",
        ];
    }

    private HttpClient Bearer()
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        return client;
    }

    private sealed class GateProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
