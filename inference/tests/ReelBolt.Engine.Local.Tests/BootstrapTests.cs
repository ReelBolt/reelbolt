using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class BootstrapTests : IAsyncLifetime
{
    private const string MintPath = "/api/public/v1/ui/bootstrap-code";
    private const string DefaultNext = "/app/editor/local/";
    private const string CookieName = "reelbolt_engine_token";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "reelbolt-boot-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClock _clock = new();
    private readonly CapturingLogs _logs = new();
    private readonly StringWriter _errors = new();
    private string _root = null!;
    private string _ui = null!;
    private LocalEngineServer _server = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _root = Path.Combine(_base, "root");
        _ui = Path.Combine(_base, "export");
        Directory.CreateDirectory(Path.Combine(_root, "trip"));
        Directory.CreateDirectory(_ui);
        await File.WriteAllTextAsync(Path.Combine(_ui, "index.html"), "<html></html>");
        _server = await Start(_ui, null);
        _client = NewClient(_server);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_base, recursive: true);
    }

    private static HttpClient NewClient(LocalEngineServer server) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(server.Handshake.Url) };

    private Task<LocalEngineServer> Start(string? ui, TimeSpan? ttl) =>
        LocalEngineServer.StartAsync(_root, 0, new StubProbe(), CancellationToken.None, _errors, null, null, ui, new UiBootstrapOptions(_clock, ttl, _logs));

    private int Port => new Uri(_server.Handshake.Url).Port;

    private async Task<string> Mint()
    {
        var response = await MintResponse();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("code").GetString()!;
    }

    private Task<HttpResponseMessage> MintResponse()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, MintPath);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        return _client.SendAsync(request);
    }

    private Task<HttpResponseMessage> Boot(string? code, string? next = null, string? fetchSite = null)
    {
        var query = new List<string>();
        if (code is not null)
        {
            query.Add("code=" + code);
        }

        if (next is not null)
        {
            query.Add("next=" + next);
        }

        var request = new HttpRequestMessage(HttpMethod.Get, "/app/bootstrap" + (query.Count == 0 ? string.Empty : "?" + string.Join('&', query)));
        if (fetchSite is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", fetchSite);
        }

        return _client.SendAsync(request);
    }

    private static async Task<string> Flat(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("code").GetString()!;
    }

    [Fact]
    public async Task Mint_answers_a_43_character_code_with_a_ten_second_lifetime_and_no_store()
    {
        // When the bearer token mints a code
        var response = await MintResponse();

        // Then the answer carries a 32-byte base64url code, the lifetime and no-store
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var code = body.RootElement.GetProperty("code").GetString()!;
        code.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        body.RootElement.GetProperty("expiresInSeconds").GetInt32().Should().Be(10);
        body.EnumerateObjectCount().Should().Be(2);
    }

    [Fact]
    public async Task Two_mints_never_repeat_a_code()
    {
        // When two codes are minted
        var first = await Mint();
        var second = await Mint();

        // Then they differ
        first.Should().NotBe(second);
    }

    [Fact]
    public async Task Mint_refuses_no_auth_a_cookie_only_request_and_a_wrong_bearer()
    {
        // Given the UI cookie the engine issues
        var cookie = $"{CookieName}={_server.UiCookieValue}";

        // When the mint is called without credentials, with only the cookie, and with a wrong bearer
        var none = await _client.PostAsync(MintPath, null);
        var cookieOnly = new HttpRequestMessage(HttpMethod.Post, MintPath);
        cookieOnly.Headers.Add("Cookie", cookie);
        var wrong = new HttpRequestMessage(HttpMethod.Post, MintPath);
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nope");

        // Then all three are 401
        none.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _client.SendAsync(cookieOnly)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _client.SendAsync(wrong)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_cookie_bearing_cross_origin_post_to_the_mint_is_refused()
    {
        // Given a page on another origin that makes the browser send the cookie
        var request = new HttpRequestMessage(HttpMethod.Post, MintPath) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add("Cookie", $"{CookieName}={_server.UiCookieValue}");
        request.Headers.Add("Origin", "http://evil.example");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");

        // When it posts
        var response = await _client.SendAsync(request);

        // Then no code is minted
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("\"code\":\"" + new string('A', 1)).And.NotContain("expiresInSeconds");
    }

    [Fact]
    public async Task Mint_is_not_listed_in_the_openapi_document()
    {
        // When the public document is read
        var text = await _client.GetStringAsync("/api/public/v1/openapi.json");

        // Then the local-only route is absent
        text.Should().NotContain("bootstrap").And.NotContain("/ui/");
    }

    [Fact]
    public async Task Without_ui_the_mint_is_the_unserved_404_and_the_bootstrap_route_is_404()
    {
        // Given an engine started without --ui
        var other = Path.Combine(_base, "root2");
        Directory.CreateDirectory(other);
        await using var plain = await LocalEngineServer.StartAsync(other, 0, new StubProbe(), CancellationToken.None, new StringWriter(), null, null, null, new UiBootstrapOptions(_clock));
        using var client = NewClient(plain);

        // When both routes are called
        var mint = new HttpRequestMessage(HttpMethod.Post, MintPath);
        mint.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plain.Handshake.Token);
        var minted = await client.SendAsync(mint);
        var boot = await client.GetAsync("/app/bootstrap?code=" + new string('a', 43));

        // Then both answer 404
        minted.StatusCode.Should().Be(HttpStatusCode.NotFound);
        boot.StatusCode.Should().Be(HttpStatusCode.NotFound);
        boot.Headers.Contains("Set-Cookie").Should().BeFalse();
    }

    [Fact]
    public async Task A_valid_code_sets_the_exact_cookie_and_redirects_to_the_default_editor()
    {
        // Given a minted code
        var code = await Mint();

        // When it is redeemed
        var response = await Boot(code);

        // Then the cookie, redirect and headers are exactly as specified
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.GetValues("Set-Cookie").Single().Should().Be($"{CookieName}={_server.UiCookieValue}; Path=/; HttpOnly; SameSite=Strict");
        response.Headers.Location!.OriginalString.Should().Be(DefaultNext);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        response.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("script-src 'self'");
        var carried = response.Headers.Concat(response.Content.Headers).SelectMany(h => h.Value).Append(response.Headers.Location.OriginalString);
        carried.Should().NotContain(value => value.Contains(code));
    }

    [Fact]
    public async Task The_cookie_from_a_redeemed_code_opens_the_editor_api()
    {
        // Given a redeemed code
        var response = await Boot(await Mint());
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        // When the cookie is presented
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/local/capabilities");
        request.Headers.Add("Cookie", cookie);

        // Then the editor API answers
        (await _client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_code_works_once_and_the_second_use_is_the_flat_refusal_without_cookie_or_redirect()
    {
        // Given a code used once
        var code = await Mint();
        (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);

        // When it is used again
        var second = await Boot(code);

        // Then it is refused flat
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Flat(second)).Should().Be("invalid_bootstrap_code");
        second.Headers.Contains("Set-Cookie").Should().BeFalse();
        second.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task A_code_is_valid_just_before_ten_seconds_and_refused_at_ten()
    {
        // Given two codes
        var early = await Mint();
        var late = await Mint();

        // When the clock moves to 9.9 s and the first is used, then to 10 s and the second
        _clock.Advance(TimeSpan.FromMilliseconds(9900));
        var first = await Boot(early);
        _clock.Advance(TimeSpan.FromMilliseconds(100));
        var second = await Boot(late);

        // Then the first worked and the second expired with the same flat answer
        first.StatusCode.Should().Be(HttpStatusCode.Found);
        second.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Flat(second)).Should().Be("invalid_bootstrap_code");
    }

    [Fact]
    public async Task The_lifetime_can_be_configured_down_but_never_up()
    {
        // Given engines asked for 3 s and for 60 s
        await using var shorter = await Start(_ui, TimeSpan.FromSeconds(3));
        await using var longer = await Start(_ui, TimeSpan.FromSeconds(60));

        // When each mints
        async Task<int> Seconds(LocalEngineServer server)
        {
            using var client = NewClient(server);
            var request = new HttpRequestMessage(HttpMethod.Post, MintPath);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.Handshake.Token);
            using var body = JsonDocument.Parse(await (await client.SendAsync(request)).Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("expiresInSeconds").GetInt32();
        }

        // Then 3 stays 3 and 60 is capped at 10
        (await Seconds(shorter)).Should().Be(3);
        (await Seconds(longer)).Should().Be(10);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("%00%00")]
    [InlineData("a b")]
    public async Task A_wrong_or_malformed_code_gets_the_same_flat_refusal(string code)
    {
        // Given a live code that is not the one presented
        _ = await Mint();

        // When the presented code is wrong or malformed
        var response = await Boot(code);

        // Then the refusal is the flat one
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Flat(response)).Should().Be("invalid_bootstrap_code");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().NotContain(code.Length > 0 ? code : "\u0001");
    }

    [Fact]
    public async Task Missing_oversized_and_duplicated_codes_are_the_same_flat_refusal_and_the_live_code_survives()
    {
        // Given a live code
        var live = await Mint();

        // When requests carry no code, a 129-character code, and two code parameters
        var missing = await Boot(null);
        var oversized = await Boot(new string('A', 129));
        var duplicated = await _client.GetAsync($"/app/bootstrap?code={live}&code={live}");

        // Then all are refused identically
        var bodies = new List<string>();
        foreach (var response in new[] { missing, oversized, duplicated })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            bodies.Add(await response.Content.ReadAsStringAsync());
        }

        bodies.Distinct().Should().HaveCount(1);
        (await Boot(live)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task Refusals_do_not_say_whether_the_code_was_wrong_reused_or_expired()
    {
        // Given a used code, an expired code and a wrong one
        var used = await Mint();
        await Boot(used);
        var expired = await Mint();
        _clock.Advance(TimeSpan.FromSeconds(11));

        // When each is presented
        var bodies = new[] { await Body(await Boot(used)), await Body(await Boot(expired)), await Body(await Boot(new string('Z', 43))) };

        // Then the bodies are byte-identical
        bodies.Distinct().Should().HaveCount(1);

        static async Task<string> Body(HttpResponseMessage response) => await response.Content.ReadAsStringAsync();
    }

    [Theory]
    [InlineData("/app/editor/local/?project=1")]
    [InlineData("/app/")]
    [InlineData("/app/a/b.html#frag")]
    public async Task A_valid_next_is_the_redirect_target(string next)
    {
        // When a code is redeemed with a relative next
        var response = await Boot(await Mint(), Uri.EscapeDataString(next));

        // Then the redirect is exactly that path
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        response.Headers.Location!.OriginalString.Should().Be(next);
    }

    [Theory]
    [InlineData("%2F%2Fevil.example%2Fapp%2F")]
    [InlineData("https%3A%2F%2Fevil.example%2Fapp%2F")]
    [InlineData("%2Fapp%2F%2Fevil.example")]
    [InlineData("%2Fapp")]
    [InlineData("%2Fappx%2F")]
    [InlineData("%2Fapi%2Fv1%2Flocal%2Fcapabilities")]
    [InlineData("app%2Feditor")]
    [InlineData("%2Fapp%2F..%2Fapi%2Fv1")]
    [InlineData("%2Fapp%2F%2e%2e%2Fx")]
    [InlineData("%2Fapp%2F%252e%252e%2Fx")]
    [InlineData("%2Fapp%2Fa%5Cb")]
    [InlineData("%2Fapp%2Fa%0d%0aSet-Cookie%3A%20x%3D1")]
    [InlineData("%2Fapp%2Fa%00b")]
    [InlineData("%2Fapp%2Fa%7Fb")]
    [InlineData("%2Fapp%2Fa%20b")]
    [InlineData("%2Fapp%2F%C3%A9")]
    [InlineData("%2Fapp%2Fx%2F..")]
    [InlineData("")]
    public async Task An_invalid_next_is_400_and_does_not_consume_the_code(string next)
    {
        // Given a live code
        var code = await Mint();

        // When it is presented with an unacceptable next
        var response = await Boot(code, next);

        // Then it is refused 400 with no cookie and the code still works
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Flat(response)).Should().Be("invalid_request");
        response.Headers.Contains("Set-Cookie").Should().BeFalse();
        response.Headers.Location.Should().BeNull();
        (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task A_next_longer_than_512_characters_is_400_and_exactly_512_is_accepted()
    {
        // Given a live code
        var code = await Mint();
        var limit = "/app/" + new string('a', 507);

        // When a 513-character and a 512-character next are presented
        var tooLong = await Boot(code, limit + "a");
        var fits = await Boot(code, limit);

        // Then the first is 400 and the second redirects
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fits.StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Theory]
    [InlineData("cross-site", 403)]
    [InlineData("same-site", 403)]
    [InlineData("Cross-Site", 403)]
    [InlineData("same-origin, cross-site", 403)]
    [InlineData("cross-site, same-origin", 403)]
    [InlineData("SAME-ORIGIN", 403)]
    [InlineData("bogus", 403)]
    [InlineData("none", 302)]
    [InlineData("same-origin", 302)]
    [InlineData(null, 302)]
    public async Task A_cross_site_or_same_site_navigation_is_refused_without_consuming_the_code(string? site, int expected)
    {
        // Given a live code
        var code = await Mint();

        // When it is presented with that Sec-Fetch-Site
        var first = await Boot(code, fetchSite: site);

        // Then the origin rule decides
        ((int)first.StatusCode).Should().Be(expected);
        if (expected == 403)
        {
            (await Flat(first)).Should().Be("forbidden_origin");
            first.Headers.Contains("Set-Cookie").Should().BeFalse();
            (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);
        }
    }

    [Fact]
    public async Task At_most_four_codes_are_outstanding_and_the_oldest_is_dropped()
    {
        // Given five minted codes
        var codes = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            codes.Add(await Mint());
        }

        // When all are presented
        var statuses = new List<HttpStatusCode>();
        foreach (var code in codes)
        {
            statuses.Add((await Boot(code)).StatusCode);
        }

        // Then only the oldest was dropped
        statuses.Should().Equal(HttpStatusCode.Unauthorized, HttpStatusCode.Found, HttpStatusCode.Found, HttpStatusCode.Found, HttpStatusCode.Found);
    }

    [Fact]
    public async Task A_new_code_does_not_invalidate_an_older_unexpired_one()
    {
        // Given two codes minted in a row
        var older = await Mint();
        var newer = await Mint();

        // When the older is redeemed after the newer was minted
        var response = await Boot(older);

        // Then it works
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        (await Boot(newer)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task Ten_failed_attempts_a_minute_lock_out_non_matching_attempts_but_a_valid_code_still_redeems()
    {
        // Given ten wrong attempts
        for (var i = 0; i < 10; i++)
        {
            (await Boot(new string('B', 43))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // When a wrong attempt, a freshly minted valid code and a mint happen during the lockout
        var limited = await Boot(new string('C', 43));
        var code = await Mint();
        var redeemed = await Boot(code);
        var mintedWhileLimited = await MintResponse();

        // Then the wrong attempt is 429 with Retry-After, and the valid code gets 302 and the cookie
        limited.StatusCode.Should().Be((HttpStatusCode)429);
        (await Flat(limited)).Should().Be("rate_limited");
        limited.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeInRange(1, 60);
        limited.Headers.Contains("Set-Cookie").Should().BeFalse();
        redeemed.StatusCode.Should().Be(HttpStatusCode.Found);
        redeemed.Headers.GetValues("Set-Cookie").Single().Should().StartWith($"{CookieName}={_server.UiCookieValue};");
        mintedWhileLimited.StatusCode.Should().Be(HttpStatusCode.OK);
        _clock.Advance(TimeSpan.FromSeconds(61));
        (await Boot(new string('D', 43))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Failed_attempts_never_invalidate_a_live_code_and_the_limiter_state_stays_bounded()
    {
        // Given a live code and many junk attempts
        var code = await Mint();
        for (var i = 0; i < 200; i++)
        {
            await Boot(new string('E', 43));
        }

        // When the code is redeemed
        var response = await Boot(code);

        // Then it works, and the failure record holds at most ten entries
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.UiBootstrap")!.GetField("MaxFailures")!.GetRawConstantValue().Should().Be(10);
    }

    [Fact]
    public async Task Every_answer_of_the_mint_route_carries_no_store_nosniff_and_no_referrer()
    {
        // Given the answers 200, 401 and (without --ui) 404
        var other = Path.Combine(_base, "root3");
        Directory.CreateDirectory(other);
        await using var plain = await LocalEngineServer.StartAsync(other, 0, new StubProbe(), CancellationToken.None, new StringWriter(), null, null, null, new UiBootstrapOptions(_clock));
        using var plainClient = NewClient(plain);
        var unserved = new HttpRequestMessage(HttpMethod.Post, MintPath);
        unserved.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plain.Handshake.Token);

        // When each is requested
        var answers = new[]
        {
            (HttpStatusCode.OK, await MintResponse()),
            (HttpStatusCode.Unauthorized, await _client.PostAsync(MintPath, null)),
            (HttpStatusCode.NotFound, await plainClient.SendAsync(unserved)),
        };

        // Then all three carry the three headers
        foreach (var (status, response) in answers)
        {
            response.StatusCode.Should().Be(status);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            response.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
            response.Headers.GetValues("Referrer-Policy").Single().Should().Be("no-referrer");
        }
    }

    [Theory]
    [InlineData("/api/public/v1/UI/Bootstrap-Code", 200, 401)]
    [InlineData("/API/PUBLIC/V1/UI/BOOTSTRAP-CODE", 200, 401)]
    [InlineData("/api/public/v1/ui/bootstrap-code/", 200, 401)]
    [InlineData("/api/public/v1//ui/bootstrap-code", 404, 401)]
    [InlineData("//api/public/v1/ui/bootstrap-code", 404, 404)]
    [InlineData("/api/public/v1/ui/bootstrap%2dcode", 200, 401)]
    [InlineData("/api/public/v1/%75i/bootstrap-code", 200, 401)]
    [InlineData("/api/public/v1/ui/bootstrap-code%2f", 404, 401)]
    [InlineData("/api/public/v1/ui/bootstrap%2fcode", 404, 401)]
    [InlineData("/api/public/v1/ui/bootstrap-code;x=1", 404, 401)]
    [InlineData("/api/public/v1/ui/./bootstrap-code", 200, 401)]
    [InlineData("/api/public/v1/ui/bootstrap-code%2e", 404, 401)]
    public async Task Every_mint_path_variant_has_its_expected_status_and_the_answer_headers(string path, int expected, int expectedWithoutBearer)
    {
        // When the variant is posted with and without the bearer token
        var (withBearerStatus, withBearerHead) = await Raw($"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nAuthorization: Bearer {_server.Handshake.Token}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var (withoutStatus, withoutHead) = await Raw($"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        // Then the bearer answer is the expected status, with the headers when it mints
        withBearerStatus.Should().Be(expected);
        withoutStatus.Should().Be(expectedWithoutBearer);
        if (expected == 200)
        {
            AnswerHeaders(withBearerHead);
            AnswerHeaders(withoutHead);
        }
    }

    [Theory]
    [InlineData("/app/bootstrap", 302)]
    [InlineData("/APP/Bootstrap", 302)]
    [InlineData("/app/bootstrap/", 302)]
    [InlineData("/app//bootstrap", 302)]
    [InlineData("/app/%62ootstrap", 302)]
    [InlineData("/app/bootstrap%2f", 401)]
    [InlineData("/app/bootstrap;x=1", 401)]
    [InlineData("/app/./bootstrap", 302)]
    public async Task Every_redeem_path_variant_has_its_expected_status_and_sets_a_cookie_only_when_it_redeems(string path, int expected)
    {
        // Given a live code
        var code = await Mint();

        // When the variant is requested cross-site, then with the code
        var (crossStatus, crossHead) = await Raw($"GET {path}?code={code} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nSec-Fetch-Site: cross-site\r\nConnection: close\r\n\r\n");
        var (status, head) = await Raw($"GET {path}?code={code} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\nConnection: close\r\n\r\n");

        // Then a variant that redeems refuses cross-site first and carries the answer headers; the others set no cookie
        status.Should().Be(expected);
        if (expected == 302)
        {
            crossStatus.Should().Be(403);
            AnswerHeaders(crossHead);
            AnswerHeaders(head);
            head.Should().Contain("Set-Cookie: " + CookieName + "=" + _server.UiCookieValue);
        }
        else
        {
            crossStatus.Should().Be(expected);
            crossHead.Should().NotContain("Set-Cookie");
            head.Should().NotContain("Set-Cookie");
        }
    }

    private static void AnswerHeaders(string head)
    {
        head.Should().ContainEquivalentOf("Cache-Control: no-store");
        head.Should().ContainEquivalentOf("X-Content-Type-Options: nosniff");
        head.Should().ContainEquivalentOf("Referrer-Policy: no-referrer");
    }

    [Fact]
    public async Task The_failure_record_is_capped_so_hammering_during_a_lockout_does_not_extend_it()
    {
        // Given ten failures at 0 s and a hammering of ten more during the lockout at 30 s
        for (var i = 0; i < 10; i++)
        {
            await Boot(new string('J', 43));
        }

        _clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 10; i++)
        {
            (await Boot(new string('J', 43))).StatusCode.Should().Be((HttpStatusCode)429);
        }

        // When the first ten leave the window at 60 s
        _clock.Advance(TimeSpan.FromSeconds(30));
        var reopened = await Boot(new string('K', 43));

        // Then the door is open again
        reopened.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_failure_record_holds_exactly_ten_so_the_door_locks_after_ten_failures_each_time_it_reopens()
    {
        // Given ten wrong codes, each answered 401
        for (var i = 0; i < 10; i++)
        {
            (await Boot(new string('J', 43))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // When an eleventh is tried
        // Then the door is locked
        (await Boot(new string('J', 43))).StatusCode.Should().Be((HttpStatusCode)429);

        // And after the lockout ten more wrong codes are 401 and the next is locked again
        _clock.Advance(TimeSpan.FromSeconds(61));
        for (var i = 0; i < 10; i++)
        {
            (await Boot(new string('K', 43))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        (await Boot(new string('K', 43))).StatusCode.Should().Be((HttpStatusCode)429);
    }

    [Fact]
    public async Task Successful_redemptions_are_not_failures_so_a_wrong_code_after_twelve_of_them_is_401()
    {
        // Given twelve successful redemptions
        for (var i = 0; i < 12; i++)
        {
            (await Boot(await Mint())).StatusCode.Should().Be(HttpStatusCode.Found);
        }

        // When a wrong code is presented
        var wrong = await Boot(new string('L', 43));

        // Then it is 401, not rate limited
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_localhost_origin_is_accepted_and_a_repeated_origin_header_is_refused()
    {
        // Given a live code
        var code = await Mint();
        var line = $"GET /app/bootstrap?code={code} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n";

        // When it is presented with two Origin headers, then with the localhost origin
        var (repeated, _) = await Raw(line + $"Origin: http://127.0.0.1:{Port}\r\nOrigin: http://127.0.0.1:{Port}\r\nConnection: close\r\n\r\n");
        var (localhost, _) = await Raw(line + $"Origin: http://localhost:{Port}\r\nConnection: close\r\n\r\n");

        // Then the repeated header is 403 without consuming the code and localhost redeems it
        repeated.Should().Be(403);
        localhost.Should().Be(302);
    }

    [Fact]
    public async Task A_foreign_origin_header_is_refused_and_the_engine_origin_is_accepted()
    {
        // Given a live code
        var code = await Mint();

        // When it is presented with a foreign Origin, then with the engine's own
        var foreign = new HttpRequestMessage(HttpMethod.Get, "/app/bootstrap?code=" + code);
        foreign.Headers.Add("Origin", "http://evil.test");
        var own = new HttpRequestMessage(HttpMethod.Get, "/app/bootstrap?code=" + code);
        own.Headers.Add("Origin", $"http://127.0.0.1:{Port}");

        // Then the first is 403 and leaves the code usable
        var refused = await _client.SendAsync(foreign);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Flat(refused)).Should().Be("forbidden_origin");
        (await _client.SendAsync(own)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task The_failure_window_is_exactly_one_minute_and_failures_age_out_one_by_one()
    {
        // Given ten failures at the same instant
        for (var i = 0; i < 10; i++)
        {
            await Boot(new string('F', 43));
        }

        // When the clock is at 0 s, 59 s and 60 s
        var atStart = await Boot(new string('G', 43));
        _clock.Advance(TimeSpan.FromSeconds(59));
        var at59 = await Boot(new string('G', 43));
        _clock.Advance(TimeSpan.FromSeconds(1));
        var at60 = await Boot(new string('G', 43));

        // Then it is locked with Retry-After 60, still locked at 59 s with 1, and open at 60 s
        atStart.StatusCode.Should().Be((HttpStatusCode)429);
        atStart.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().Be(60);
        at59.StatusCode.Should().Be((HttpStatusCode)429);
        at59.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().Be(1);
        at60.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Failures_made_at_different_times_leave_the_window_individually()
    {
        // Given five failures at 0 s and five at 30 s
        for (var i = 0; i < 5; i++)
        {
            await Boot(new string('H', 43));
        }

        _clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 5; i++)
        {
            await Boot(new string('H', 43));
        }

        // When the first five age out at 60 s
        var locked = await Boot(new string('I', 43));
        _clock.Advance(TimeSpan.FromSeconds(30));
        var openAgain = await Boot(new string('I', 43));

        // Then the door was shut at 30 s and is open at 60 s with only the later five counted
        locked.StatusCode.Should().Be((HttpStatusCode)429);
        locked.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().Be(30);
        openAgain.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site: same-origin\r\nSec-Fetch-Site: same-origin\r\n")]
    [InlineData("Sec-Fetch-Site: same-origin\r\nSec-Fetch-Site: cross-site\r\n")]
    [InlineData("Sec-Fetch-Site: same-origin, cross-site\r\n")]
    public async Task A_repeated_or_comma_joined_fetch_site_header_is_refused_without_consuming_the_code(string headers)
    {
        // Given a live code
        var code = await Mint();

        // When it is presented with the header lines raw
        var (status, _) = await Raw($"GET /app/bootstrap?code={code} HTTP/1.1\r\nHost: 127.0.0.1:{Port}\r\n{headers}Connection: close\r\n\r\n");

        // Then it is 403 and the code still works
        status.Should().Be(403);
        (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task Successes_and_invalid_next_do_not_count_toward_the_failure_limit()
    {
        // When twelve good redemptions and twelve bad next values happen
        for (var i = 0; i < 12; i++)
        {
            (await Boot(await Mint())).StatusCode.Should().Be(HttpStatusCode.Found);
        }

        var code = await Mint();
        for (var i = 0; i < 12; i++)
        {
            (await Boot(code, "%2F%2Fevil")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // Then the door is still open
        (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task The_public_api_stays_bearer_only_and_the_editor_api_stays_cookie_only()
    {
        // Given the cookie from a redeemed code
        var cookie = (await Boot(await Mint())).Headers.GetValues("Set-Cookie").Single().Split(';')[0];

        // When the cookie opens the public API, and the bearer opens the editor API
        var publicWithCookie = new HttpRequestMessage(HttpMethod.Get, "/api/public/v1/projects");
        publicWithCookie.Headers.Add("Cookie", cookie);
        var editorWithBearer = new HttpRequestMessage(HttpMethod.Get, "/api/v1/local/capabilities");
        editorWithBearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);
        var bareBootstrapWithBearer = new HttpRequestMessage(HttpMethod.Get, "/app/bootstrap");
        bareBootstrapWithBearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _server.Handshake.Token);

        // Then both are refused, and the bearer buys nothing at the bootstrap door
        (await _client.SendAsync(publicWithCookie)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _client.SendAsync(editorWithBearer)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var bare = await _client.SendAsync(bareBootstrapWithBearer);
        bare.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Flat(bare)).Should().Be("invalid_bootstrap_code");
    }

    [Fact]
    public async Task The_host_check_still_applies_and_a_misdirected_request_does_not_consume_the_code()
    {
        // Given a live code
        var code = await Mint();

        // When it is presented with a foreign Host
        var (status, head) = await Raw($"GET /app/bootstrap?code={code} HTTP/1.1\r\nHost: evil.example\r\nConnection: close\r\n\r\n");
        var mintStatus = (await Raw($"POST {MintPath} HTTP/1.1\r\nHost: evil.example\r\nAuthorization: Bearer {_server.Handshake.Token}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")).Status;

        // Then it is 421 and the code still works
        status.Should().Be(421);
        mintStatus.Should().Be(421);
        head.Should().NotContain("Set-Cookie");
        (await Boot(code)).StatusCode.Should().Be(HttpStatusCode.Found);
    }

    [Fact]
    public async Task Neither_the_code_nor_its_encodings_appear_in_any_log_stderr_or_the_handshake()
    {
        // Given every output the engine has is captured
        var originalError = Console.Error;
        var stderr = new StringWriter();
        Console.SetError(stderr);
        var seen = new List<string>();
        try
        {
            // When a full flow runs: success, reuse, expiry, wrong code and malformed requests
            var success = await Mint();
            var reused = await Mint();
            var expired = await Mint();
            var wrong = new string('Q', 43);
            await Boot(success, Uri.EscapeDataString(DefaultNext));
            await Boot(reused);
            await Boot(reused);
            _clock.Advance(TimeSpan.FromSeconds(11));
            await Boot(expired);
            await Boot(wrong);
            await Boot(wrong + "%00", "%2F%2Fevil");
            await Boot(new string('M', 300), "%2Fapp%2F..");
            await _client.GetAsync("/app/bootstrap?code=" + success + "&next=" + success);
            seen.AddRange(new[] { success, reused, expired, wrong, new string('M', 300) });
        }
        finally
        {
            Console.SetError(originalError);
        }

        // Then no capture holds a code in any form
        var handshake = await File.ReadAllTextAsync(Path.Combine(_root, ".reelbolt", "engine.json"));
        var outputs = new[] { _logs.Text, _errors.ToString(), stderr.ToString(), handshake, JsonSerializer.Serialize(_server.Handshake, LocalEngineServer.HandshakeJson) };
        _logs.Count.Should().BeGreaterThan(0);
        foreach (var code in seen)
        {
            var forms = new[] { code, Convert.ToBase64String(Encoding.UTF8.GetBytes(code)), Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(code))), code.ToLowerInvariant() };
            foreach (var form in forms)
            {
                outputs.Should().OnlyContain(text => !text.Contains(form, StringComparison.Ordinal), "the code {0} must not leak", form[..8]);
            }
        }

        _logs.Text.Should().NotContain("code=").And.NotContain("bootstrap?");
    }

    [Fact]
    public void The_hash_comparison_is_constant_time_and_the_consumer_goes_through_it()
    {
        // Given the bootstrap type
        var type = typeof(LocalEngineServer).Assembly.GetType("ReelBolt.Engine.Host.Local.UiBootstrap")!;
        const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var compare = type.GetMethod("HashMatches", Any)!;
        var consume = type.GetMethod("TryConsume", Any)!;

        // When the calls in their bodies are resolved
        var compareCalls = CalledMethods(compare);
        var consumeCalls = CalledMethods(consume);

        // Then the comparison is FixedTimeEquals, the consumer calls it, and nothing short-circuits
        compareCalls.Should().Contain(m => m.DeclaringType == typeof(CryptographicOperations) && m.Name == nameof(CryptographicOperations.FixedTimeEquals));
        compareCalls.Should().NotContain(m => Banned(m.Name));
        consumeCalls.Should().Contain(m => m.Name == "HashMatches");
        consumeCalls.Should().NotContain(m => Banned(m.Name));
    }

    private static bool Banned(string name) =>
        name is "SequenceEqual" or "Equals" or "op_Equality" or "CompareTo" or "Compare" or "FirstOrDefault" or "Any" or "Contains" or "ContainsKey" or "TryGetValue";

    private static List<MethodBase> CalledMethods(MethodInfo method)
    {
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<MethodBase>();
        for (var i = 0; i < il.Length - 4; i++)
        {
            if (il[i] is 0x28 or 0x6F)
            {
                try
                {
                    var resolved = method.Module.ResolveMethod(BitConverter.ToInt32(il, i + 1), method.DeclaringType!.GetGenericArguments(), null);
                    if (resolved is not null)
                    {
                        calls.Add(resolved);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or BadImageFormatException)
                {
                }
            }
        }

        return calls;
    }

    private async Task<(int Status, string Head)> Raw(string text)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var all = await reader.ReadToEndAsync();
        return (int.Parse(all.Split(' ', 3)[1]), all.Split("\r\n\r\n", 2)[0]);
    }

    private sealed class CapturingLogs : ILoggerProvider
    {
        private readonly List<string> _lines = [];

        public int Count
        {
            get
            {
                lock (_lines)
                {
                    return _lines.Count;
                }
            }
        }

        public string Text
        {
            get
            {
                lock (_lines)
                {
                    return string.Join('\n', _lines);
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Sink(CapturingLogs owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var entry = $"{category}: {formatter(state, exception)} {exception}";
                var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}")) : string.Empty;
                lock (owner._lines)
                {
                    owner._lines.Add(entry + " " + fields);
                }
            }
        }
    }

    private sealed class StubProbe : IFootageProbe
    {
        public Task<FootageProbeOutcome> ProbeAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(new FootageProbeOutcome(true, null, "{}", true, false));
    }
}

internal static class JsonDocumentExtensions
{
    public static int EnumerateObjectCount(this JsonDocument document) => document.RootElement.EnumerateObject().Count();
}
