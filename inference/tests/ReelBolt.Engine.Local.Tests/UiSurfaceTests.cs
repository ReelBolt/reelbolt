using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class UiSurfaceTests : IAsyncLifetime
{
    private const string InlineScript = "self.__next_f=self.__next_f||[]";
    private const string SecretText = "outside-secret-content";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-ui-" + Guid.NewGuid().ToString("N"));
    private string _root = null!;
    private string _ui = null!;
    private string _outside = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        _ui = Path.Combine(_base, "export");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        Directory.CreateDirectory(Path.Combine(_ui, "editor", "local"));
        Directory.CreateDirectory(Path.Combine(_ui, "_next", "static", "chunks"));
        Directory.CreateDirectory(_outside);
        await File.WriteAllTextAsync(Path.Combine(_outside, "secret.txt"), SecretText);
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "local", "index.html"), $"<html><head><script>{InlineScript}</script><script src=\"/app/_next/static/chunks/a.js\"></script></head><body></body></html>");
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "local", "index.txt"), "plain router text");
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "local", "__next.local.txt"), "segment text");
        await File.WriteAllTextAsync(Path.Combine(_ui, "_next", "static", "chunks", "a.js"), "console.log(1)");
        await File.WriteAllTextAsync(Path.Combine(_ui, "sw.js"), "self.skip=1");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, uiDirectory: _ui);
        _client = NewClient(_server);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task Capabilities_match_the_unavailable_fixture_and_are_not_cached()
    {
        // Given the cookie of the shell
        // When reading the capabilities
        var response = await Get("/api/v1/local/capabilities");

        // Then they are the unavailable fixture, with an engine string, no-store and JSON
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body["engine"]!.GetValue<string>().Should().StartWith("reelbolt-engine/");
        var features = body["features"]!.AsObject();
        var ai = new JsonObject { ["voice"] = features["voice"]!.DeepClone(), ["video-generation"] = features["video-generation"]!.DeepClone() };
        features.Remove("voice");
        features.Remove("video-generation");
        var image = new JsonObject { ["image-generation"] = features["image-generation"]!.DeepClone() };
        features.Remove("image-generation");
        JsonNode.DeepEquals(image, Fixture("capabilities.ai-image-unavailable.json")).Should().BeTrue();
        JsonNode.DeepEquals(features, Fixture("capabilities.unavailable.json")["features"]).Should().BeTrue();
        JsonNode.DeepEquals(ai, Fixture("capabilities.ai-unavailable.json")).Should().BeTrue();
        features.Select(f => f.Key).Should().BeEquivalentTo([.. LocalCapabilitiesIds(), "transcription"]);
    }

    [Fact]
    public async Task A_route_behind_an_unavailable_feature_is_refused_as_the_feature_fixture()
    {
        // Given an assistant route
        var response = await Get($"/api/v1/projects/{Guid.NewGuid()}/assistant/messages");

        // Then it is the flat 404 of the fixture
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        JsonNode.DeepEquals(JsonNode.Parse(await response.Content.ReadAsStringAsync()), Fixture("feature-refused.json")).Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/v1/billing/summary", "billing")]
    [InlineData("/api/v1/projects/p/avatars/requirements", "avatars")]
    [InlineData("/api/v1/projects/p/object-effects/consent", "object-effects")]
    [InlineData("/api/v1/projects/p/media/file:x/objects", "objects")]
    [InlineData("/api/v1/projects/p/edit-timelines/t/anchors", "anchors")]
    [InlineData("/api/v1/projects/p/edit-timelines/t/proposals", "ai-helpers")]
    [InlineData("/api/v1/nothing/here", null)]
    public async Task Refusals_name_the_feature_when_the_route_belongs_to_one(string path, string? feature)
    {
        // When asking for the route
        var response = await Get(path);

        // Then the body is flat and names the feature only when there is one
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body["code"]!.GetValue<string>().Should().Be("not_available_locally");
        body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        body.ContainsKey("error").Should().BeFalse();
        if (feature is null)
        {
            body.ContainsKey("feature").Should().BeFalse();
        }
        else
        {
            body.ContainsKey("feature").Should().BeTrue();
            body["feature"]!.GetValue<string>().Should().Be(feature);
        }

        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task A_page_added_to_the_export_after_start_is_still_served_with_a_csp_without_unsafe_inline()
    {
        // Given an HTML page created after the engine started, with an inline script that was never hashed
        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", "late.html"), "<html><head><script>late()</script></head></html>");

        // When asking for the page
        var response = await Get("/app/editor/late.html");

        // Then it is served only with a CSP that allows scripts from self alone
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        var scriptSrc = csp.Split(';').Select(d => d.Trim()).Single(d => d.StartsWith("script-src ", StringComparison.Ordinal));
        scriptSrc.Should().Be("script-src 'self'");
    }

    [Fact]
    public void The_capability_ids_are_the_seven_of_the_contract_and_transcription()
    {
        // Then the fixture and the engine agree on the ids
        Fixture("capabilities.available.json")["features"]!.AsObject().Select(f => f.Key).Should().BeEquivalentTo([.. LocalCapabilitiesIds(), "transcription"]);
        LocalCapabilitiesIds().Should().HaveCount(7);
    }

    [Fact]
    public async Task Missing_or_wrong_cookie_is_a_flat_401_on_api_v1_and_app()
    {
        // Given no cookie, a wrong cookie and a cookie of the same length
        var wrongSameLength = new string('A', _server.UiCookieValue!.Length);
        foreach (var cookie in new string?[] { null, "nope", wrongSameLength, string.Empty })
        {
            foreach (var path in new[] { "/api/v1/local/capabilities", "/app/editor/local/", "/app/sw.js" })
            {
                // When asking
                var response = await Send(HttpMethod.Get, path, cookie is null ? null : $"{UiName}={cookie}");

                // Then 401 flat with unauthorized
                response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
                body["code"]!.GetValue<string>().Should().Be("unauthorized");
                body.ContainsKey("error").Should().BeFalse();
            }
        }
    }

    [Fact]
    public async Task The_ui_cookie_is_derived_and_is_not_the_engine_token()
    {
        // Given the derived value
        var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_server.Handshake.Token), Encoding.UTF8.GetBytes("ui-cookie"));
        var expected = Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        // Then it is that value, never the bearer token, and the bearer token as a cookie opens nothing
        _server.UiCookieValue.Should().Be(expected);
        _server.UiCookieValue.Should().NotBe(_server.Handshake.Token);
        (await Send(HttpMethod.Get, "/api/v1/local/capabilities", $"{UiName}={_server.Handshake.Token}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Send(HttpMethod.Get, "/app/sw.js", $"{UiName}={_server.Handshake.Token}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_ui_cookie_never_opens_the_public_api()
    {
        // Given the right UI cookie and no bearer
        foreach (var path in new[] { "/api/public/v1/projects", "/api/public/v1/projects/" + Guid.NewGuid(), "/api/public/v1/nothing" })
        {
            var response = await Send(HttpMethod.Get, path, Cookie);

            // Then the public API refuses with its own envelope
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            body["error"]!["code"]!.GetValue<string>().Should().Be("unauthorized");
        }

        var write = await Send(HttpMethod.Post, "/api/public/v1/projects", Cookie, SameOrigin(), JsonBody("{\"name\":\"x\"}"));
        write.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Directory.Exists(Path.Combine(_root, "x")).Should().BeFalse();
    }

    [Fact]
    public async Task The_public_api_still_answers_the_bearer_and_ignores_a_cookie()
    {
        // Given the bearer, with and without the UI cookie
        using var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);

        // Then the bearer works on the public API and does not open /api/v1 or /app
        (await bearer.GetAsync("/api/public/v1/projects")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var path in new[] { "/api/v1/local/capabilities", "/API/V1/local/capabilities", "/api/V1/local/capabilities", "/app/sw.js", "/App/sw.js", "/APP/sw.js" })
        {
            (await bearer.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }
    }

    [Fact]
    public async Task Without_ui_the_new_surface_does_not_exist_even_with_a_valid_bearer()
    {
        // Given a server started without --ui
        var root = Path.Combine(_base, "plain");
        Directory.CreateDirectory(root);
        await using var plain = await LocalEngineServer.StartAsync(root, 0, new StubProbe(), CancellationToken.None);
        using var bearer = new HttpClient { BaseAddress = new Uri(plain.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", plain.Handshake.Token);

        // Then no UI cookie exists, the bearer reaches nothing, and a cookie opens nothing
        plain.UiCookieValue.Should().BeNull();
        (await bearer.GetAsync("/api/v1/local/capabilities")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await bearer.GetAsync("/app/sw.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var anonymous = new HttpClient { BaseAddress = new Uri(plain.Handshake.Url) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/local/capabilities");
        request.Headers.Add("Cookie", $"{UiName}={_server.UiCookieValue}");
        (await anonymous.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Cookie_writes_need_the_engine_origin_and_json()
    {
        // Given writes to a path that is served as refused
        var path = "/api/v1/projects/p/edit-timelines/t";
        var origin = _server.Handshake.Url;
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            // Then no origin, a foreign origin, a null origin and a foreign Sec-Fetch-Site are all 403 forbidden_origin
            await AssertForbidden(await Send(method, path, Cookie, null, JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", "http://127.0.0.1:1")), JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", "http://evil.example")), JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", "null")), JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Sec-Fetch-Site", "cross-site")), JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Sec-Fetch-Site", "same-site")), JsonBody("{}")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", "http://evil.example"), ("Sec-Fetch-Site", "same-origin")), JsonBody("{}")));

            // And the engine origin with another content type, or none, is refused as well
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", origin)), new StringContent("{}", Encoding.UTF8, "text/plain")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", origin)), new StringContent("a=b", Encoding.UTF8, "application/x-www-form-urlencoded")));
            await AssertForbidden(await Send(method, path, Cookie, Headers(("Origin", origin)), null));

            // And the engine origin with JSON, or Sec-Fetch-Site same-origin with JSON, reaches the route
            (await Send(method, path, Cookie, Headers(("Origin", origin)), JsonBody("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Send(method, path, Cookie, Headers(("Origin", origin.Replace("127.0.0.1", "localhost"))), JsonBody("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await Send(method, path, Cookie, Headers(("Sec-Fetch-Site", "same-origin")), JsonBody("{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Reads_do_not_need_an_origin_and_a_wrong_cookie_beats_the_origin_check()
    {
        // Then GET and HEAD pass with a foreign origin, and a bad cookie is 401 before 403
        (await Send(HttpMethod.Get, "/api/v1/local/capabilities", Cookie, Headers(("Origin", "http://evil.example")))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Send(HttpMethod.Head, "/app/sw.js", Cookie, Headers(("Origin", "http://evil.example")))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Send(HttpMethod.Post, "/api/v1/x", $"{UiName}=bad", null, JsonBody("{}"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Directories_redirect_with_a_slash_and_keep_the_query()
    {
        // When asking for a directory without the slash, with a query
        var response = await Get("/app/editor/local?project=p1&timeline=t1");

        // Then 308 to the slash path with the same query
        response.StatusCode.Should().Be(HttpStatusCode.PermanentRedirect);
        response.Headers.Location!.OriginalString.Should().Be("/app/editor/local/?project=p1&timeline=t1");
        (await Get("/app")).Headers.Location!.OriginalString.Should().Be("/app/");
        (await Get("/app")).StatusCode.Should().Be(HttpStatusCode.PermanentRedirect);
        (await Get("/app/editor")).Headers.Location!.OriginalString.Should().Be("/app/editor/");
    }

    [Fact]
    public async Task Pages_files_and_text_siblings_are_served_by_exact_path()
    {
        // Given the page, its router text files and a script
        var page = await Get("/app/editor/local/");
        var text = await Get("/app/editor/local/index.txt");
        var segment = await Get("/app/editor/local/__next.local.txt");
        var script = await Get("/app/_next/static/chunks/a.js");

        // Then each is its own file with its own type
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await page.Content.ReadAsStringAsync()).Should().Contain(InlineScript);
        text.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        (await text.Content.ReadAsStringAsync()).Should().Be("plain router text");
        (await segment.Content.ReadAsStringAsync()).Should().Be("segment text");
        script.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        (await script.Content.ReadAsStringAsync()).Should().Be("console.log(1)");
        page.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        (await Get("/app/editor/local/index.html")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Send(HttpMethod.Head, "/app/editor/local/", Cookie)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Missing_paths_and_the_export_root_are_404()
    {
        // Then there is no index at the root, no such file, no file with a trailing slash
        (await Get("/app/")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Get("/app/missing.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Get("/app/sw.js/")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Get("/app//sw.js")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Send(HttpMethod.Head, "/app/editor/", Cookie)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Get("/app/_next/")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cache_rules_are_immutable_for_static_chunks_and_no_store_for_the_rest()
    {
        // Then the content-named chunk is immutable for a year and everything else is no-store
        (await Get("/app/_next/static/chunks/a.js")).Headers.CacheControl!.ToString().Should().Be("public, max-age=31536000, immutable");
        foreach (var path in new[] { "/app/editor/local/", "/app/editor/local/index.txt", "/app/sw.js", "/app/editor/local?x=1", "/app/missing" })
        {
            (await Get(path)).Headers.CacheControl!.NoStore.Should().BeTrue(path);
        }
    }

    [Fact]
    public async Task Html_carries_a_csp_with_the_hash_of_each_inline_script_and_no_unsafe_inline_for_scripts()
    {
        // Given the page with one inline and one external script
        var page = await Get("/app/editor/local/");
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        var hash = "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(InlineScript))) + "'";

        // Then script-src is self plus that hash only, and the contract policy is intact
        csp.Should().Be(
            "default-src 'self'; img-src 'self' data: blob:; media-src 'self' blob:; worker-src 'self' blob:; style-src 'self' 'unsafe-inline'; "
            + $"script-src 'self' {hash}; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'");
        csp.Split(';').Single(d => d.TrimStart().StartsWith("script-src")).Should().NotContain("unsafe-inline");
        (await Get("/app/sw.js")).Headers.GetValues("Content-Security-Policy").Single().Should().Contain("script-src 'self'; ");
    }

    [Fact]
    public void The_policy_hashes_every_inline_script_and_skips_external_ones()
    {
        // Given html with two inline scripts, a typed one and an external one
        var html = "<script>a()</script><script id=\"x\" async>b()</script><script src=\"/x.js\"></script><SCRIPT type=\"application/json\">{\"k\":1}</SCRIPT>";

        // When building the policy
        var policy = StaticEditorPolicy(html);

        // Then three hashes appear and not the external one
        foreach (var body in new[] { "a()", "b()", "{\"k\":1}" })
        {
            policy.Should().Contain("'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body))) + "'");
        }

        policy.Split("'sha256-").Length.Should().Be(4);
    }

    [Theory]
    [InlineData("/app/../outside/secret.txt")]
    [InlineData("/app/%2e%2e/outside/secret.txt")]
    [InlineData("/app/%2E%2E/secret.txt")]
    [InlineData("/app/editor/..%2f..%2foutside%2fsecret.txt")]
    [InlineData("/app/editor/%2e%2e%2f%2e%2e%2foutside/secret.txt")]
    [InlineData("/app/editor/..%5c..%5coutside%5csecret.txt")]
    [InlineData("/app/..\\outside\\secret.txt")]
    [InlineData("/app/./../outside/secret.txt")]
    [InlineData("/app/editor/local/../../../outside/secret.txt")]
    [InlineData("/app/%00/secret.txt")]
    [InlineData("/app/C:/secret.txt")]
    public async Task Traversal_never_returns_a_file_outside_the_export(string path)
    {
        // When sending the raw request line
        var (status, body) = await Raw(path, Cookie);

        // Then the secret is never in the answer
        body.Should().NotContain(SecretText);
        status.Should().NotBe(200);
    }

    [SymlinkFact]
    public async Task Links_that_leave_the_export_are_404_and_links_that_stay_inside_are_served()
    {
        // Given a link to a file outside, a link to a folder outside, a link to an outside folder in a subfolder, and one inside
        File.CreateSymbolicLink(Path.Combine(_ui, "leak.txt"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_ui, "leakdir"), _outside);
        File.CreateSymbolicLink(Path.Combine(_ui, "inside.js"), Path.Combine(_ui, "sw.js"));
        File.CreateSymbolicLink(Path.Combine(_ui, "editor", "up"), Path.Combine("..", "..", "outside", "secret.txt"));

        // Then the outside ones are 404 and the inside one is its target
        foreach (var path in new[] { "/app/leak.txt", "/app/leakdir/secret.txt", "/app/leakdir/", "/app/leakdir", "/app/editor/up" })
        {
            var response = await Get(path);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            (await response.Content.ReadAsStringAsync()).Should().NotContain(SecretText);
        }

        (await (await Get("/app/inside.js")).Content.ReadAsStringAsync()).Should().Be("self.skip=1");
    }

    [Fact]
    public async Task Serving_refuses_a_ui_directory_that_holds_or_sits_in_the_engine_state()
    {
        // Given the engine root, its state folder and the parent of the root as candidate export folders
        var root = Path.Combine(_base, "wide");
        if (OperatingSystem.IsWindows())
        {
            PrivateDirectory.CreateOwnerOnly(Path.Combine(root, ".reelbolt"));
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(root, ".reelbolt"));
        }

        foreach (var ui in new[] { root, Path.Combine(root, ".reelbolt"), _base })
        {
            // When starting
            var start = async () => await LocalEngineServer.StartAsync(root, 0, new StubProbe(), CancellationToken.None, uiDirectory: ui);

            // Then it is refused with the named error
            (await start.Should().ThrowAsync<UiDirectoryOverlapsEngineException>()).Which.Code.Should().Be("ui_overlaps_engine_root");
        }
    }

    [Fact]
    public async Task Dot_segments_in_any_casing_and_short_names_are_never_served_and_no_secret_is_reachable()
    {
        // Given hidden folders inside the export
        foreach (var name in new[] { ".REELBOLT", ".reelbolt", ".hidden", "REELBO~1" })
        {
            Directory.CreateDirectory(Path.Combine(_ui, name));
            await File.WriteAllTextAsync(Path.Combine(_ui, name, "engine.json"), SecretText);
        }

        await File.WriteAllTextAsync(Path.Combine(_ui, "editor", ".dot.txt"), SecretText);

        // Then every spelling is refused
        foreach (var path in new[] { "/app/.REELBOLT/engine.json", "/app/.reelbolt/engine.json", "/app/.hidden/engine.json", "/app/REELBO~1/engine.json", "/app/editor/.dot.txt", "/app/%2ereelbolt/engine.json", "/app/%2EREELBOLT/engine.json", "/app/.reelbolt./engine.json", "/app/.reelbolt%20/engine.json", "/app//.reelbolt/engine.json", "/app/.reelbolt\\engine.json", "/app/.reelbolt%00/engine.json" })
        {
            var (status, body) = await Raw(path, Cookie);
            status.Should().NotBe(200, path);
            body.Should().NotContain(SecretText, path);
            body.Should().NotContain(_server.Handshake.Token, path);
        }
    }

    [Fact]
    public void An_opened_file_whose_path_cannot_be_determined_is_denied()
    {
        // Given the decision on an opened handle
        var type = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.StaticEditor")!;
        var accepts = type.GetMethod("AcceptsOpenedPath")!;

        // Then an unknown path is denied everywhere the handle path can be read
        if (!OperatingSystem.IsMacOS())
        {
            ((bool)accepts.Invoke(null, [null, _ui, Path.Combine(_root, ".reelbolt")])!).Should().BeFalse();
        }

        ((bool)accepts.Invoke(null, [Path.Combine(_ui, "sw.js"), _ui, Path.Combine(_root, ".reelbolt")])!).Should().BeTrue();
        ((bool)accepts.Invoke(null, [Path.Combine(_outside, "secret.txt"), _ui, Path.Combine(_root, ".reelbolt")])!).Should().BeFalse();
        ((bool)accepts.Invoke(null, [Path.Combine(_root, ".REELBOLT", "engine.json"), _root, Path.Combine(_root, ".reelbolt")])!).Should().BeFalse();
    }

    [Fact]
    public async Task Everything_outside_app_and_api_is_404_with_or_without_credentials()
    {
        // Then the root and other paths are 404, for the cookie, for the bearer and for nobody
        using var bearer = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        using var anonymous = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        foreach (var path in new[] { "/", "/index.html", "/apple", "/application/x", "/.reelbolt/engine.json", "/editor/local/" })
        {
            (await Get(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            (await bearer.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            (await anonymous.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        }
    }

    [Fact]
    public async Task Writes_to_app_are_refused_after_the_origin_proof()
    {
        // Then a same-origin JSON POST to a file is 405 with Allow
        var response = await Send(HttpMethod.Post, "/app/sw.js", Cookie, SameOrigin(), JsonBody("{}"));
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await Send(HttpMethod.Post, "/app/sw.js", Cookie, null, JsonBody("{}"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_host_check_still_comes_first()
    {
        // Given a foreign Host with the right cookie
        using var request = new HttpRequestMessage(HttpMethod.Get, "/app/sw.js");
        request.Headers.Add("Cookie", Cookie);
        request.Headers.Host = "evil.example";

        // Then 421
        (await _client.SendAsync(request)).StatusCode.Should().Be((HttpStatusCode)421);
    }

    [Fact]
    public async Task The_exported_editor_is_served_when_a_prebuilt_export_exists()
    {
        // Given a prebuilt export of the editor, when there is one
        var export = Path.GetFullPath(Path.Combine(RepositoryRoot(), "web", ".local-editor-out"));
        if (!Directory.Exists(export))
        {
            return;
        }

        // Then every page carries a CSP whose hashes cover its inline scripts
        var root = Path.Combine(_base, "export-root");
        Directory.CreateDirectory(root);
        await using var server = await LocalEngineServer.StartAsync(root, 0, new StubProbe(), CancellationToken.None, uiDirectory: export);
        using var client = NewClient(server);
        foreach (var page in Directory.EnumerateFiles(export, "index.html", SearchOption.AllDirectories).Take(5))
        {
            var relative = Path.GetRelativePath(export, page).Replace('\\', '/');
            var directory = relative == "index.html" ? string.Empty : relative[..^"index.html".Length];
            var response = await client.GetAsync("/app/" + directory);
            response.StatusCode.Should().Be(HttpStatusCode.OK, relative);
            var csp = response.Headers.GetValues("Content-Security-Policy").Single();
            foreach (System.Text.RegularExpressions.Match script in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(page), @"<script\b(?<a>[^>]*)>(?<b>.*?)</script\s*>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(script.Groups["a"].Value, @"(^|\s)src\s*="))
                {
                    csp.Should().Contain("'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script.Groups["b"].Value))) + "'");
                }
            }
        }
    }

    private string UiName => "reelbolt_engine_token";

    private string Cookie => $"{UiName}={_server.UiCookieValue}";

    private static string[] LocalCapabilitiesIds() =>
        ["ai-helpers", "hub-links", "billing", "avatars", "object-effects", "objects", "anchors"];

    private static string StaticEditorPolicy(string html)
    {
        var type = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.StaticEditor")!;
        return (string)type.GetMethod("Policy")!.Invoke(null, [html])!;
    }

    private HttpClient NewClient(LocalEngineServer server)
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(server.Handshake.Url) };
        client.DefaultRequestHeaders.Add("Cookie", $"{UiName}={server.UiCookieValue}");
        return client;
    }

    private Task<HttpResponseMessage> Get(string path) => _client.GetAsync(path);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? cookie, IDictionary<string, string>? headers = null, HttpContent? content = null)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url) };
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        foreach (var header in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return await client.SendAsync(request);
    }

    private async Task<(int Status, string Body)> Raw(string path, string cookie)
    {
        using var tcp = new TcpClient();
        var uri = new Uri(_server.Handshake.Url);
        await tcp.ConnectAsync(uri.Host, uri.Port);
        var stream = tcp.GetStream();
        var text = $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{uri.Port}\r\nCookie: {cookie}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var all = await reader.ReadToEndAsync();
        var status = int.Parse(all.Split(' ', 3)[1]);
        return (status, all);
    }

    private Dictionary<string, string> SameOrigin() => new() { ["Origin"] = _server.Handshake.Url };

    private static Dictionary<string, string> Headers(params (string Name, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Name, p => p.Value);

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task AssertForbidden(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        body["code"]!.GetValue<string>().Should().Be("forbidden_origin");
        body["message"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
    }

    private static JsonNode Fixture(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "web", "lib", "editing", "local", "__fixtures__", "contract", name)))!;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "docs", "design", "local-editor-contract.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
