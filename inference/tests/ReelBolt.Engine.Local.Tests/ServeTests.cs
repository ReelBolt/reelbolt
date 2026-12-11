using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Engine.Host.Local;
using ReelBolt.Engine.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class ServeTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-serve-" + Guid.NewGuid().ToString("N"));
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        await File.WriteAllTextAsync(Path.Combine(_root, "trip", "clip.mp4"), "0123456789");
        _server = await LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None);
        _client = new HttpClient { BaseAddress = new Uri(_server.Handshake.Url) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Listener_is_bound_to_loopback_only()
    {
        // Given the running server
        var uri = new Uri(_server.Handshake.Url);

        // Then the handshake names 127.0.0.1 and the port refuses a non-loopback address
        uri.Host.Should().Be("127.0.0.1");
        _server.Handshake.Url.Should().Be($"http://127.0.0.1:{uri.Port}");
        var external = Dns.GetHostEntry(Dns.GetHostName()).AddressList
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (external is not null)
        {
            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            var connect = async () => await socket.ConnectAsync(new IPEndPoint(external, uri.Port));
            await connect.Should().ThrowAsync<SocketException>();
        }

        var any = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
            .Where(l => l.Port == uri.Port).ToList();
        any.Should().ContainSingle().Which.Address.Should().Be(IPAddress.Loopback);
    }

    [Fact]
    public async Task Requests_without_or_with_a_wrong_token_are_unauthorized()
    {
        // Given clients with no token and with a wrong one
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };
        using var wrong = new HttpClient { BaseAddress = _client.BaseAddress };
        wrong.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "nope");

        // Then both get 401 with the code
        foreach (var client in new[] { anonymous, wrong })
        {
            var response = await client.GetAsync("/api/public/v1/projects");
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            await AssertErrorAsync(response, "unauthorized");
        }
    }

    [Fact]
    public async Task Cookie_is_not_accepted()
    {
        // Given a request carrying only a cookie with the valid token
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/projects");
        request.Headers.Add("Cookie", $"rb_engine={_server.Handshake.Token}");
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };

        // Then it is unauthorized
        var response = await anonymous.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await AssertErrorAsync(response, "unauthorized");
    }

    [Fact]
    public async Task Openapi_needs_no_token_and_proves_identity_only_for_a_challenge()
    {
        // Given a client without a token
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };

        // When reading the document without a challenge
        var plain = await anonymous.GetAsync("/api/public/v1/openapi.json");

        // Then it is 200 with the version and no marker
        plain.StatusCode.Should().Be(HttpStatusCode.OK);
        plain.Headers.Contains("X-ReelBolt-Engine").Should().BeFalse();
        plain.Headers.GetValues("X-ReelBolt-Engine-Version").Should().ContainSingle().Which.Should().Be(EngineVersion.Current);

        // And two nonces give different markers, each the HMAC of the nonce keyed with the token
        var markers = new List<string>();
        foreach (var nonce in new[] { "Zm9vYmFyLV8wQUJDREVGR0g", "another_nonce-1234567890" })
        {
            var response = await GetWithChallengeAsync(anonymous, nonce);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var marker = response.Headers.GetValues("X-ReelBolt-Engine").Should().ContainSingle().Which;
            marker.Should().Be(Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(_server.Handshake.Token), System.Text.Encoding.UTF8.GetBytes(nonce))).ToLowerInvariant());
            marker.Should().NotContain(_server.Handshake.Token);
            response.Headers.GetValues("X-ReelBolt-Engine-Version").Should().ContainSingle().Which.Should().Be(EngineVersion.Current);
            markers.Add(marker);
        }

        markers.Distinct().Should().HaveCount(2);

        // And malformed challenges get the document without any marker
        foreach (var bad in new[] { "bad nonce-0123456789abcdef", "a.b-0123456789abcdefghijk", "a+b-0123456789abcdefghijk", "", new string('a', 21), new string('a', 129) })
        {
            var response = await GetWithChallengeAsync(anonymous, bad);
            response.StatusCode.Should().Be(HttpStatusCode.OK, bad);
            response.Headers.Contains("X-ReelBolt-Engine").Should().BeFalse(bad);
        }

        using var twice = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/openapi.json");
        twice.Headers.TryAddWithoutValidation("X-ReelBolt-Challenge", [new string('a', 30), new string('b', 30)]);
        var duplicated = await anonymous.SendAsync(twice);
        duplicated.StatusCode.Should().Be(HttpStatusCode.OK);
        duplicated.Headers.Contains("X-ReelBolt-Engine").Should().BeFalse();

        // And the shortest and the longest accepted nonces get a marker
        (await GetWithChallengeAsync(anonymous, new string('a', 22))).Headers.Contains("X-ReelBolt-Engine").Should().BeTrue();
        (await GetWithChallengeAsync(anonymous, new string('a', 128))).Headers.Contains("X-ReelBolt-Engine").Should().BeTrue();

        // And every other route still needs the token and carries no marker, and a foreign Host is still refused
        foreach (var path in new[] { "/api/public/v1/projects", "/api/public/v1/openapi.json/", "/api/public/v1/OPENAPI.JSON", "/api/public/v1/runs" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-ReelBolt-Challenge", new string('a', 30));
            var response = await anonymous.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
            response.Headers.Contains("X-ReelBolt-Engine").Should().BeFalse(path);
            response.Headers.Contains("X-ReelBolt-Engine-Version").Should().BeFalse(path);
        }

        using var foreign = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/openapi.json");
        foreign.Headers.Host = "evil.example";
        foreign.Headers.Add("X-ReelBolt-Challenge", new string('a', 30));
        var refused = await anonymous.SendAsync(foreign);
        refused.StatusCode.Should().Be((HttpStatusCode)421);
        refused.Headers.Contains("X-ReelBolt-Engine").Should().BeFalse();
    }

    [Fact]
    public async Task Version_command_prints_the_header_value()
    {
        // When running the version command in the host
        var (output, code) = await RunHostAsync("version");

        // Then it prints exactly the engine version
        code.Should().Be(0);
        output.Trim().Should().Be(EngineVersion.Current);
    }

    [Fact]
    public async Task Foreign_host_header_is_refused()
    {
        // Given a request whose Host header names another site
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/projects");
        request.Headers.Host = "evil.example";

        // Then the engine answers 421
        var refused = await _client.SendAsync(request);
        refused.StatusCode.Should().Be((HttpStatusCode)421);
        await AssertErrorAsync(refused, "misdirected_request");

        using var localhost = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/projects");
        localhost.Headers.Host = "localhost:" + new Uri(_server.Handshake.Url).Port;
        (await _client.SendAsync(localhost)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Handshake_file_matches_the_handshake_and_is_private()
    {
        // Given the written handshake file
        var path = Path.Combine(_root, ".reelbolt", "engine.json");
        var written = JsonSerializer.Deserialize<EngineHandshake>(await File.ReadAllTextAsync(path), LocalEngineServer.HandshakeJson);

        // Then it equals the printed handshake and has mode 600
        written.Should().Be(_server.Handshake);
        _server.Handshake.Token.Length.Should().Be(43);
        _server.Handshake.Pid.Should().Be(Environment.ProcessId);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).Should().Be((UnixFileMode)Convert.ToInt32("600", 8));
            File.GetUnixFileMode(Path.Combine(_root, ".reelbolt")).Should().Be((UnixFileMode)Convert.ToInt32("700", 8));
        }
    }

    [Fact]
    public async Task Projects_and_files_are_served_with_hosted_shapes()
    {
        // When listing projects, files and one file
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString();
        var files = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
        var fileId = files.GetProperty("data")[0].GetProperty("id").GetString();
        var file = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files/{fileId}")).RootElement;

        // Then the shapes carry the hosted field names
        projects.GetProperty("data")[0].GetProperty("name").GetString().Should().Be("trip");
        file.GetProperty("path").GetString().Should().Be("clip.mp4");
        file.GetProperty("sizeBytes").GetInt64().Should().Be(10);
        file.GetProperty("status").GetString().Should().Be("ready");
        files.TryGetProperty("nextCursor", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Creating_a_project_makes_the_folder_and_validates_the_name()
    {
        // When creating a project
        var created = await _client.PostAsJsonAsync("/api/public/v1/projects", new { name = "Fresh" });

        // Then the folder exists
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        Directory.Exists(Path.Combine(_root, "Fresh")).Should().BeTrue();

        // And bad names are refused with 400 invalid_request
        var invalid = new[]
        {
            "a/b", "..", "...", ".hidden", "", new string('x', 201), "CON", "nul", "Com1.txt", "lpt9", "bad.", "COM0", "lpt0.txt", "CONIN$", "COM¹",
            "a<b", "a>b", "a|b", "a?b", "a*b", "a:b", "a\"b",
        };
        var devices = new[] { "CON", "PRN", "AUX", "NUL" }
            .Concat(Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" }))
            .ToArray();
        invalid = invalid
            .Concat(devices.SelectMany(d => new[] { d, d.ToLowerInvariant(), d + ".txt", d.ToLowerInvariant() + ".mkv", d + " ", d + "." }))
            .Concat(["CONIN$", "CONOUT$", "conout$.txt", "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "lpt³.txt", "a\u0001b", "ends."])
            .ToArray();
        var foldersBefore = Directory.GetDirectories(_root).Order().ToArray();
        foreach (var bad in invalid)
        {
            var response = await _client.PostAsJsonAsync("/api/public/v1/projects", new { name = bad });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, bad);
            await AssertErrorAsync(response, "invalid_request");
            Directory.GetDirectories(_root).Order().Should().Equal(foldersBefore, bad);
        }

        var duplicate = await _client.PostAsJsonAsync("/api/public/v1/projects", new { name = "trip" });
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertErrorAsync(duplicate, "conflict");
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("COM\u00b9")]
    [InlineData("lpt0.txt")]
    [InlineData("bad.")]
    public async Task The_name_rule_runs_before_any_folder_is_touched(string name)
    {
        // Given an entry that already holds the refused name
        var occupied = Path.Combine(_root, name);
        Directory.CreateDirectory(occupied);
        var marker = Path.Combine(occupied, "keep.txt");
        await File.WriteAllTextAsync(marker, "keep");
        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().ToArray();

        // When creating a project with that name
        var response = await _client.PostAsJsonAsync("/api/public/v1/projects", new { name });

        // Then the name is refused as invalid, not as a conflict, and nothing on disk changed
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertErrorAsync(response, "invalid_request");
        Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order().Should().Equal(before);
        File.ReadAllText(marker).Should().Be("keep");
    }

    [Fact]
    public async Task Content_supports_range_and_is_an_attachment()
    {
        // Given the indexed file
        var (projectId, fileId) = await FirstFileAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/public/v1/projects/{projectId}/files/{fileId}/content");
        request.Headers.Range = new RangeHeaderValue(2, 4);

        // When requesting a range
        var response = await _client.SendAsync(request);

        // Then only that slice returns, as an attachment with nosniff
        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsStringAsync()).Should().Be("234");
        response.Content.Headers.ContentRange!.ToString().Should().Be("bytes 2-4/10");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle("nosniff");
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../outside.txt")]
    [InlineData("%2e%2e/outside.txt")]
    [InlineData("/etc/passwd")]
    public async Task Content_refuses_traversal_in_a_stored_path(string relPath)
    {
        // Given a row whose stored relative path escapes the project
        await File.WriteAllTextAsync(Path.Combine(_root, "outside.txt"), "secret");
        var (projectId, fileId) = await InsertRowAsync(relPath);

        // When requesting its content
        var response = await _client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content");

        // Then it is refused
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(response, "not_found");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("secret");
    }

    [Fact]
    public async Task Content_refuses_a_project_whose_stored_path_is_outside_the_root()
    {
        // Given a project row pointing at a folder outside the root
        var elsewhere = Path.Combine(Path.GetTempPath(), "reelbolt-elsewhere-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(elsewhere);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(elsewhere, "a.txt"), "secret");
            var store = new LocalStore(_root);
            var project = store.UpsertProject("stray", elsewhere);
            var fileId = Guid.NewGuid();
            store.InsertFile(new FileRecord(fileId, project.Id, "a.txt", 6, 0, "00", "other", null, "indexed", DateTimeOffset.UtcNow));

            // When requesting its content
            var response = await _client.GetAsync($"/api/public/v1/projects/{project.Id}/files/{fileId}/content");

            // Then it is refused with the named code
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await AssertErrorAsync(response, "path_outside_project");
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [SymlinkFact]
    public async Task Opening_refuses_a_link_that_leaves_the_project_even_if_the_check_was_skipped()
    {
        // Given a link inside the project to a file outside it
        var outside = Path.Combine(_root, "outside.txt");
        await File.WriteAllTextAsync(outside, "secret");
        var link = Path.Combine(_root, "trip", "link.mp4");
        File.CreateSymbolicLink(link, outside);

        // When opening it through the post-open guard
        using var stream = PathGuard.OpenRead(Path.Combine(_root, "trip"), link);

        // Then nothing is returned
        stream.Should().BeNull();
        using var inside = PathGuard.OpenRead(Path.Combine(_root, "trip"), Path.Combine(_root, "trip", "clip.mp4"));
        inside.Should().NotBeNull();
    }

    [Fact]
    public async Task A_failing_project_scan_is_reported_and_does_not_stop_the_server()
    {
        // Given a project folder that cannot be read
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var errors = new StringWriter();
        var healthyRoot = Path.Combine(Path.GetTempPath(), "reelbolt-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(healthyRoot);
            Directory.CreateDirectory(Path.Combine(healthyRoot, "good"));
            Directory.CreateDirectory(Path.Combine(healthyRoot, "locked"));
            File.SetUnixFileMode(Path.Combine(healthyRoot, "locked"), UnixFileMode.None);

            // When starting a server over that root
            await using var other = await LocalEngineServer.StartAsync(healthyRoot, 0, new StubProbe(), CancellationToken.None, errors);
            using var client = new HttpClient { BaseAddress = new Uri(other.Handshake.Url) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.Handshake.Token);
            var projects = JsonDocument.Parse(await client.GetStringAsync("/api/public/v1/projects")).RootElement;

            // Then the failure names the project and code, and the healthy project is served
            errors.ToString().Trim().Should().Be("scan failed: project=locked code=SCAN_FAILED");
            projects.GetProperty("data").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Contain("good");
        }
        finally
        {
            File.SetUnixFileMode(Path.Combine(healthyRoot, "locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            SqliteConnection.ClearAllPools();
            Directory.Delete(healthyRoot, recursive: true);
        }
    }

    [Fact]
    public void Challenge_response_matches_the_fixed_vector()
    {
        // Given the vector computed independently
        var answer = EngineVersion.Respond(string.Concat("engine-token-", "for-vector"), "nonce-vector-0123456789abcdefghijklmnopq");

        // Then the answer is exactly the known HMAC
        answer.Should().Be("d4c79624cca9f8fe7ef7a6d735563ad406fd9a3d87398288ec9f36ba1e811d5f");
    }

    [Fact]
    public async Task A_cli_style_nonce_gets_the_right_answer_from_the_live_server()
    {
        // Given a base64url nonce from 32 random bytes
        var nonce = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var anonymous = new HttpClient { BaseAddress = _client.BaseAddress };

        // When asking the live server
        var response = await GetWithChallengeAsync(anonymous, nonce);

        // Then the marker is the HMAC of that nonce keyed with the token
        nonce.Length.Should().Be(43);
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(_server.Handshake.Token), System.Text.Encoding.UTF8.GetBytes(nonce)));
        response.Headers.GetValues("X-ReelBolt-Engine").Should().ContainSingle().Which.Should().Be(expected);
    }

    [FifoFact]
    public async Task Content_refuses_a_fifo_without_opening_it()
    {
        // Given an indexed row whose file is now a FIFO
        var pipe = Path.Combine(_root, "trip", "pipe.mp4");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", pipe))
        {
            await mkfifo.WaitForExitAsync();
        }

        var (projectId, fileId) = await InsertRowAsync("pipe.mp4");

        // When requesting its content
        var response = await WithDeadlineAsync(
            () => _client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content"),
            "Requesting FIFO content");

        // Then it is refused with the named code
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertErrorAsync(response, "not_regular_file");
    }

    [FifoFact]
    public async Task A_fifo_in_a_project_is_skipped_and_does_not_block_the_scan()
    {
        // Given a project folder holding a FIFO next to a regular file
        var fifoRoot = Path.Combine(Path.GetTempPath(), "reelbolt-fifo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(fifoRoot, "p"));
        await File.WriteAllTextAsync(Path.Combine(fifoRoot, "p", "ok.mp4"), "data");
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", Path.Combine(fifoRoot, "p", "pipe.mp4")))
        {
            await mkfifo.WaitForExitAsync();
        }

        var errors = new StringWriter();
        try
        {
            // When serving it
            var outcome = await WithDeadlineAsync(
                async () =>
                {
                    await using var other = await LocalEngineServer.StartAsync(fifoRoot, 0, new StubProbe(), CancellationToken.None, errors);
                    using var client = new HttpClient { BaseAddress = new Uri(other.Handshake.Url) };
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", other.Handshake.Token);
                    var projects = JsonDocument.Parse(await client.GetStringAsync("/api/public/v1/projects")).RootElement;
                    var projectId = projects.GetProperty("data")[0].GetProperty("id").GetString();
                    var files = JsonDocument.Parse(await client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
                    return files.GetProperty("data").EnumerateArray().Select(f => f.GetProperty("path").GetString()).ToList();
                },
                "Starting the engine over a FIFO");

            // Then only the regular file is listed and the skip is logged
            outcome.Should().Equal("ok.mp4");
            errors.ToString().Trim().Should().Be("scan skipped: project=p path=pipe.mp4 code=NOT_REGULAR_FILE");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fifoRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Every_operation_in_the_openapi_document_is_routed()
    {
        // Given the served document and a real project and file
        var (projectId, fileId) = await FirstFileAsync();
        var document = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/openapi.json")).RootElement;

        // When requesting each documented operation with a valid token
        foreach (var path in document.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject())
            {
                var url = path.Name.Replace("{projectId}", projectId).Replace("{fileId}", fileId)
                    .Replace("{timelineId}", Guid.NewGuid().ToString()).Replace("{executionId}", Guid.NewGuid().ToString()).Replace("{itemId}", "x");
                using var request = new HttpRequestMessage(new HttpMethod(operation.Name.ToUpperInvariant()), url);
                if (operation.Name == "post")
                {
                    request.Content = JsonContent.Create(new { name = "" });
                }

                var response = await _client.SendAsync(request);

                // Then it is not answered by the unrouted fallback
                var body = await response.Content.ReadAsStringAsync();
                body.Should().NotContain("not_available_locally", operation.Value.GetProperty("operationId").GetString());
                ((int)response.StatusCode).Should().BeLessThan(500);
            }
        }
    }

    [Fact]
    public async Task Cancelling_the_serve_command_removes_the_handshake_file()
    {
        // Given a serve command running on its own root
        var root = Path.Combine(Path.GetTempPath(), "reelbolt-stop-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        var output = new StringWriter();
        var run = ServeCommand.RunAsync(["--root", root, "--port", "0"], output, stop.Token);
        var handshake = Path.Combine(root, ".reelbolt", "engine.json");
        await WaitForAsync(() => File.Exists(handshake) && output.ToString().Length > 0);

        // When the shutdown token fires
        stop.Cancel();

        // Then it exits 0 and the file is gone
        (await run).Should().Be(0);
        File.Exists(handshake).Should().BeFalse();
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Sigterm_stops_the_process_and_removes_the_handshake_file()
    {
        // Given a real engine process
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "reelbolt-sigterm-" + Guid.NewGuid().ToString("N"));
        using var process = StartHost("serve", "--root", root, "--port", "0");
        var line = await process.StandardOutput.ReadLineAsync();
        var handshake = JsonSerializer.Deserialize<EngineHandshake>(line!, LocalEngineServer.HandshakeJson)!;
        var file = Path.Combine(root, ".reelbolt", "engine.json");
        File.Exists(file).Should().BeTrue();

        // When it receives SIGTERM
        using var kill = System.Diagnostics.Process.Start("kill", ["-TERM", handshake.Pid.ToString()])!;
        await kill.WaitForExitAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(timeout.Token);

        // Then it exited cleanly and the file is gone
        process.ExitCode.Should().Be(0);
        File.Exists(file).Should().BeFalse();
        Directory.Delete(root, recursive: true);
    }

    [SymlinkFact]
    public async Task Content_refuses_a_file_swapped_for_an_escaping_symlink()
    {
        // Given an indexed file replaced by a symlink to a file outside the project
        var (projectId, fileId) = await FirstFileAsync();
        var outside = Path.Combine(_root, "outside.txt");
        await File.WriteAllTextAsync(outside, "secret");
        var clip = Path.Combine(_root, "trip", "clip.mp4");
        File.Delete(clip);
        File.CreateSymbolicLink(clip, outside);

        // When requesting its content
        var response = await _client.GetAsync($"/api/public/v1/projects/{projectId}/files/{fileId}/content");

        // Then it is refused
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("secret");
    }

    [Fact]
    public async Task Import_and_unknown_paths_are_not_available_locally()
    {
        // When calling the import route and an unserved public path
        var (projectId, _) = await FirstFileAsync();
        var import = await _client.PostAsJsonAsync($"/api/public/v1/projects/{projectId}/files/import", new { url = "http://x" });
        var other = await _client.GetAsync("/api/public/v1/runs");

        // Then both answer the named code
        import.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await import.Content.ReadAsStringAsync()).Should().Contain("not_available_locally");
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.Content.ReadAsStringAsync()).Should().Contain("not_available_locally");
    }

    [Fact]
    public async Task Oversized_bodies_are_refused()
    {
        // When posting more than one MiB
        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync("/api/public/v1/projects", new StringContent(new string('x', 1024 * 1024 + 10), System.Text.Encoding.UTF8, "application/json"));
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
        }

        // Then the engine refuses it with a 413, or closes the connection, and nothing was written
        response?.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        projects.GetProperty("data").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Openapi_lists_only_served_operations_that_exist_in_the_hosted_verbs()
    {
        // Given the served document
        var document = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/openapi.json")).RootElement;
        var served = document.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject().Select(op => (Method: op.Name.ToUpperInvariant(), Path: path.Name, Id: op.Value.GetProperty("operationId").GetString()!)))
            .ToList();

        // Then it matches the served list exactly
        served.Select(s => (s.Method, s.Path, s.Id)).Should().BeEquivalentTo(ServedOperations.All.Select(o => (o.Method, o.Path, o.OperationId)));

        // And every operation exists in the hosted verbs with the same method and path
        var verbs = File.ReadAllText(Path.Combine(RepoRoot(), "cli", "internal", "verbs", "verbs_gen.go"));
        foreach (var (method, path, id) in served)
        {
            verbs.Should().Contain($"Name: \"{id}\", Entity:");
            var line = verbs.Split('\n').Single(l => l.Contains($"Name: \"{id}\", Entity:"));
            line.Should().Contain($"Method: \"{method}\", Path: \"{path}\"");
        }
    }

    private static Task<HttpResponseMessage> GetWithChallengeAsync(HttpClient client, string nonce)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/openapi.json");
        request.Headers.TryAddWithoutValidation("X-ReelBolt-Challenge", nonce);
        return client.SendAsync(request);
    }

    private static async Task<T> WithDeadlineAsync<T>(Func<Task<T>> work, string what)
    {
        var task = Task.Run(work);
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) != task)
        {
            throw new Xunit.Sdk.XunitException($"{what} did not finish within 10 s; a blocked open on a FIFO is the likely cause.");
        }

        return await task;
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, string code)
    {
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        condition().Should().BeTrue();
    }

    private static System.Diagnostics.Process StartHost(params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reelbolt-engine.dll"));
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        return System.Diagnostics.Process.Start(info)!;
    }

    private static async Task<(string Output, int ExitCode)> RunHostAsync(params string[] args)
    {
        using var process = StartHost(args);
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (output, process.ExitCode);
    }

    private async Task<(string ProjectId, string FileId)> FirstFileAsync()
    {
        var projects = JsonDocument.Parse(await _client.GetStringAsync("/api/public/v1/projects")).RootElement;
        var projectId = projects.GetProperty("data").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "trip").GetProperty("id").GetString()!;
        var files = JsonDocument.Parse(await _client.GetStringAsync($"/api/public/v1/projects/{projectId}/files")).RootElement;
        return (projectId, files.GetProperty("data")[0].GetProperty("id").GetString()!);
    }

    private async Task<(string ProjectId, string FileId)> InsertRowAsync(string relPath)
    {
        var (projectId, _) = await FirstFileAsync();
        var fileId = Guid.NewGuid();
        new LocalStore(_root).InsertFile(new FileRecord(fileId, Guid.Parse(projectId), relPath, 6, 0, "00", "other", null, "indexed", DateTimeOffset.UtcNow));
        return (projectId, fileId.ToString());
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "cli", "internal", "verbs", "verbs_gen.go")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}
