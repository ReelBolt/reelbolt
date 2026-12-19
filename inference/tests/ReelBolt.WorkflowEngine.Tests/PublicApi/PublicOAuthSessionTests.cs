using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Tenancy;
using Xunit;
using static ReelBolt.WorkflowEngine.Tests.ApiKeys.ApiKeyTestSupport;

namespace ReelBolt.WorkflowEngine.Tests.PublicApi;

public class PublicOAuthSessionTests
{
    private const string Redirect = "http://127.0.0.1:53121/callback";
    private const string Verifier = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~";

    private sealed class SessionJwtHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
        IHttpContextAccessor accessor)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(accessor.HttpContext!.Items["jwt"] is ClaimsPrincipal principal
                ? AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name))
                : AuthenticateResult.NoResult());
    }

    private sealed class AcceptingAntiforgery : Microsoft.AspNetCore.Antiforgery.IAntiforgery
    {
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => new("request", "cookie", "field", "header");
        public Microsoft.AspNetCore.Antiforgery.AntiforgeryTokenSet GetTokens(HttpContext httpContext) => GetAndStoreTokens(httpContext);
        public Task<bool> IsRequestValidAsync(HttpContext httpContext) => Task.FromResult(true);
        public Task ValidateRequestAsync(HttpContext httpContext) => Task.CompletedTask;
        public void SetCookieTokenAndHeader(HttpContext httpContext)
        {
        }
    }

    private sealed class Rig
    {
        public required InferenceApiDbContext Db { get; init; }
        public required PublicOAuthService OAuth { get; init; }
        public required ApplicationUser User { get; init; }
        public required Organization Org { get; init; }
        public required ServiceProvider Services { get; init; }
    }

    private static async Task<Rig> NewRigAsync()
    {
        InferenceApiDbContext db = NewDb();
        (ApplicationUser user, Organization org) = await SeedCreatorAsync(db, OrganizationRole.Owner);
        user.MustChangePassword = false;
        await db.SaveChangesAsync();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, SessionJwtHandler>("Bearer", _ => { });
        return new Rig { Db = db, OAuth = new PublicOAuthService(db, TimeProvider.System), User = user, Org = org, Services = services.BuildServiceProvider() };
    }

    private static ClaimsPrincipal Principal(Rig rig, params Claim[] extra)
    {
        Claim[] baseClaims =
        [
            new Claim("sub", rig.User.Id.ToString()),
            new Claim(AuthClaims.Organization, rig.Org.Id.ToString())
        ];
        return new ClaimsPrincipal(new ClaimsIdentity([.. baseClaims, .. extra], "test"));
    }

    public static TheoryData<string> Refused =>
        ["api_key", "oauth_token", "scoped_mcp_token", "engine_actor", "service_account"];

    private static async Task<ClaimsPrincipal> PrincipalFor(Rig rig, string kind)
    {
        if (kind == "service_account")
        {
            rig.User.IsServiceAccount = true;
            await rig.Db.SaveChangesAsync();
            return Principal(rig);
        }

        return kind switch
        {
            "api_key" => Principal(rig, new Claim(AuthClaims.ApiKeyId, Guid.NewGuid().ToString())),
            "oauth_token" => Principal(rig, new Claim(AuthClaims.OAuthTokenId, Guid.NewGuid().ToString())),
            "scoped_mcp_token" => Principal(rig, new Claim(AuthClaims.Scope, "projects.read")),
            _ => Principal(rig,
                new Claim(OnBehalfOfTokenIssuer.ActorClaim, OnBehalfOfTokenIssuer.ActorValue),
                new Claim(OnBehalfOfTokenIssuer.ExecutionIdClaim, Guid.NewGuid().ToString()))
        };
    }

    private static PublicOAuthAuthorizeController Controller(Rig rig, ClaimsPrincipal principal)
    {
        DefaultHttpContext http = new() { RequestServices = rig.Services, User = principal };
        http.Items["jwt"] = principal;
        rig.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        http.Request.Host = new HostString("app.example.com");
        http.Request.Headers.Origin = "https://app.example.com";
        return new PublicOAuthAuthorizeController(
            rig.OAuth, new PublicOAuthAttemptLimiter(), rig.Db, new PublicApiTrustedProxies(""), new AcceptingAntiforgery())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static void AssertRefused(IActionResult result)
    {
        ContentResult page = result.Should().BeOfType<ContentResult>().Subject;
        page.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        page.Content.Should().Contain(PublicOAuthAuthorizeController.SessionRequiredCode);
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task The_consent_approval_refuses_anything_but_a_dashboard_session(string kind)
    {
        Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeController controller = Controller(rig, await PrincipalFor(rig, kind));

        AssertRefused(await controller.Consent(Guid.NewGuid(), "approve", default));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task The_consent_page_refuses_anything_but_a_dashboard_session(string kind)
    {
        Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeController controller = Controller(rig, await PrincipalFor(rig, kind));

        AssertRefused(await controller.Authorize(
            "code", PublicOAuthTokenCodec.ClientId, Redirect, "projects.read", "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256", default));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task The_device_approval_refuses_anything_but_a_dashboard_session(string kind)
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        PublicOAuthAuthorizeController controller = Controller(rig, await PrincipalFor(rig, kind));

        AssertRefused(await controller.DecideDevice(device!.UserCode, "approve", "yes", default));
        AssertRefused(await controller.Device(device.UserCode, default));
        rig.Db.PublicOAuthDeviceCodes.Any(d => d.UserId != null).Should().BeFalse();
    }

    [Fact]
    public async Task A_dashboard_session_still_approves_consent_and_device_codes()
    {
        Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));

        IActionResult page = await controller.Authorize(
            "code", PublicOAuthTokenCodec.ClientId, Redirect, "projects.read", "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256", default);
        page.Should().BeOfType<ContentResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);

        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        IActionResult approved = await controller.DecideDevice(device!.UserCode, "approve", "yes", default);
        approved.Should().BeOfType<ContentResult>().Which.Content.Should().Contain("Approved");
    }

    [Fact]
    public async Task The_device_page_shows_the_client_scopes_and_time_before_approval()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read runs.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));

        string html = (await controller.Device(device!.UserCode, default)).Should().BeOfType<ContentResult>().Subject.Content!;

        html.Should().Contain("ReelBolt CLI").And.Contain("projects.read").And.Contain("runs.read")
            .And.Contain("Requested at").And.Contain("Only approve a code you started yourself");
        html.Should().Contain("name=\"confirm_code\"");
    }

    [Fact]
    public async Task Approving_a_device_code_needs_the_terminal_match_confirmation()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));

        ContentResult unconfirmed = (ContentResult)await controller.DecideDevice(device!.UserCode, "approve", null, default);
        unconfirmed.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        rig.Db.PublicOAuthDeviceCodes.Any(d => d.UserId != null).Should().BeFalse();

        ContentResult confirmed = (ContentResult)await controller.DecideDevice(device.UserCode, "approve", "yes", default);
        confirmed.Content.Should().Contain("Approved");
    }

    [Fact]
    public async Task A_prefilled_verification_uri_complete_still_requires_the_terminal_match_confirmation()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        string prefilled = device!.VerificationUriComplete.Split("user_code=")[1];
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));

        string html = ((ContentResult)await controller.Device(Uri.UnescapeDataString(prefilled), default)).Content!;
        html.Should().Contain("name=\"confirm_code\"").And.NotContain("name=\"confirm_code\" value=\"yes\" checked");

        ((ContentResult)await controller.DecideDevice(device.UserCode, "approve", null, default)).StatusCode
            .Should().Be(StatusCodes.Status400BadRequest);
        rig.Db.PublicOAuthDeviceCodes.Any(d => d.UserId != null).Should().BeFalse();
    }

    [Fact]
    public async Task Denying_a_device_code_needs_no_confirmation()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));

        ((ContentResult)await controller.DecideDevice(device!.UserCode, "deny", null, default)).Content.Should().Contain("Denied");
    }

    [Fact]
    public async Task No_session_redirects_to_sign_in()
    {
        Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeController controller = Controller(rig, new ClaimsPrincipal(new ClaimsIdentity()));
        controller.HttpContext.Items.Remove("jwt");

        (await controller.Consent(Guid.NewGuid(), "approve", default)).Should().BeOfType<RedirectResult>();
    }

    private static async Task<string> ConsentHtmlAsync(Rig rig, Action<HttpRequest>? shape = null)
    {
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));
        shape?.Invoke(controller.HttpContext.Request);
        IActionResult page = await controller.Authorize(
            "code", PublicOAuthTokenCodec.ClientId, Redirect, "projects.read", "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256", default);
        return page.Should().BeOfType<ContentResult>().Subject.Content!;
    }

    [Fact]
    public async Task The_consent_page_stays_english_with_no_locale_signal()
    {
        Rig rig = await NewRigAsync();

        string html = await ConsentHtmlAsync(rig);

        html.Should().Contain("<html lang=\"en\">").And.Contain("Authorize ReelBolt CLI").And.Contain(">Approve<").And.Contain(">Deny<");
    }

    [Fact]
    public async Task The_consent_page_follows_the_locale_cookie()
    {
        Rig rig = await NewRigAsync();

        string html = await ConsentHtmlAsync(rig, r => r.Headers.Cookie = "rb_locale=it");

        html.Should().Contain("<html lang=\"it\">").And.Contain("Autorizza la CLI di ReelBolt").And.Contain(">Approva<").And.Contain(">Nega<")
            .And.NotContain("Authorize ReelBolt CLI");
    }

    [Fact]
    public async Task The_consent_page_follows_accept_language_when_there_is_no_cookie()
    {
        Rig rig = await NewRigAsync();

        string html = await ConsentHtmlAsync(rig, r => r.Headers.AcceptLanguage = "it-IT,it;q=0.9,en;q=0.8");

        html.Should().Contain("<html lang=\"it\">").And.Contain(">Approva<");
    }

    [Fact]
    public async Task The_saved_user_locale_beats_the_cookie()
    {
        Rig rig = await NewRigAsync();
        rig.User.Locale = "it";
        await rig.Db.SaveChangesAsync();

        string html = await ConsentHtmlAsync(rig, r => r.Headers.Cookie = "rb_locale=en");

        html.Should().Contain("<html lang=\"it\">").And.Contain(">Approva<");
    }

    [Fact]
    public async Task An_unsupported_locale_cookie_falls_back_to_english()
    {
        Rig rig = await NewRigAsync();

        string html = await ConsentHtmlAsync(rig, r => r.Headers.Cookie = "rb_locale=xx");

        html.Should().Contain("<html lang=\"en\">").And.Contain(">Approve<");
    }

    [Fact]
    public async Task The_device_pages_are_italian_for_an_italian_locale()
    {
        Rig rig = await NewRigAsync();
        (PublicOAuthDeviceCodeResponse? device, _) = await rig.OAuth.CreateDeviceCodeAsync(
            PublicOAuthTokenCodec.ClientId, "projects.read", "https://reelbolt.example/api/public/v1/oauth/device", default);
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));
        controller.HttpContext.Request.Headers.Cookie = "rb_locale=it";

        string entry = ((ContentResult)await controller.Device(null, default)).Content!;
        string confirm = ((ContentResult)await controller.Device(device!.UserCode, default)).Content!;
        string unconfirmed = ((ContentResult)await controller.DecideDevice(device.UserCode, "approve", null, default)).Content!;
        string approved = ((ContentResult)await controller.DecideDevice(device.UserCode, "approve", "yes", default)).Content!;

        entry.Should().Contain("<html lang=\"it\">").And.Contain("Collega un dispositivo").And.Contain("Continua").And.NotContain("Connect a device");
        confirm.Should().Contain("<html lang=\"it\">").And.Contain("Richiesta il").And.Contain(">Approva<").And.NotContain("Requested at");
        unconfirmed.Should().Contain("Conferma che il codice corrisponda");
        approved.Should().Contain("Approvato. Puoi tornare al terminale.");
    }

    [Fact]
    public async Task The_authorization_error_page_is_italian_for_an_italian_locale()
    {
        Rig rig = await NewRigAsync();
        PublicOAuthAuthorizeController controller = Controller(rig, Principal(rig));
        controller.HttpContext.Request.Headers.Cookie = "rb_locale=it";

        string html = ((ContentResult)await controller.Authorize(
            "code", "unknown-client", Redirect, "projects.read", "s",
            PublicOAuthTokenCodec.ChallengeFor(Verifier), "S256", default)).Content!;

        html.Should().Contain("<html lang=\"it\">").And.Contain("Autorizzazione non riuscita");
    }
}
