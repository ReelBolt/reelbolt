using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public sealed partial class PublicOAuthHttpTests
{
    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";
    private const string Base = "/api/public/v1/oauth";

    private sealed class SessionHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static Guid UserId { get; set; }
        public static Guid OrgId { get; set; }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string kind = Request.Headers["X-Test-Session"].ToString();
            if (kind.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            List<Claim> claims =
            [
                new Claim("sub", UserId.ToString()),
                new Claim(AuthClaims.Organization, OrgId.ToString())
            ];
            if (kind == "api_key") claims.Add(new Claim(AuthClaims.ApiKeyId, Guid.NewGuid().ToString()));
            if (kind == "oauth_token") claims.Add(new Claim(AuthClaims.OAuthTokenId, Guid.NewGuid().ToString()));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), Scheme.Name)));
        }
    }

    private sealed class CaptureProvider(ConcurrentQueue<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(sink);
        public void Dispose()
        {
        }

        private sealed class Capture(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                sink.Enqueue(formatter(state, exception));
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                    foreach (KeyValuePair<string, object?> pair in pairs) sink.Enqueue(pair.Key + "=" + pair.Value);
                if (exception is not null) sink.Enqueue(exception.ToString());
            }
        }
    }

    private sealed class OnlyOAuthControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            Type[] keep = [typeof(PublicOAuthAuthorizeController), typeof(PublicOAuthTokenController)];
            foreach (var controller in feature.Controllers.Where(c => !keep.Contains(c.AsType())).ToList())
                feature.Controllers.Remove(controller);
        }
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public HttpClient Client { get; }
        public ConcurrentQueue<string> Logs { get; }
        public Guid UserId { get; }
        public Guid OrgId { get; }
        public string Origin { get; }
        public string? HostHeader { get; set; }
        public string? Locale { get; set; }

        private Host(WebApplication app, HttpClient client, ConcurrentQueue<string> logs, Guid userId, Guid orgId, string origin)
        {
            _app = app;
            Client = client;
            Logs = logs;
            UserId = userId;
            OrgId = orgId;
            Origin = origin;
        }

        public static async Task<Host> StartAsync(Dictionary<string, string?>? settings = null, OrganizationRole role = OrganizationRole.Owner)
        {
            string dbName = Guid.NewGuid().ToString();
            using (InferenceApiDbContext seed = NewDb(dbName))
            {
                (ApplicationUser user, Organization org) = await SeedCreatorAsync(seed, role);
                user.MustChangePassword = false;
                await seed.SaveChangesAsync();
                SessionHandler.UserId = user.Id;
                SessionHandler.OrgId = org.Id;
            }

            ConcurrentQueue<string> logs = new();
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Test",
                ContentRootPath = AppContext.BaseDirectory
            });
            if (settings is not null) builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(new CaptureProvider(logs));
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            builder.Services.AddControllers().ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Add(new AssemblyPart(typeof(PublicOAuthTokenController).Assembly));
                m.FeatureProviders.Add(new OnlyOAuthControllers());
            });
            builder.Services.AddAntiforgery(PublicOAuthAntiforgery.Configure);
            builder.Services.AddScoped(_ => NewDb(dbName));
            builder.Services.AddScoped<IPublicOAuthService>(sp => new PublicOAuthService(sp.GetRequiredService<InferenceApiDbContext>()));
            builder.Services.AddSingleton<PublicOAuthAttemptLimiter>();
            builder.Services.AddSingleton(new PublicApiTrustedProxies(""));
            builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, SessionHandler>("Bearer", _ => { });

            WebApplication app = builder.Build();
            app.UseAuthentication();
            app.MapControllers();
            await app.StartAsync();

            string origin = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(origin) };
            return new Host(app, client, logs, SessionHandler.UserId, SessionHandler.OrgId, origin.TrimEnd('/'));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        public Task<HttpResponseMessage> GetAsync(string url, string? session = "user")
        {
            HttpRequestMessage request = new(HttpMethod.Get, url);
            if (session is not null) request.Headers.Add("X-Test-Session", session);
            Decorate(request);
            return Client.SendAsync(request);
        }

        public Task<HttpResponseMessage> PostAsync(
            string url, Dictionary<string, string> form, string? session = "user", string? origin = "same", string? referer = null)
        {
            HttpRequestMessage request = new(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
            if (session is not null) request.Headers.Add("X-Test-Session", session);
            if (origin is not null) request.Headers.Add("Origin", origin == "same" ? Origin : origin);
            if (referer is not null) request.Headers.Add("Referer", referer);
            Decorate(request);
            return Client.SendAsync(request);
        }

        private void Decorate(HttpRequestMessage request)
        {
            if (HostHeader is not null) request.Headers.Host = HostHeader;
            if (Locale is not null) request.Headers.Add("Cookie", $"rb_locale={Locale}");
        }

        public async Task<JsonNode> PostJsonAsync(string url, Dictionary<string, string> form, int expected)
        {
            HttpResponseMessage response = await PostAsync(url, form, session: null, origin: null);
            ((int)response.StatusCode).Should().Be(expected, await response.Content.ReadAsStringAsync());
            return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        }
    }

    private static string AuthorizeUrl(
        string redirect = Redirect, string scope = "projects.read files.read", string clientId = PublicOAuthTokenCodec.ClientId) =>
        $"{Base}/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirect)}"
        + $"&scope={Uri.EscapeDataString(scope)}&state=st-1&code_challenge={PublicOAuthTokenCodec.ChallengeFor(Verifier)}&code_challenge_method=S256";

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex TokenField();

    [GeneratedRegex("name=\"request_id\" value=\"([^\"]+)\"")]
    private static partial Regex RequestField();

    private static async Task<(string Html, string Token)> ReadPageAsync(HttpResponseMessage response)
    {
        string html = await response.Content.ReadAsStringAsync();
        Match token = TokenField().Match(html);
        token.Success.Should().BeTrue(html);
        return (html, token.Groups[1].Value);
    }

    private static string Query(Uri location, string key) =>
        Uri.UnescapeDataString(Regex.Match(location.Query, $"[?&]{key}=([^&]*)").Groups[1].Value);

    private static async Task<(string Code, string FormToken, string RequestId)> ConsentAsync(Host host, string decision = "approve")
    {
        HttpResponseMessage page = await host.GetAsync(AuthorizeUrl());
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (string html, string token) = await ReadPageAsync(page);
        string requestId = RequestField().Match(html).Groups[1].Value;
        HttpResponseMessage consent = await host.PostAsync($"{Base}/authorize/consent", new()
        {
            ["__RequestVerificationToken"] = token,
            ["request_id"] = requestId,
            ["decision"] = decision
        });
        consent.StatusCode.Should().Be(HttpStatusCode.Redirect);
        return (consent.Headers.Location!.ToString(), token, requestId);
    }

    [Fact]
    public async Task Authorize_without_a_session_redirects_to_sign_in_with_the_return_path()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl(), session: null);

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().StartWith("/app/login?next=%2Fapi%2Fpublic%2Fv1%2Foauth%2Fauthorize%3F");
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://127.0.0.1:53121/other")]
    [InlineData("http://user@127.0.0.1:53121/callback")]
    public async Task An_untrusted_redirect_is_a_400_error_page_never_a_redirect(string redirect)
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl(redirect));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_request");
    }

    [Fact]
    public async Task An_unknown_client_is_a_400_error_page()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl(clientId: "someone-else"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
        (await response.Content.ReadAsStringAsync()).Should().Contain("unauthorized_client");
    }

    [Fact]
    public async Task An_unknown_scope_on_a_trusted_redirect_goes_back_to_the_loopback_with_the_error_and_state()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl(scope: "not.a.scope"));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        Uri location = response.Headers.Location!;
        location.GetLeftPart(UriPartial.Path).Should().Be(Redirect);
        Query(location, "error").Should().Be("invalid_scope");
        Query(location, "state").Should().Be("st-1");
    }

    [Fact]
    public async Task The_consent_page_lists_the_scopes_and_carries_a_form_token_and_a_cookie()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage response = await host.GetAsync(AuthorizeUrl());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        response.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith(PublicOAuthAntiforgery.CookieName));
        (string html, _) = await ReadPageAsync(response);
        html.Should().Contain("projects.read").And.Contain("files.read");
    }

    [Fact]
    public async Task The_consent_post_is_refused_without_a_valid_token_or_a_same_origin_header()
    {
        await using Host host = await Host.StartAsync();
        HttpResponseMessage page = await host.GetAsync(AuthorizeUrl());
        (string html, string token) = await ReadPageAsync(page);
        string requestId = RequestField().Match(html).Groups[1].Value;
        string url = $"{Base}/authorize/consent";

        async Task AssertRefusedAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            response.Headers.Location.Should().BeNull();
            (await response.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.CsrfFailedCode);
        }

        await AssertRefusedAsync(await host.PostAsync(url, new() { ["request_id"] = requestId, ["decision"] = "approve" }));
        await AssertRefusedAsync(await host.PostAsync(url, new() { ["__RequestVerificationToken"] = "forged", ["request_id"] = requestId, ["decision"] = "approve" }));
        await AssertRefusedAsync(await host.PostAsync(url, new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" }, origin: "https://evil.example"));
        await AssertRefusedAsync(await host.PostAsync(url, new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" }, origin: null));
        await AssertRefusedAsync(await host.PostAsync(url, new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" }, origin: "null"));
        await AssertRefusedAsync(await host.PostAsync(url, new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" }, origin: null, referer: "https://evil.example/page"));

        HttpResponseMessage viaReferer = await host.PostAsync(url,
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = requestId, ["decision"] = "approve" },
            origin: null, referer: host.Origin + "/api/public/v1/oauth/authorize");
        viaReferer.StatusCode.Should().Be(HttpStatusCode.Redirect, "a same-origin Referer is enough when Origin is absent");
    }

    [Theory]
    [InlineData("api_key")]
    [InlineData("oauth_token")]
    public async Task A_public_credential_cannot_open_or_approve_a_grant_over_http(string kind)
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage page = await host.GetAsync(AuthorizeUrl(), session: kind);
        page.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await page.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.SessionRequiredCode);

        HttpResponseMessage consent = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["request_id"] = Guid.NewGuid().ToString(), ["decision"] = "approve" }, session: kind);
        consent.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await consent.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.SessionRequiredCode);
    }

    [Fact]
    public async Task The_pkce_flow_over_http_issues_tokens_once_and_leaks_no_secret_to_the_logs()
    {
        await using Host host = await Host.StartAsync();
        (string location, _, _) = await ConsentAsync(host);
        Uri redirect = new(location);
        redirect.GetLeftPart(UriPartial.Path).Should().Be(Redirect);
        Query(redirect, "state").Should().Be("st-1");
        string code = Query(redirect, "code");

        Dictionary<string, string> exchange = new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = Redirect,
            ["client_id"] = PublicOAuthTokenCodec.ClientId,
            ["code_verifier"] = Verifier
        };
        JsonNode tokens = await host.PostJsonAsync($"{Base}/token", exchange, 200);
        tokens["token_type"]!.GetValue<string>().Should().Be("Bearer");
        tokens["expires_in"]!.GetValue<int>().Should().Be(3600);
        tokens["scope"]!.GetValue<string>().Should().Be("projects.read files.read");
        string access = tokens["access_token"]!.GetValue<string>();
        string refresh = tokens["refresh_token"]!.GetValue<string>();

        JsonNode refreshed = await host.PostJsonAsync($"{Base}/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refresh,
            ["client_id"] = PublicOAuthTokenCodec.ClientId
        }, 200);
        string refreshedRefresh = refreshed["refresh_token"]!.GetValue<string>();
        refreshedRefresh.Should().NotBe(refresh);

        (await host.PostAsync($"{Base}/revoke", new() { ["token"] = refreshedRefresh, ["client_id"] = PublicOAuthTokenCodec.ClientId },
            session: null, origin: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode afterRevoke = await host.PostJsonAsync($"{Base}/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshedRefresh,
            ["client_id"] = PublicOAuthTokenCodec.ClientId
        }, 400);
        afterRevoke["error"]!.GetValue<string>().Should().Be("invalid_grant");

        JsonNode replay = await host.PostJsonAsync($"{Base}/token", exchange, 400);
        replay["error"]!.GetValue<string>().Should().Be("invalid_grant");

        string logged = string.Join('\n', host.Logs);
        foreach (string secret in new[] { access, refresh, refreshedRefresh, refreshed["access_token"]!.GetValue<string>(), code, Verifier })
            logged.Should().NotContain(secret, "no code, token or verifier is ever logged");
    }

    [Fact]
    public async Task A_denied_consent_redirects_with_access_denied_and_the_state()
    {
        await using Host host = await Host.StartAsync();

        (string location, _, _) = await ConsentAsync(host, "deny");

        Uri redirect = new(location);
        Query(redirect, "error").Should().Be("access_denied");
        Query(redirect, "state").Should().Be("st-1");
        Query(redirect, "code").Should().BeEmpty();
    }

    [Fact]
    public async Task An_expired_or_unknown_consent_request_is_a_400_page()
    {
        await using Host host = await Host.StartAsync();
        HttpResponseMessage page = await host.GetAsync(AuthorizeUrl());
        (_, string token) = await ReadPageAsync(page);

        HttpResponseMessage response = await host.PostAsync($"{Base}/authorize/consent",
            new() { ["__RequestVerificationToken"] = token, ["request_id"] = Guid.NewGuid().ToString(), ["decision"] = "approve" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("invalid_request");
    }

    [Fact]
    public async Task The_device_flow_over_http_needs_a_session_a_form_token_and_issues_tokens_once()
    {
        await using Host host = await Host.StartAsync();
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();
        string deviceCode = device["device_code"]!.GetValue<string>();
        device["interval"]!.GetValue<int>().Should().Be(5);
        device["expires_in"]!.GetValue<int>().Should().Be(600);

        HttpResponseMessage anonymous = await host.GetAsync($"{Base}/device?user_code={userCode}", session: null);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Redirect);
        anonymous.Headers.Location!.ToString().Should().Be(
            "/app/login?next=" + Uri.EscapeDataString($"{Base}/device?user_code={userCode}"));

        HttpResponseMessage page = await host.GetAsync($"{Base}/device?user_code={userCode}");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (_, string token) = await ReadPageAsync(page);

        HttpResponseMessage noToken = await host.PostAsync($"{Base}/device", new() { ["user_code"] = userCode, ["decision"] = "approve" });
        noToken.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await noToken.Content.ReadAsStringAsync()).Should().Contain(PublicOAuthAuthorizeController.CsrfFailedCode);

        HttpResponseMessage crossOrigin = await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "approve" }, origin: "https://evil.example");
        crossOrigin.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        JsonNode pending = await host.PostJsonAsync($"{Base}/token", new()
        {
            ["grant_type"] = PublicOAuthGrantTypes.DeviceCode,
            ["device_code"] = deviceCode,
            ["client_id"] = PublicOAuthTokenCodec.ClientId
        }, 400);
        pending["error"]!.GetValue<string>().Should().Be("authorization_pending");

        HttpResponseMessage approved = await host.PostAsync($"{Base}/device",
            new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "approve", ["confirm_code"] = "yes" });
        approved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await approved.Content.ReadAsStringAsync()).Should().Contain("Approved");

        Dictionary<string, string> poll = new()
        {
            ["grant_type"] = PublicOAuthGrantTypes.DeviceCode,
            ["device_code"] = deviceCode,
            ["client_id"] = PublicOAuthTokenCodec.ClientId
        };
        JsonNode tokens = await host.PostJsonAsync($"{Base}/token", poll, 200);
        tokens["scope"]!.GetValue<string>().Should().Be("projects.read");
        (await host.PostJsonAsync($"{Base}/token", poll, 400))["error"]!.GetValue<string>().Should().Be("invalid_grant");

        string logged = string.Join('\n', host.Logs);
        foreach (string secret in new[] { deviceCode, userCode, tokens["access_token"]!.GetValue<string>(), tokens["refresh_token"]!.GetValue<string>() })
            logged.Should().NotContain(secret);
    }

    [Fact]
    public async Task Token_and_device_code_responses_are_never_cached()
    {
        await using Host host = await Host.StartAsync();

        HttpResponseMessage device = await host.PostAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, session: null, origin: null);
        HttpResponseMessage failedToken = await host.PostAsync($"{Base}/token",
            new() { ["grant_type"] = "refresh_token", ["refresh_token"] = "nope", ["client_id"] = PublicOAuthTokenCodec.ClientId },
            session: null, origin: null);

        foreach (HttpResponseMessage response in new[] { device, failedToken })
        {
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            response.Headers.Pragma.ToString().Should().Contain("no-cache");
        }
    }

    [Fact]
    public async Task A_denied_device_code_answers_access_denied_to_the_poll()
    {
        await using Host host = await Host.StartAsync();
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        string userCode = device["user_code"]!.GetValue<string>();
        (_, string token) = await ReadPageAsync(await host.GetAsync($"{Base}/device?user_code={userCode}"));

        (await host.PostAsync($"{Base}/device", new() { ["__RequestVerificationToken"] = token, ["user_code"] = userCode, ["decision"] = "deny" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        JsonNode poll = await host.PostJsonAsync($"{Base}/token", new()
        {
            ["grant_type"] = PublicOAuthGrantTypes.DeviceCode,
            ["device_code"] = device["device_code"]!.GetValue<string>(),
            ["client_id"] = PublicOAuthTokenCodec.ClientId
        }, 400);
        poll["error"]!.GetValue<string>().Should().Be("access_denied");
    }

    [Fact]
    public async Task The_token_endpoint_names_its_refusals_and_maps_statuses()
    {
        await using Host host = await Host.StartAsync();

        (await host.PostJsonAsync($"{Base}/token", new() { ["grant_type"] = "password", ["client_id"] = PublicOAuthTokenCodec.ClientId }, 400))
            ["error"]!.GetValue<string>().Should().Be("unsupported_grant_type");
        (await host.PostJsonAsync($"{Base}/token", new() { ["grant_type"] = "authorization_code", ["client_id"] = "other" }, 401))
            ["error"]!.GetValue<string>().Should().Be("invalid_client");
        (await host.PostJsonAsync($"{Base}/token", new() { ["grant_type"] = "authorization_code", ["client_id"] = PublicOAuthTokenCodec.ClientId }, 400))
            ["error"]!.GetValue<string>().Should().Be("invalid_grant");
        (await host.PostJsonAsync($"{Base}/device/code", new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "nope" }, 400))
            ["error"]!.GetValue<string>().Should().Be("invalid_scope");
        (await host.PostJsonAsync($"{Base}/device/code", new() { ["client_id"] = "other", ["scope"] = "projects.read" }, 401))
            ["error"]!.GetValue<string>().Should().Be("invalid_client");
    }

    [Fact]
    public async Task The_token_endpoint_answers_429_with_retry_after_past_its_per_address_limit()
    {
        await using Host host = await Host.StartAsync();
        Dictionary<string, string> body = new() { ["grant_type"] = "password", ["client_id"] = PublicOAuthTokenCodec.ClientId };

        for (int i = 0; i < 30; i++)
            (await host.PostAsync($"{Base}/token", body, session: null, origin: null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        HttpResponseMessage limited = await host.PostAsync($"{Base}/token", body, session: null, origin: null);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.GetValues("Retry-After").Should().Equal("60");
        JsonNode.Parse(await limited.Content.ReadAsStringAsync())!["error"]!.GetValue<string>().Should().Be("too_many_requests");
    }

    [Fact]
    public async Task The_device_approval_page_answers_429_past_its_per_address_limit()
    {
        await using Host host = await Host.StartAsync();
        JsonNode device = await host.PostJsonAsync($"{Base}/device/code",
            new() { ["client_id"] = PublicOAuthTokenCodec.ClientId, ["scope"] = "projects.read" }, 200);
        (_, string token) = await ReadPageAsync(await host.GetAsync($"{Base}/device?user_code={device["user_code"]!.GetValue<string>()}"));
        Dictionary<string, string> form = new() { ["__RequestVerificationToken"] = token, ["user_code"] = "ZZZZ-ZZZZ", ["decision"] = "approve" };

        HttpResponseMessage last = null!;
        for (int i = 0; i < 12; i++) last = await host.PostAsync($"{Base}/device", form);

        last.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await last.Content.ReadAsStringAsync()).Should().Contain("too_many_requests");
    }
}
