using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.PublicApi;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.ApiKeys;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicOAuthTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig : IDisposable
    {
        public required InferenceApiDbContext Db { get; init; }
        public required PublicOAuthService OAuth { get; init; }
        public required ManualTime Time { get; init; }
        public required ServiceProvider Root { get; init; }
        public required ApplicationUser User { get; init; }
        public required Organization Org { get; init; }

        public void Dispose() => Root.Dispose();
    }

    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";

    private static string Challenge => PublicOAuthTokenCodec.ChallengeFor(Verifier);

    private static async Task<Rig> NewRigAsync()
    {
        InferenceApiDbContext db = NewDb();
        (ApplicationUser user, Organization org) = await SeedCreatorAsync(db, OrganizationRole.Owner);
        ManualTime time = new();
        PublicOAuthService oauth = new(db, time);

        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton(db);
        services.AddSingleton<InferenceApiDbContext>(db);
        services.AddScoped<IPublicOAuthService>(_ => new PublicOAuthService(db, time));
        services.Configure<PublicApiOptions>(o => o.Enabled = true);
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
            ApiKeyAuthentication.Scheme, _ => { });
        return new Rig
        {
            Db = db,
            OAuth = oauth,
            Time = time,
            Root = services.BuildServiceProvider(),
            User = user,
            Org = org
        };
    }

    private static PublicOAuthAuthorizeRequest AuthorizeRequest(
        string redirect = Redirect,
        string scope = "projects.read files.read",
        string state = "state-123",
        string challenge = "",
        string clientId = PublicOAuthTokenCodec.ClientId,
        string responseType = "code") =>
        new(responseType, clientId, redirect, scope, state,
            challenge.Length == 0 ? Challenge : challenge, "S256");

    private static async Task<(string Code, string State)> ApproveAsync(
        Rig rig, string redirect = Redirect, string scope = "projects.read files.read")
    {
        PublicOAuthAuthorizeValidation validation = rig.OAuth.ValidateAuthorize(AuthorizeRequest(redirect, scope));
        validation.IsValid.Should().BeTrue();
        validation = await rig.OAuth.BeginConsentAsync(validation, rig.User.Id, rig.Org.Id, default);
        PublicOAuthConsentResult consent = await rig.OAuth.DecideConsentAsync(validation.RequestId, rig.User.Id, true, default);
        consent.Error.Should().BeNull();
        string redirectUri = consent.RedirectUri!;
        string code = Uri.UnescapeDataString(redirectUri.Split("code=")[1].Split('&')[0]);
        string state = Uri.UnescapeDataString(redirectUri.Split("state=")[1]);
        return (code, state);
    }

    private async Task<AuthenticateResult> AuthenticateAsync(Rig rig, string token)
    {
        DefaultHttpContext context = new() { RequestServices = rig.Root.CreateScope().ServiceProvider };
        context.Request.Headers.Authorization = "Bearer " + token;
        context.Response.Body = new MemoryStream();
        return await context.AuthenticateAsync(ApiKeyAuthentication.Scheme);
    }

    [Fact]
    public async Task Authorization_code_with_pkce_issues_a_public_principal_with_the_granted_scopes()
    {
        using Rig rig = await NewRigAsync();
        (string code, string state) = await ApproveAsync(rig);
        state.Should().Be("state-123", "state is round-tripped unchanged");

        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        error.Should().BeNull();
        tokens!.Scope.Should().Be("projects.read files.read");
        tokens.AccessToken.Should().StartWith(PublicOAuthTokenCodec.AccessPrefix);
        tokens.RefreshToken.Should().StartWith(PublicOAuthTokenCodec.RefreshPrefix);

        AuthenticateResult result = await AuthenticateAsync(rig, tokens.AccessToken);
        result.Succeeded.Should().BeTrue();
        ClaimsPrincipal principal = result.Principal!;
        principal.FindFirst("sub")!.Value.Should().Be(rig.User.Id.ToString());
        principal.FindFirst(AuthClaims.Organization)!.Value.Should().Be(rig.Org.Id.ToString());
        principal.FindFirst(AuthClaims.OrgRole)!.Value.Should().Be("Owner", "the signed-in user keeps their real role");
        principal.FindFirst(AuthClaims.PlatformAdmin)!.Value.Should().Be("false");
        principal.FindFirst(AuthClaims.Scope)!.Value.Should().Be("projects.read files.read");
        principal.HasClaim(c => c.Type == AuthClaims.ApiKeyId).Should().BeFalse();
        principal.HasClaim(c => c.Type == AuthClaims.OAuthTokenId).Should().BeTrue();
    }

    [Fact]
    public async Task An_oauth_token_is_refused_on_a_public_route_without_the_required_scope()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig, scope: "projects.read");
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        ClaimsPrincipal principal = (await AuthenticateAsync(rig, tokens!.AccessToken)).Principal!;

        PublicApiScopeCheck.Evaluate(principal, [new RequireScopeAttribute(ApiScopes.ProjectsRead)])
            .Verdict.Should().Be(PublicApiScopeVerdict.Allowed);
        PublicApiScopeCheck.Evaluate(principal, [new RequireScopeAttribute(ApiScopes.RunsExecute)])
            .Verdict.Should().Be(PublicApiScopeVerdict.Insufficient);
    }

    [Fact]
    public async Task A_wrong_code_verifier_is_refused_with_invalid_grant()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, "a-different-verifier-value-that-is-long-enough-0123456789", null, default);
        tokens.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
    }

    private sealed class OAuthContext(Guid tokenId, Guid orgId) : IApiKeyContext
    {
        public bool IsApiKey => false;
        public bool IsOAuth => true;
        public Guid? KeyId => null;
        public Guid? OAuthTokenId => tokenId;
        public Guid? OAuthFamilyId => tokenId;
        public Guid? OrganizationId => orgId;
        public System.Collections.Generic.IReadOnlyList<Guid>? AllowedProjectIds => null;
        public System.Collections.Generic.IReadOnlyCollection<string> Scopes => [];
    }

    [Fact]
    public async Task Me_describes_an_oauth_grant_and_its_user()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig, scope: "projects.read");
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        PublicOAuthToken row = rig.Db.PublicOAuthTokens.Single(t => t.Kind == "access");
        MeController controller = new(rig.Db, new OAuthContext(row.Id, rig.Org.Id),
            Options.Create(new PublicApiOptions { Enabled = true }));

        ActionResult result = await controller.Get(default);

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        PublicOAuthMeView view = ok.Value.Should().BeOfType<PublicOAuthMeView>().Subject;
        view.User.Id.Should().Be(rig.User.Id);
        view.Organization.Id.Should().Be(rig.Org.Id);
        view.Scopes.Should().Equal("projects.read");
        view.ActingAs.Type.Should().Be("oauth");
        view.Budget.Should().BeNull();
        tokens.Should().NotBeNull();
    }

    [Fact]
    public async Task Two_parallel_exchanges_of_one_code_yield_exactly_one_token_set()
    {
        string database = Guid.NewGuid().ToString();
        using InferenceApiDbContext db1 = NewDb(database);
        using InferenceApiDbContext db2 = NewDb(database);
        (ApplicationUser user, Organization org) = await SeedCreatorAsync(db1);
        ManualTime time = new();
        PublicOAuthService first = new(db1, time);
        PublicOAuthService second = new(db2, time);

        PublicOAuthAuthorizeValidation validation = first.ValidateAuthorize(AuthorizeRequest());
        validation = await first.BeginConsentAsync(validation, user.Id, org.Id, default);
        PublicOAuthConsentResult consent = await first.DecideConsentAsync(validation.RequestId, user.Id, true, default);
        string code = Uri.UnescapeDataString(consent.RedirectUri!.Split("code=")[1].Split('&')[0]);

        Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> left =
            first.ExchangeAuthorizationCodeAsync(code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        Task<(PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)> right =
            second.ExchangeAuthorizationCodeAsync(code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        (PublicOAuthTokenSet? Tokens, PublicOAuthError? Error)[] results = await Task.WhenAll(left, right);

        results.Count(r => r.Tokens is not null).Should().Be(1, "the code is single use even under a race");
        results.Count(r => r.Error?.Code == "invalid_grant").Should().Be(1);
    }

    [Fact]
    public async Task A_reused_authorization_code_is_refused()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? first, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        first.Should().NotBeNull();
        (PublicOAuthTokenSet? second, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        second.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
    }

    [Fact]
    public async Task An_expired_authorization_code_is_refused()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        rig.Time.Now = rig.Time.Now.AddMinutes(6);
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        tokens.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
    }

    [Theory]
    [InlineData("https://127.0.0.1:8080/callback")]
    [InlineData("http://localhost:8080/callback")]
    [InlineData("http://127.0.0.1:8080/other")]
    [InlineData("http://127.0.0.1.evil.example:8080/callback")]
    [InlineData("http://127.0.0.1:8080/callback?x=1")]
    public void A_non_loopback_redirect_is_refused_by_name(string redirect)
    {
        PublicOAuthAuthorizeValidation result = new PublicOAuthService(NewDb()).ValidateAuthorize(
            AuthorizeRequest(redirect));
        result.IsValid.Should().BeFalse();
        result.Error!.Code.Should().Be("invalid_request");
        result.Error.Redirectable.Should().BeFalse("an unvalidated redirect must never be used");
    }

    [Fact]
    public async Task A_redirect_uri_that_does_not_match_exactly_is_refused_by_the_token_endpoint()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, "http://127.0.0.1:9999/callback", PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        tokens.Should().BeNull();
        error!.Code.Should().Be("invalid_grant");
    }

    [Fact]
    public async Task The_state_is_round_tripped_exactly_and_a_denial_returns_access_denied()
    {
        using Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeValidation validation = rig.OAuth.ValidateAuthorize(
            AuthorizeRequest(state: "opaque-state-value"));
        validation = await rig.OAuth.BeginConsentAsync(validation, rig.User.Id, rig.Org.Id, default);
        PublicOAuthConsentResult denied = await rig.OAuth.DecideConsentAsync(
            validation.RequestId, rig.User.Id, false, default);
        denied.RedirectUri!.Should().Contain("error=access_denied");
        denied.RedirectUri.Should().Contain("state=opaque-state-value");
    }

    [Fact]
    public void Unknown_client_and_scope_are_refused_with_their_named_errors()
    {
        PublicOAuthService oauth = new(NewDb());
        oauth.ValidateAuthorize(AuthorizeRequest(clientId: "someone-else")).Error!.Code
            .Should().Be("unauthorized_client");
        oauth.ValidateAuthorize(AuthorizeRequest(scope: "projects.read.not-a-scope")).Error!.Code
            .Should().Be("invalid_scope");
        oauth.ValidateAuthorize(AuthorizeRequest(responseType: "token")).Error!.Code
            .Should().Be("unsupported_response_type");
    }

    [Fact]
    public async Task Device_flow_pends_then_issues_after_approval()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, PublicOAuthError? createError) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        createError.Should().BeNull();
        device!.UserCode.Should().MatchRegex("^[A-Z]{4}-[A-Z]{4}$");

        (PublicOAuthTokenSet? pending, PublicOAuthError? pendingError) = await rig.OAuth.PollDeviceCodeAsync(
            device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        pending.Should().BeNull();
        pendingError!.Code.Should().Be("authorization_pending");

        (await rig.OAuth.DecideDeviceAsync(device.UserCode, rig.User.Id, rig.Org.Id, true, default)).Should().BeTrue();
        rig.Time.Now = rig.Time.Now.AddSeconds(6);
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.PollDeviceCodeAsync(
            device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        error.Should().BeNull();
        tokens!.Scope.Should().Be("projects.read");
        (await rig.OAuth.VerifyAccessTokenAsync(tokens.AccessToken, default)).Status
            .Should().Be(PublicOAuthTokenStatus.Ok);
    }

    [Fact]
    public async Task Polling_faster_than_the_interval_answers_slow_down()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        (_, PublicOAuthError? first) = await rig.OAuth.PollDeviceCodeAsync(device!.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        first!.Code.Should().Be("authorization_pending");
        (_, PublicOAuthError? second) = await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        second!.Code.Should().Be("slow_down");
    }

    [Fact]
    public async Task A_denied_device_grant_answers_access_denied()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        await rig.OAuth.DecideDeviceAsync(device!.UserCode, rig.User.Id, rig.Org.Id, false, default);
        (_, PublicOAuthError? error) = await rig.OAuth.PollDeviceCodeAsync(device.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        error!.Code.Should().Be("access_denied");
    }

    [Fact]
    public async Task An_expired_device_code_answers_expired_token()
    {
        using Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        rig.Time.Now = rig.Time.Now.AddMinutes(11);
        (_, PublicOAuthError? error) = await rig.OAuth.PollDeviceCodeAsync(device!.DeviceCode, PublicOAuthTokenCodec.ClientId, default);
        error!.Code.Should().Be("expired_token");
    }

    [Fact]
    public async Task Refresh_rotates_and_reusing_the_old_refresh_token_revokes_the_family()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? first, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);

        (PublicOAuthTokenSet? rotated, PublicOAuthError? refreshError) = await rig.OAuth.RefreshAsync(
            first!.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        refreshError.Should().BeNull();
        rotated!.RefreshToken.Should().NotBe(first.RefreshToken);
        (await rig.OAuth.VerifyAccessTokenAsync(rotated.AccessToken, default)).Status
            .Should().Be(PublicOAuthTokenStatus.Ok);
        (await rig.OAuth.VerifyAccessTokenAsync(first.AccessToken, default)).Status
            .Should().Be(PublicOAuthTokenStatus.Ok, "the old access token lives out its short lifetime");

        (PublicOAuthTokenSet? reused, PublicOAuthError? reuseError) = await rig.OAuth.RefreshAsync(
            first.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        reused.Should().BeNull();
        reuseError!.Code.Should().Be("invalid_grant");
        (await rig.OAuth.VerifyAccessTokenAsync(rotated.AccessToken, default)).Status
            .Should().Be(PublicOAuthTokenStatus.Revoked, "reuse revokes the whole family");
    }

    [Fact]
    public async Task A_revoked_token_is_refused()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        await rig.OAuth.RevokeAsync(tokens!.AccessToken, PublicOAuthTokenCodec.ClientId, default);

        (await rig.OAuth.VerifyAccessTokenAsync(tokens.AccessToken, default)).Status
            .Should().Be(PublicOAuthTokenStatus.Revoked);
        (await AuthenticateAsync(rig, tokens.AccessToken)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Scope_escalation_is_refused_at_the_token_endpoint()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig, scope: "projects.read");
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, "projects.read runs.execute", default);
        tokens.Should().BeNull();
        error!.Code.Should().Be("invalid_scope");

        (PublicOAuthTokenSet? issued, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        issued.Should().NotBeNull();
        (_, PublicOAuthError? refreshError) = await rig.OAuth.RefreshAsync(
            issued!.RefreshToken, PublicOAuthTokenCodec.ClientId, "projects.write", default);
        refreshError!.Code.Should().Be("invalid_scope");
    }

    [Fact]
    public async Task A_platform_admins_oauth_token_never_carries_platform_authority()
    {
        using Rig rig = await NewRigAsync();
        rig.User.IsAdmin = true;
        await rig.Db.SaveChangesAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);

        ClaimsPrincipal principal = (await AuthenticateAsync(rig, tokens!.AccessToken)).Principal!;

        principal.FindFirst(AuthClaims.PlatformAdmin)!.Value.Should().Be("false");
        principal.FindFirst(AuthClaims.IsAdminAlias)!.Value.Should().Be("false");
        AuthClaims.ReadPlatformAdmin(principal).Should().BeFalse();
        McpScopeGuard.IsPublicApiCredential(principal).Should().BeTrue();
        MediaEgressCallers.AppSession(principal).Should().BeNull("an OAuth token is a public-API credential, not the app session");
    }

    [Fact]
    public async Task An_oauth_token_is_refused_on_the_admin_api_even_for_a_platform_admin()
    {
        using Rig rig = await NewRigAsync();
        rig.User.IsAdmin = true;
        await rig.Db.SaveChangesAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        ClaimsPrincipal principal = (await AuthenticateAsync(rig, tokens!.AccessToken)).Principal!;

        McpScopeGuard.IsAllowed(principal, "GET", "/api/v1/admin/platform-settings", Array.Empty<McpAllowedRoute>())
            .Should().BeFalse();
        AuthClaims.ReadPlatformAdmin(principal).Should().BeFalse();
    }

    private static string KeyFor(string? peer, string? header, string trusted = "10.0.0.0/8")
    {
        DefaultHttpContext http = new();
        if (peer is not null) http.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(peer);
        if (header is not null) http.Request.Headers["X-Real-IP"] = header;
        return PublicOAuthClientAddress.From(http, new PublicApiTrustedProxies(trusted));
    }

    [Fact]
    public void A_trusted_proxy_peer_with_a_valid_header_keys_on_the_forwarded_client()
    {
        KeyFor("10.0.0.2", "203.0.113.9").Should().Be("203.0.113.9");
        KeyFor("10.0.0.2", "203.0.113.10").Should().NotBe(KeyFor("10.0.0.2", "203.0.113.9"));
    }

    [Fact]
    public void A_trusted_proxy_peer_with_an_unparseable_header_falls_back_to_the_peer()
    {
        KeyFor("10.0.0.2", "not-an-address").Should().Be("10.0.0.2");
    }

    [Fact]
    public void An_untrusted_peer_cannot_choose_its_key_with_the_header()
    {
        KeyFor("198.51.100.7", "203.0.113.9").Should().Be("198.51.100.7");
        KeyFor("198.51.100.7", "203.0.113.10").Should().Be(KeyFor("198.51.100.7", "203.0.113.11"));
    }

    [Fact]
    public void A_private_peer_outside_the_trusted_list_cannot_choose_its_key_with_the_header()
    {
        KeyFor("10.0.0.99", "203.0.113.9", trusted: "10.0.0.2").Should().Be("10.0.0.99");
        KeyFor("172.20.0.5", "203.0.113.9", trusted: "10.0.0.0/8").Should().Be("172.20.0.5");
        KeyFor("127.0.0.1", "203.0.113.9", trusted: "10.0.0.0/8").Should().Be("127.0.0.1");
    }

    [Fact]
    public void An_empty_trusted_list_never_believes_the_header()
    {
        KeyFor("10.0.0.2", "203.0.113.9", trusted: "").Should().Be("10.0.0.2");
        KeyFor("127.0.0.1", "203.0.113.9", trusted: " ").Should().Be("127.0.0.1");
    }

    [Theory]
    [InlineData("10.0.0.2", "10.0.0.2", true)]
    [InlineData("10.0.0.3", "10.0.0.2", false)]
    [InlineData("172.18.5.9", "172.18.0.0/16", true)]
    [InlineData("172.19.0.1", "172.18.0.0/16", false)]
    [InlineData("10.1.2.3", "10.0.0.0/7", true)]
    [InlineData("fd00::7", "fd00::/8", true)]
    [InlineData("fe80::7", "fd00::/8", false)]
    [InlineData("::ffff:10.0.0.2", "10.0.0.2", true)]
    [InlineData("10.0.0.2", "172.18.0.0/16, 10.0.0.2", true)]
    public void The_trusted_list_matches_addresses_and_cidr_ranges(string peer, string trusted, bool expected)
    {
        new PublicApiTrustedProxies(trusted).IsTrusted(System.Net.IPAddress.Parse(peer)).Should().Be(expected);
    }

    [Fact]
    public void A_trusted_host_name_is_resolved_and_resolved_again_after_a_minute()
    {
        ManualTime time = new();
        int calls = 0;
        System.Net.IPAddress[] answer = [System.Net.IPAddress.Parse("172.18.0.4")];
        PublicApiTrustedProxies trusted = new("nginx", time, host =>
        {
            host.Should().Be("nginx");
            calls++;
            return answer;
        });

        trusted.IsTrusted(System.Net.IPAddress.Parse("172.18.0.4")).Should().BeTrue();
        trusted.IsTrusted(System.Net.IPAddress.Parse("172.18.0.5")).Should().BeFalse();
        calls.Should().Be(1, "the answer is cached for a minute");

        answer = [System.Net.IPAddress.Parse("172.18.0.5")];
        time.Now = time.Now.AddMinutes(2);
        trusted.IsTrusted(System.Net.IPAddress.Parse("172.18.0.5")).Should().BeTrue();
        trusted.IsTrusted(System.Net.IPAddress.Parse("172.18.0.4")).Should().BeFalse();
    }

    [Fact]
    public void An_ipv6_client_is_keyed_on_its_64_prefix()
    {
        KeyFor("10.0.0.2", "2001:db8:1:2:aaaa::1").Should().Be(KeyFor("10.0.0.2", "2001:db8:1:2:bbbb::9"));
        KeyFor("10.0.0.2", "2001:db8:1:2::1").Should().NotBe(KeyFor("10.0.0.2", "2001:db8:1:3::1"));
        KeyFor("2001:db8:9:9:1::1", null).Should().Be(KeyFor("2001:db8:9:9:2::2", null));
    }

    [Fact]
    public void Without_a_header_the_peer_is_the_key()
    {
        KeyFor("10.0.0.2", null).Should().Be("10.0.0.2");
        KeyFor(null, null).Should().Be("unknown");
    }

    [Fact]
    public async Task An_admin_users_oauth_token_is_not_given_the_engine_admin_token()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim(AuthClaims.PlatformAdmin, "true"),
            new Claim(AuthClaims.OAuthTokenId, Guid.NewGuid().ToString())
        ], "test"));
        IHttpContextAccessor accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } };
        ReelBolt.Inference.Api.Services.Auth.EngineCallCredential credential = new(
            accessor,
            new ReelBolt.Inference.Api.Services.Auth.EngineAdminTokenIssuer(
                ReelBolt.WorkflowEngine.Tests.EngineJwt.EngineJwtFixture.Config(engineKey: true)),
            null!,
            null!);

        (await credential.ForCurrentCallerAsync(default)).Should().BeNull();
    }

    [Fact]
    public async Task A_token_whose_user_became_a_service_account_is_rejected()
    {
        using Rig rig = await NewRigAsync();
        (string code, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? tokens, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            code, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        (await AuthenticateAsync(rig, tokens!.AccessToken)).Succeeded.Should().BeTrue();

        rig.User.IsServiceAccount = true;
        await rig.Db.SaveChangesAsync();

        AuthenticateResult result = await AuthenticateAsync(rig, tokens.AccessToken);
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Exchange_and_refresh_refuse_to_mint_for_a_service_account()
    {
        using Rig rig = await NewRigAsync();
        (string firstCode, _) = await ApproveAsync(rig);
        (PublicOAuthTokenSet? issued, _) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            firstCode, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        (string secondCode, _) = await ApproveAsync(rig);

        rig.User.IsServiceAccount = true;
        await rig.Db.SaveChangesAsync();

        (PublicOAuthTokenSet? exchanged, PublicOAuthError? exchangeError) = await rig.OAuth.ExchangeAuthorizationCodeAsync(
            secondCode, Redirect, PublicOAuthTokenCodec.ClientId, Verifier, null, default);
        exchanged.Should().BeNull();
        exchangeError.Should().NotBeNull();

        (PublicOAuthTokenSet? refreshed, PublicOAuthError? refreshError) = await rig.OAuth.RefreshAsync(
            issued!.RefreshToken, PublicOAuthTokenCodec.ClientId, null, default);
        refreshed.Should().BeNull();
        refreshError.Should().NotBeNull();
    }
}
