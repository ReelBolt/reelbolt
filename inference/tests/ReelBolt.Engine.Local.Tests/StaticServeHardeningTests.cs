using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class StaticServeHardeningTests : IAsyncLifetime
{
    private const string InlineScript = "window.boot=1";
    private const string CookieName = "reelbolt_engine_token";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-static-" + Guid.NewGuid().ToString("N"));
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
        Directory.CreateDirectory(_ui);
        Directory.CreateDirectory(_outside);
        await File.WriteAllTextAsync(Path.Combine(_ui, "sw.js"), "self.skip=1");
        await File.WriteAllTextAsync(Path.Combine(_ui, "notes.txt"), "plain");
        foreach (var page in new[] { "hashed.html", "hashed.htm", "hashed.xhtml" })
        {
            await File.WriteAllTextAsync(Path.Combine(_ui, page), $"<html><body><script>{InlineScript}</script></body></html>");
        }

        await File.WriteAllTextAsync(Path.Combine(_outside, "secret.txt"), "outside-secret");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, uiDirectory: _ui);
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Add("Cookie", Cookie);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    private string Cookie => $"{CookieName}={_server.UiCookieValue}";

    private int Port => new Uri(_server.Handshake.Url).Port;

    [Theory]
    [InlineData("page.html")]
    [InlineData("page.htm")]
    [InlineData("image.svg")]
    [InlineData("IMAGE.SVG")]
    [InlineData("data.xml")]
    [InlineData("page.xhtml")]
    public async Task Every_renderable_file_carries_a_csp_without_unsafe_inline_scripts_and_nosniff(string name)
    {
        // Given a renderable file in the export
        await File.WriteAllTextAsync(Path.Combine(_ui, name), "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");

        // When it is served
        var response = await _client.GetAsync("/app/" + name);

        // Then it carries a CSP that allows no inline script, and nosniff
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var csp = response.Headers.GetValues("Content-Security-Policy").Single();
        csp.Should().Contain("script-src 'self'").And.NotContain("script-src 'self' 'unsafe-inline'").And.Contain("object-src 'none'");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    [Theory]
    [InlineData("page.xht")]
    [InlineData("style.xsl")]
    [InlineData("style.xslt")]
    [InlineData("schema.xsd")]
    [InlineData("types.dtd")]
    [InlineData("feed.atom")]
    [InlineData("view.xaml")]
    [InlineData("image.svgz")]
    [InlineData("page.xhtml")]
    [InlineData("page.htm")]
    [InlineData("image.svg")]
    [InlineData("data.xml")]
    [InlineData("blob.unknownext")]
    [InlineData("noextension")]
    public async Task Every_served_file_carries_both_headers_whatever_its_extension(string name)
    {
        // Given a file with that name in the export
        await File.WriteAllTextAsync(Path.Combine(_ui, name), "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");

        // When it is served
        var response = await _client.GetAsync("/app/" + name);

        // Then it carries the CSP without inline scripts and nosniff
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("script-src 'self'").And.NotContain("script-src 'self' 'unsafe-inline'").And.Contain("object-src 'none'");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    [Theory]
    [InlineData("GET /app HTTP/1.1", 308)]
    [InlineData("GET /app/missing.xsl HTTP/1.1", 404)]
    [InlineData("HEAD /app/sw.js HTTP/1.1", 200)]
    [InlineData("HEAD /app/extless HTTP/1.1", 200)]
    [InlineData("GET /app/sw.js HTTP/1.1\r\nRange: bytes=0-3", 0)]
    public async Task Redirects_errors_head_and_range_answers_carry_both_headers(string requestHead, int expected)
    {
        // Given an extensionless file
        await File.WriteAllTextAsync(Path.Combine(_ui, "extless"), "x");

        // When the request is sent raw
        var (status, head) = await Raw(string.Format(requestHead, Port) + $"\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        // Then the answer carries both headers
        if (expected != 0)
        {
            status.Should().Be(expected);
        }

        status.Should().BeOneOf(200, 206, 308, 404);
        head.Should().Contain("Content-Security-Policy: ").And.Contain("script-src 'self'");
        head.Should().Contain("X-Content-Type-Options: nosniff");
    }

    [Theory]
    [InlineData("hashed.html")]
    [InlineData("hashed.htm")]
    [InlineData("hashed.xhtml")]
    public async Task Html_htm_and_xhtml_pages_get_the_hash_of_each_inline_script(string name)
    {
        // Given a page with one inline script present when the engine started
        var hash = "'sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(InlineScript))) + "'";

        // When it is served
        var response = await _client.GetAsync("/app/" + name);

        // Then script-src is self plus that hash
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain($"script-src 'self' {hash};");
    }

    [Fact]
    public void The_overlap_wrapper_is_ordinal_here_and_case_insensitive_on_a_case_insensitive_operating_system()
    {
        // Given a ui folder that names the engine root in another case
        var type = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.StaticEditor")!;
        var upper = _root.ToUpperInvariant();
        var state = Path.Combine(_root, ".reelbolt");
        var wrapper = type.GetMethod("RefuseOverlap", [typeof(string), typeof(string), typeof(string)])!;
        var simulated = type.GetMethod("RefuseOverlap", [typeof(string), typeof(string), typeof(string), typeof(bool)])!;

        // Then the real wrapper follows this operating system, and a simulated case-insensitive one refuses
        var real = () => wrapper.Invoke(null, [upper, _root, state]);
        if (OperatingSystem.IsLinux())
        {
            real.Should().NotThrow();
        }

        var sensitive = () => simulated.Invoke(null, [upper, _root, state, false]);
        if (OperatingSystem.IsWindows())
        {
            sensitive.Should().Throw<System.Reflection.TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
        }
        else
        {
            sensitive.Should().NotThrow();
        }

        var insensitive = () => simulated.Invoke(null, [upper, _root, state, true]);
        insensitive.Should().Throw<System.Reflection.TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
    }

    [Theory]
    [InlineData("POST", false, false, 401)]
    [InlineData("PUT", false, false, 401)]
    [InlineData("PATCH", false, false, 401)]
    [InlineData("DELETE", false, false, 401)]
    [InlineData("GET", false, false, 401)]
    [InlineData("POST", true, false, 403)]
    [InlineData("PUT", true, false, 403)]
    [InlineData("PATCH", true, false, 403)]
    [InlineData("DELETE", true, false, 403)]
    [InlineData("POST", true, true, 405)]
    [InlineData("PUT", true, true, 405)]
    [InlineData("PATCH", true, true, 405)]
    [InlineData("DELETE", true, true, 405)]
    public async Task Write_methods_on_a_static_path_answer_per_gate_and_always_carry_both_headers(string method, bool cookie, bool sameOriginJson, int expected)
    {
        // Given a write method with or without the cookie and the same-origin JSON proof
        var cookieLine = cookie ? $"Cookie: {Cookie}\r\n" : string.Empty;
        var proof = sameOriginJson ? $"Origin: http://127.0.0.1:{Port}\r\nContent-Type: application/json\r\n" : string.Empty;

        // When it is sent to a static path
        var (status, head) = await Raw($"{method} /app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n{cookieLine}{proof}Content-Length: 0\r\nConnection: close\r\n\r\n");

        // Then the gate or the static handler answers, and either way both headers are present
        status.Should().Be(expected);
        head.Should().Contain("Content-Security-Policy: ").And.Contain("script-src 'self'");
        head.Should().Contain("X-Content-Type-Options: nosniff");
        if (expected == 405)
        {
            head.Should().Contain("Allow: GET, HEAD");
        }
    }

    [Fact]
    public async Task Files_that_cannot_render_carry_nosniff_and_no_csp_requirement()
    {
        // When a script and a text file are served
        var script = await _client.GetAsync("/app/sw.js");
        var text = await _client.GetAsync("/app/notes.txt");

        // Then both carry nosniff
        script.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
        text.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    [Fact]
    public async Task The_app_root_redirect_keeps_the_query()
    {
        // When asking for /app with a query
        var response = await _client.GetAsync("/app?project=p1&timeline=t1");

        // Then the 308 points at /app/ with the same query
        response.StatusCode.Should().Be(HttpStatusCode.PermanentRedirect);
        response.Headers.Location!.OriginalString.Should().Be("/app/?project=p1&timeline=t1");
    }

    [Theory]
    [InlineData("été", "/app/%C3%A9t%C3%A9/")]
    [InlineData("sp ace", "/app/sp%20ace/")]
    public async Task The_redirect_location_is_percent_encoded_and_never_a_server_error(string folder, string expected)
    {
        // Given a folder whose name is not plain ASCII
        Directory.CreateDirectory(Path.Combine(_ui, folder));

        // When asking for it without the trailing slash
        var (status, head) = await Raw($"GET /app/{Uri.EscapeDataString(folder)} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then the 308 carries an ASCII-only encoded Location
        status.Should().Be(308);
        var location = head.Split("\r\n").Single(line => line.StartsWith("Location:", StringComparison.OrdinalIgnoreCase))["Location:".Length..].Trim();
        location.Should().Be(expected);
        location.All(c => c is >= ' ' and < '\u007f').Should().BeTrue();
    }

    [LinuxOnlyFact]
    public async Task A_control_character_in_a_folder_name_is_percent_encoded_in_the_redirect()
    {
        // Given a folder whose name holds a control character
        Directory.CreateDirectory(Path.Combine(_ui, "a\u0001b"));

        // When asking for it without the trailing slash
        var (status, head) = await Raw($"GET /app/{Uri.EscapeDataString("a\u0001b")} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then the 308 carries an ASCII-only encoded Location
        status.Should().Be(308);
        head.Split("\r\n").Single(line => line.StartsWith("Location:", StringComparison.OrdinalIgnoreCase))["Location:".Length..].Trim().Should().Be("/app/a%01b/");
    }

    [Fact]
    public async Task A_raw_non_ascii_query_on_a_redirect_is_not_a_server_error()
    {
        // Given a folder
        Directory.CreateDirectory(Path.Combine(_ui, "dir"));

        // When the query carries raw UTF-8 bytes
        var (status, head) = await Raw($"GET /app/dir?q=é HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then it is never a 500 and any Location is ASCII only
        status.Should().NotBe(500);
        head.Split("\r\n").Where(line => line.StartsWith("Location:", StringComparison.OrdinalIgnoreCase))
            .All(line => line.All(c => c is >= ' ' and < '\u007f')).Should().BeTrue();
    }

    [Fact]
    public async Task A_served_file_with_more_than_one_hard_link_is_refused()
    {
        // Given a file in the export that is also a hard link to a file outside it
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var linked = Path.Combine(_ui, "linked.txt");
        HardLink(Path.Combine(_outside, "secret.txt"), linked).Should().BeTrue();

        // When the linked file and an ordinary file are served
        var refused = await _client.GetAsync("/app/linked.txt");
        var served = await _client.GetAsync("/app/notes.txt");

        // Then only the ordinary file is served
        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain("outside-secret");
        served.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public void The_overlap_check_compares_case_insensitively_where_the_volume_does()
    {
        // Given a ui folder that names the engine root in another case
        var type = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.StaticEditor")!;
        var refuse = type.GetMethod("RefuseOverlap", [typeof(string), typeof(string), typeof(string), typeof(StringComparison)])!;
        var upper = _root.ToUpperInvariant();
        var state = Path.Combine(_root, ".reelbolt");

        // Then a case-insensitive comparison refuses it and a case-sensitive one does not
        var insensitive = () => refuse.Invoke(null, [upper, _root, state, StringComparison.OrdinalIgnoreCase]);
        insensitive.Should().Throw<System.Reflection.TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
        var sensitive = () => refuse.Invoke(null, [upper, _root, state, StringComparison.Ordinal]);
        if (OperatingSystem.IsWindows())
        {
            sensitive.Should().Throw<System.Reflection.TargetInvocationException>().WithInnerException<UiDirectoryOverlapsEngineException>();
        }
        else
        {
            sensitive.Should().NotThrow();
        }
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    [InlineData("PROPFIND")]
    [InlineData("PURGE")]
    [InlineData("TRACE")]
    [InlineData("LINK")]
    public async Task Every_non_safe_method_needs_the_same_origin_proof(string method)
    {
        // When a cookie-authenticated request with that method carries no origin
        var (status, _) = await Raw($"{method} /app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        // Then it is refused before it reaches any route
        status.Should().Be(403, method);
    }

    [Fact]
    public async Task Options_is_a_safe_method_and_passes_the_origin_gate()
    {
        // When OPTIONS is sent without an origin
        var (status, _) = await Raw($"OPTIONS /app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nCookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then it is not refused as a forbidden origin
        status.Should().NotBe(403);
    }

    [Theory]
    [InlineData("GET /app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{0}\r\nHost: evil.example\r\n")]
    [InlineData("GET /app/sw.js HTTP/1.1\r\nHost: evil.example\r\nHost: 127.0.0.1:{0}\r\n")]
    [InlineData("GET /app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{0}\r\nHost: 127.0.0.1:{0}\r\n")]
    public async Task A_duplicated_host_is_refused_with_exactly_400_by_the_kestrel_parser_and_never_served(string requestHead)
    {
        // When the request is sent raw
        var (status, head) = await Raw(string.Format(requestHead, Port) + $"Cookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then Kestrel's parser refuses it with exactly 400, never a served file
        status.Should().Be(400);
        head.Should().NotContain("Content-Security-Policy");
    }

    [Theory]
    [InlineData("GET http://evil.example/app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{0}\r\n")]
    [InlineData("GET http://evil.example:{0}/app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{0}\r\n")]
    [InlineData("GET http://127.0.0.1:{0}/app/sw.js HTTP/1.1\r\nHost: evil.example\r\n")]
    [InlineData("GET http://127.0.0.1:{0}/app/sw.js HTTP/1.1\r\nHost: 127.0.0.1:{0}\r\n")]
    [InlineData("GET http://localhost:{0}/app/sw.js HTTP/1.1\r\nHost: localhost:{0}\r\n")]
    public async Task An_absolute_form_request_line_is_always_421(string requestHead)
    {
        // When the request is sent raw
        var (status, _) = await Raw(string.Format(requestHead, Port) + $"Cookie: {Cookie}\r\nConnection: close\r\n\r\n");

        // Then the answer is 421
        status.Should().Be(421);
    }

    private static bool HardLink(string existing, string link)
    {
        using var process = Process.Start(new ProcessStartInfo("ln", ["--", existing, link]) { RedirectStandardError = true })!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    private async Task<(int Status, string Head)> Raw(string text)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var all = await reader.ReadToEndAsync();
        var head = all.Split("\r\n\r\n", 2)[0];
        return (int.Parse(all.Split(' ', 3)[1]), head);
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
