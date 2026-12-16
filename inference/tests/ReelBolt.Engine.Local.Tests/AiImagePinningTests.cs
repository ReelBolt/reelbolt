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
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class AiImagePinningTests : IAsyncLifetime
{
    private const string UiName = "reelbolt_engine_token";
    private const string FakeKey = "test-not-a-key";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 8, 7, 6];
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ai-image-pin-" + Guid.NewGuid().ToString("N"));
    private FakeProviderHost? _provider;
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
        File.WriteAllBytes(Path.Combine(_root, "trip", "pic.png"), Png);
        Directory.CreateDirectory(Path.Combine(_base, "outside"));
        File.WriteAllBytes(Path.Combine(_base, "outside", "secret.png"), Png);
        File.CreateSymbolicLink(Path.Combine(_root, "trip", "escape.png"), Path.Combine(_base, "outside", "secret.png"));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Own_key_generate_over_the_real_transport_posts_images_generations_with_the_key_only_in_authorization()
    {
        _provider = await FakeProviderHost.StartAsync(Png);
        await StartAsync(AiConfig.Parse(Config($"{_provider.Url}/v1", "local-model", null)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", StartBody("a fox", "16:9")));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var seen = _provider.Requests.Should().ContainSingle().Subject;
        seen.Path.Should().Be("/v1/images/generations");
        seen.Authorization.Should().Be($"Bearer {FakeKey}");
        seen.Query.Should().NotContain(FakeKey);
        seen.Body.Should().NotContain(FakeKey);
        var body = JsonNode.Parse(seen.Body)!;
        body["model"]!.GetValue<string>().Should().Be("local-model");
        body["prompt"]!.GetValue<string>().Should().Be("a fox");
        var fileId = job["fileId"]!.GetValue<string>();
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/files"))!.AsArray();
        files.Should().Contain(file => file!["id"]!.GetValue<string>() == fileId);
        Directory.GetFiles(Path.Combine(_root, "trip", "AI"), "generated-image-*.png").Should().ContainSingle();
    }

    [Fact]
    public async Task Own_key_edit_over_the_real_transport_posts_images_edits_with_the_project_bytes_and_no_url()
    {
        _provider = await FakeProviderHost.StartAsync(Png);
        await StartAsync(AiConfig.Parse(Config($"{_provider.Url}/v1", "local-model", null)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var source = await FileIdAsync("pic.png");

        var started = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", EditBody(source)));
        var job = await WaitAsync(Json(started)["jobId"]!.GetValue<string>());

        job["state"]!.GetValue<string>().Should().Be("succeeded");
        var seen = _provider.Requests.Should().ContainSingle().Subject;
        seen.Path.Should().Be("/v1/images/edits");
        seen.Authorization.Should().Be($"Bearer {FakeKey}");
        seen.Body.Should().NotContain(FakeKey);
        seen.Body.Should().NotContain("http://").And.NotContain("https://");
        (seen.Body.Contains(Convert.ToBase64String(Png), StringComparison.Ordinal) || seen.Body.Contains(Encoding.Latin1.GetString(Png), StringComparison.Ordinal)).Should().BeTrue();
    }

    [Fact]
    public async Task A_source_symlinked_out_of_the_project_is_refused_by_name_and_sends_nothing()
    {
        _provider = await FakeProviderHost.StartAsync(Png);
        await StartAsync(AiConfig.Parse(Config($"{_provider.Url}/v1", "local-model", null)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/files"))!.AsArray();
        var escape = files.FirstOrDefault(file => file!["fileName"]!.GetValue<string>() == "escape.png")?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("D");

        var response = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", EditBody(escape)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Json(response)["code"]!.GetValue<string>().Should().Be("ai_image_source_invalid");
        _provider.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_internal_endpoint_is_refused_by_name_and_nothing_is_sent()
    {
        Assert.Throws<AiConfigException>(() => AiProviderSettings.Create("image", "openai-compatible", "https://10.0.0.5/v1", "m", FakeKey)).Code.Should().Be("ai_endpoint_internal");
        var settings = AiProviderSettings.Create("image", "openai-compatible", "https://provider.example.test/v1", "m", FakeKey);
        var operation = new OwnKeyImageOperation(settings, new OwnKeyImageClientFactory(settings, (_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") })));

        var job = await operation.StartAsync(JsonNode.Parse("""{"mode":"generate","prompt":"a fox"}""")!.AsObject(), new AiEstimate(AiEstimateKinds.ProviderUsd, 0m, 0m), CancellationToken.None);
        AiPoll poll = new(AiJobStates.Running);
        for (var attempt = 0; attempt < 400 && poll.State == AiJobStates.Running; attempt++)
        {
            await Task.Delay(25);
            poll = await operation.PollAsync(job, CancellationToken.None);
        }

        poll.State.Should().Be(AiJobStates.Failed);
        poll.ErrorCode.Should().Be("ai_endpoint_internal");
    }

    [Fact]
    public void A_plain_http_public_image_endpoint_is_refused_in_the_configuration()
    {
        var refused = Assert.Throws<AiConfigException>(() => AiConfig.Parse(Config("http://api.example.test/v1", "m", null)));

        refused.Code.Should().Be("ai_endpoint_insecure");
    }

    [Fact]
    public async Task An_unpriced_model_without_a_cap_is_unaffordable_and_every_start_is_refused()
    {
        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", null)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var estimate = Json(await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/estimate", """{"params":{"mode":"generate","prompt":"a fox"}}""")));
        var withAmount = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", """{"params":{"mode":"generate","prompt":"a fox"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0.04}}"""));
        var withNull = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", """{"params":{"mode":"generate","prompt":"a fox"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":null}}"""));

        estimate["affordable"]!.GetValue<bool>().Should().BeFalse();
        estimate["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
        estimate["estimate"]!["high"].Should().BeNull();
        estimate["estimate"]!["low"].Should().BeNull();
        withAmount.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Json(withAmount)["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
        withNull.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Json(withNull)["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
    }

    [Fact]
    public async Task An_unpriced_model_with_a_cap_is_refused_at_start_as_price_unavailable()
    {
        await StartAsync(AiConfig.Parse(Config("https://api.example.test/v1", "gpt-image-1", 0.5m)));
        (await _cookie.SendAsync(Write(HttpMethod.Put, $"{Ai}/image/consent"))).EnsureSuccessStatusCode();

        var start = await _cookie.SendAsync(Write(HttpMethod.Post, $"{Ai}/image/start", """{"params":{"mode":"generate","prompt":"a fox"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0.04}}"""));

        start.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Json(start)["code"]!.GetValue<string>().Should().Be("ai_price_unavailable");
    }

    private static string StartBody(string prompt, string ratio) =>
        $$$"""{"params":{"mode":"generate","prompt":"{{{prompt}}}","aspectRatio":"{{{ratio}}}"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0}}""";

    private static string EditBody(string fileId) =>
        $$$"""{"params":{"mode":"edit","prompt":"make it pink","sourceFileId":"{{{fileId}}}"},"acceptEstimate":true,"acceptedEstimate":{"kind":"provider-usd","high":0}}""";

    private static string Config(string endpoint, string model, decimal? cap) =>
        $$$$"""{"image":{"mode":"key","capUsd":{{{{(cap?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")}}}},"provider":{"kind":"openai-compatible","endpoint":"{{{{endpoint}}}}","model":"{{{{model}}}}","apiKey":"{{{{FakeKey}}}}"}}}""";

    private static JsonNode Json(HttpResponseMessage response) => JsonNode.Parse(response.Content.ReadAsStringAsync().Result)!;

    private HttpRequestMessage Write(HttpMethod method, string path, string body = "{}")
    {
        var request = new HttpRequestMessage(method, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", _server!.Handshake.Url);
        return request;
    }

    private async Task<string> FileIdAsync(string name)
    {
        var files = JsonNode.Parse(await _cookie.GetStringAsync($"/api/v1/projects/{_project}/files"))!.AsArray();
        return files.Single(file => file!["fileName"]!.GetValue<string>() == name)!["id"]!.GetValue<string>();
    }

    private async Task<JsonObject> WaitAsync(string jobId)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var job = (JsonObject)Json(await _cookie.GetAsync($"{Ai}/jobs/{jobId}"));
            if (job["state"]!.GetValue<string>() is "succeeded" or "failed" or "cancelled")
            {
                return job;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The job did not finish.");
    }

    private async Task StartAsync(AiConfig config)
    {
        _server = await LocalEngineServer.StartAsync(
            _root, 0, new Probe(), CancellationToken.None, TextWriter.Null, null, new WatchOptions(new FastClock(), TimeSpan.Zero), Path.Combine(_base, "export"),
            ai: config, aiOperations: null, aiPollInterval: TimeSpan.FromMilliseconds(5));
        _cookie = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url), Timeout = TimeSpan.FromSeconds(30) };
        _cookie.DefaultRequestHeaders.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var projects = JsonNode.Parse(await bearer.GetStringAsync("/api/public/v1/projects"))!["data"]!.AsArray();
        _project = projects.Single(p => p!["name"]!.GetValue<string>() == "trip")!["id"]!.GetValue<string>();
    }

    private sealed record Seen(string Path, string Query, string Authorization, string Body);

    private sealed class FakeProviderHost : IAsyncDisposable
    {
        private readonly List<Seen> _requests = [];
        private WebApplication _app = null!;

        public string Url { get; private set; } = string.Empty;

        public IReadOnlyList<Seen> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public static async Task<FakeProviderHost> StartAsync(byte[] picture)
        {
            var host = new FakeProviderHost();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            host._app = builder.Build();
            host._app.Run(async context =>
            {
                using var buffer = new MemoryStream();
                await context.Request.Body.CopyToAsync(buffer);
                lock (host._requests)
                {
                    host._requests.Add(new Seen(context.Request.Path.Value!, context.Request.QueryString.Value ?? string.Empty, context.Request.Headers.Authorization.ToString(), Encoding.Latin1.GetString(buffer.ToArray())));
                }

                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync($$"""{"data":[{"b64_json":"{{Convert.ToBase64String(picture)}}"}]}""");
            });
            await host._app.StartAsync();
            var address = host._app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            host.Url = $"http://127.0.0.1:{new Uri(address).Port}";
            return host;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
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
}
