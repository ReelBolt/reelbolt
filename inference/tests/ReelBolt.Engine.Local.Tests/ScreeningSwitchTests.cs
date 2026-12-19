using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using ReelBolt.Engine.Local.Bridge;
using ReelBolt.Shared.Analysis;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ScreeningSwitchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-screening-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AnalysisReader Reader(bool enabled, ILocalScreeningKindReader? fake = null) => new(new LocalStore(_root), _ => "v1")
    {
        ScreeningEnabled = enabled,
        FindScreeningReader = kind => fake is not null && fake.Kind == kind?.Trim().ToLowerInvariant() ? fake : null
    };

    private sealed class FakeLocalReader(string kind) : ILocalScreeningKindReader
    {
        public string Kind => kind;

        public LocalScreeningReadContext? Seen { get; private set; }

        public AnalysisAnswer Read(LocalScreeningReadContext context)
        {
            Seen = context;
            return new AnalysisAnswer(context.Query.MediaRef, kind, AnalysisStatus.Ready, null);
        }
    }

    [Fact]
    public void A_local_screening_reader_is_called_only_while_the_switch_is_on()
    {
        var fake = new FakeLocalReader("audio");
        var projectId = Guid.NewGuid();

        Reader(false, fake).Read(projectId, new AnalysisRequest("file:" + Guid.NewGuid(), "audio")).Code.Should().Be(ScreeningCodes.Disabled);
        fake.Seen.Should().BeNull();

        Reader(true, fake).Read(projectId, new AnalysisRequest("file:" + Guid.NewGuid(), "audio")).Status.Should().Be(AnalysisStatus.Ready);
        fake.Seen!.ProjectId.Should().Be(projectId);
    }

    [Fact]
    public void The_stdio_mcp_reader_is_built_with_the_same_switch_as_the_local_server()
    {
        Directory.CreateDirectory(_root);
        var store = new LocalStore(_root);
        var project = store.UpsertProject("P", Path.Combine(_root, "P"));
        var previous = Environment.GetEnvironmentVariable(ScreeningOptions.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ScreeningOptions.EnvironmentVariable, "true");
            LocalMcpService.Open(_root, project.Id.ToString()).Analysis.ScreeningEnabled.Should().BeTrue();
            LocalMcpService.Open(_root, project.Id.ToString()).Analysis.ScreeningRefusalFor(ReelBolt.Shared.Data.Models.MediaAnalysisKinds.Audio).Should().BeNull();

            Environment.SetEnvironmentVariable(ScreeningOptions.EnvironmentVariable, "1");
            LocalMcpService.Open(_root, project.Id.ToString()).Analysis.ScreeningEnabled.Should().BeFalse();
            LocalMcpService.Open(_root, project.Id.ToString(), screeningEnabled: true).Analysis.ScreeningEnabled.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ScreeningOptions.EnvironmentVariable, previous);
        }
    }

    [Theory]
    [InlineData("screening")]
    [InlineData("audio")]
    [InlineData("transitions")]
    [InlineData("cutpoints")]
    [InlineData("text")]
    public void A_screening_kind_is_refused_by_name_while_off(string kind)
    {
        var answer = Reader(false).Read(Guid.NewGuid(), new AnalysisRequest("file:" + Guid.NewGuid(), kind));

        answer.Status.Should().Be(AnalysisStatus.Refused);
        answer.Code.Should().Be(ScreeningCodes.Disabled);
        Reader(false).ScreeningRefusalFor(kind)!.Code.Should().Be(ScreeningCodes.Disabled);
    }

    [Theory]
    [InlineData("screening")]
    [InlineData("transitions")]
    [InlineData("cutpoints")]
    [InlineData("shot_look")]
    [InlineData("subtitle_track")]
    [InlineData("shot_captions")]
    public void A_screening_kind_with_no_reader_answers_not_built_while_on(string kind)
    {
        var answer = Reader(true, new FakeLocalReader("no-such-kind")).Read(Guid.NewGuid(), new AnalysisRequest("file:" + Guid.NewGuid(), kind));

        answer.Status.Should().Be(AnalysisStatus.Refused);
        answer.Code.Should().Be(ScreeningCodes.KindNotBuilt);
    }

    [Fact]
    public void The_stored_kind_names_stay_unknown_while_off_and_the_stored_kinds_are_not_screening_kinds()
    {
        var answer = Reader(false).Read(Guid.NewGuid(), new AnalysisRequest("file:" + Guid.NewGuid(), "shot_look"));

        answer.Code.Should().BeNull();
        Reader(false).ScreeningRefusalFor("shots").Should().BeNull();
        Reader(true).ScreeningRefusalFor("shots").Should().BeNull();
    }

    [Theory]
    [InlineData(false, ScreeningCodes.Disabled)]
    [InlineData(true, ScreeningCodes.KindNotBuilt)]
    public async Task The_local_passes_answer_a_screening_kind_with_a_named_code(bool enabled, string code)
    {
        var passes = new MediaAnalysisFootagePasses(null, Path.Combine(_root, "scratch"), resetScratch: false, screeningEnabled: enabled);

        var outcome = await passes.RunAsync("/missing.mp4", "{}", "audio", CancellationToken.None);

        outcome.Json.Should().BeNull();
        outcome.ErrorCode.Should().Be(code);
    }

    [Fact]
    public async Task The_local_mcp_tool_refuses_a_screening_kind_by_name_while_off()
    {
        Directory.CreateDirectory(_root);
        LocalStore store = new(_root);
        ProjectRecord project = store.UpsertProject("P", Path.Combine(_root, "P"));
        LocalMcpService service = LocalMcpService.Open(_root, project.Id.ToString());

        foreach (string kind in ReelBolt.Shared.Data.Models.MediaAnalysisKinds.Screening)
        {
            Dictionary<string, JsonElement> arguments = new()
            {
                ["mediaRef"] = JsonSerializer.SerializeToElement($"file:{Guid.NewGuid()}"),
                ["kind"] = JsonSerializer.SerializeToElement(kind)
            };

            JsonObject answer = JsonNode.Parse(await service.InvokeAsync("GetMediaAnalysis", arguments, default))!.AsObject();

            answer["ok"]!.GetValue<bool>().Should().BeFalse();
            answer["error"]!.GetValue<string>().Should().Be(ScreeningCodes.Disabled);
            answer["code"]!.GetValue<string>().Should().Be(ScreeningCodes.Disabled);
            answer["items"].Should().BeNull();
        }
    }

    [Fact]
    public void The_local_reader_seam_finds_only_the_kinds_it_has_a_reader_for()
    {
        HashSet<string> readable = ScreeningHandlers.Create<ILocalScreeningKindReader>(typeof(ILocalScreeningKindReader).Assembly).Select(r => r.Kind).ToHashSet();

        foreach (string kind in ReelBolt.Shared.Data.Models.MediaAnalysisKinds.Screening.Concat(ReelBolt.Shared.Data.Models.MediaAnalysisKinds.ScreeningReadable))
        {
            (LocalScreeningKindReaders.Find(kind) is not null).Should().Be(readable.Contains(kind) && !ScreeningGate.IsUnbuilt(kind), kind);
        }
    }
}

public sealed class ScreeningSwitchRouteTests : IAsyncLifetime
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-screening-routes-" + Guid.NewGuid().ToString("N"));
    private readonly List<LocalEngineServer> _servers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    [Theory]
    [InlineData(false, ScreeningCodes.Disabled)]
    [InlineData(true, ScreeningCodes.KindNotBuilt)]
    public async Task Every_local_analysis_route_refuses_a_screening_kind_with_its_code(bool enabled, string code)
    {
        var (server, project, file) = await StartAsync(enabled);
        using var bearer = Client(server, cookie: false);
        using var editor = Client(server, cookie: true);
        var publicBase = $"/api/public/v1/projects/{project}/media/file:{file}/analysis";
        var editorBase = $"/api/v1/projects/{project}/media/file:{file}/analysis";

        foreach (var kind in ReelBolt.Shared.Data.Models.MediaAnalysisKinds.Screening.Where(k => !enabled || LocalScreeningKindReaders.Find(k) is null))
        {
            var body = JsonSerializer.Serialize(new { kinds = new[] { kind } });
            HttpResponseMessage[] answers =
            [
                await bearer.GetAsync($"{publicBase}/{kind}"),
                await bearer.PostAsync(publicBase, new StringContent(body, System.Text.Encoding.UTF8, "application/json")),
                await editor.GetAsync($"{editorBase}/{kind}"),
                await editor.PostAsync(editorBase, new StringContent(body, System.Text.Encoding.UTF8, "application/json")),
                await editor.PostAsync(editorBase + "/estimate", new StringContent(body, System.Text.Encoding.UTF8, "application/json")),
            ];

            foreach (var answer in answers)
            {
                var text = await answer.Content.ReadAsStringAsync();
                answer.StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict, $"{answer.RequestMessage!.Method} {answer.RequestMessage.RequestUri} answered {text}");
                text.Should().Contain(code);
            }
        }
    }

    private async Task<(LocalEngineServer Server, string Project, string File)> StartAsync(bool enabled)
    {
        var root = Path.Combine(_base, enabled ? "on" : "off", "root");
        var ui = Path.Combine(_base, enabled ? "on" : "off", "export");
        Directory.CreateDirectory(Path.Combine(ui, "editor", "local"));
        await File.WriteAllTextAsync(Path.Combine(ui, "editor", "local", "index.html"), "<html></html>");
        Directory.CreateDirectory(Path.Combine(root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(root, "trip", "clip.mp4"), "0123456789");
        var server = await LocalEngineServer.StartAsync(
            root, 0, new VideoProbe(), CancellationToken.None, uiDirectory: ui, watch: new WatchOptions { SkipUiGate = true }, screeningEnabled: enabled);
        _servers.Add(server);
        using var bearer = Client(server, cookie: false);
        var project = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]![0]!["id"]!.GetValue<string>();
        var file = JsonNode.Parse(await bearer.GetStringAsync($"/api/public/v1/projects/{project}/files"))!["data"]![0]!["id"]!.GetValue<string>();
        return (server, project, file);
    }

    private static HttpClient Client(LocalEngineServer server, bool cookie)
    {
        var client = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(server.Handshake.Url) };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", server.Handshake.Token);
        if (cookie)
        {
            client.DefaultRequestHeaders.Add("Cookie", $"reelbolt_engine_token={server.UiCookieValue}");
        }

        return client;
    }

    private sealed class VideoProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
