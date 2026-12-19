using System.Globalization;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Auth;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Shared.Auth;
using ReelBolt.Shared.Data.Models;

namespace ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;

/// <summary>
/// The two browser-facing steps: the consent page for the PKCE loopback flow and the verification page
/// for the device flow. Both read the dashboard session the browser already carries (nginx turns its
/// cookie into the Authorization header); a missing session redirects to the dashboard sign-in with a
/// return path. The pages are served by the API so the CLI has no browser integration of its own.
/// </summary>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("api/public/v1/oauth")]
public sealed class PublicOAuthAuthorizeController(
    IPublicOAuthService oauth,
    PublicOAuthAttemptLimiter limiter,
    InferenceApiDbContext db,
    PublicApiTrustedProxies trustedProxies,
    IAntiforgery antiforgery) : ControllerBase
{
    public const string SessionRequiredCode = "dashboard_session_required";
    public const string CsrfFailedCode = "csrf_validation_failed";

    private PublicOAuthPageText? pageText;

    private PublicOAuthPageText Text => pageText ??= PublicOAuthPageText.For(RequestLocale());

    private string? RequestLocale() =>
        (Request.Cookies.TryGetValue(PublicOAuthPageText.CookieName, out string? cookie) ? PublicOAuthPageText.Normalize(cookie) : null)
        ?? PublicOAuthPageText.FromAcceptLanguage(Request.Headers.AcceptLanguage.ToString());

    private string CallerIp => PublicOAuthClientAddress.From(HttpContext, trustedProxies);

    [HttpGet("authorize")]
    public async Task<IActionResult> Authorize(
        [FromQuery] string? response_type,
        [FromQuery] string? client_id,
        [FromQuery] string? redirect_uri,
        [FromQuery] string? scope,
        [FromQuery] string? state,
        [FromQuery] string? code_challenge,
        [FromQuery] string? code_challenge_method,
        CancellationToken ct)
    {
        PublicOAuthAuthorizeValidation validation = oauth.ValidateAuthorize(
            new PublicOAuthAuthorizeRequest(response_type, client_id, redirect_uri, scope, state, code_challenge, code_challenge_method));
        if (!validation.IsValid)
        {
            PublicOAuthError error = validation.Error!;
            return error.Redirectable
                ? Redirect(AddError(validation.RedirectUri, validation.State, error.Code))
                : Page(StatusCodes.Status400BadRequest, ErrorPage(error.Code));
        }

        PublicOAuthSession? session = await SessionAsync(ct);
        if (session is null) return Redirect(SignInUrl());
        if (session.Refused) return SessionRefusal();
        if (session.GatePath is { } gate) return GateRedirect(gate, OwnPathAndQuery());
        (Guid userId, Guid organizationId) = (session.UserId, session.OrganizationId);

        validation = await oauth.BeginConsentAsync(validation, userId, organizationId, ct);
        return Page(StatusCodes.Status200OK, ConsentPage(validation.RequestId, validation.Scopes, FormToken()),
            PublicOAuthPageTheme.LoopbackForms(validation.RedirectUri));
    }

    [HttpPost("authorize/consent")]
    public async Task<IActionResult> Consent(
        [FromForm] Guid request_id, [FromForm] string? decision, CancellationToken ct)
    {
        PublicOAuthSession? session = await SessionAsync(ct);
        if (session is null) return Redirect(SignInUrl(await PendingAuthorizeUrlAsync(request_id, null, ct)));
        if (session.Refused) return SessionRefusal();
        if (await CsrfRefusalAsync() is { } csrf) return csrf;
        Guid userId = session.UserId;
        if (session.GatePath is { } gate) return GateRedirect(gate, await PendingAuthorizeUrlAsync(request_id, userId, ct));

        bool approve = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase);
        PublicOAuthConsentResult result = await oauth.DecideConsentAsync(request_id, userId, approve, ct);
        if (result.Error is not null)
            return Page(StatusCodes.Status400BadRequest, ErrorPage(result.Error.Code));
        return Redirect(result.RedirectUri!);
    }

    [HttpGet("device")]
    public async Task<IActionResult> Device([FromQuery] string? user_code, CancellationToken ct)
    {
        PublicOAuthSession? session = await SessionAsync(ct);
        if (session is null) return Redirect(SignInUrl());
        if (session.Refused) return SessionRefusal();
        if (session.GatePath is { } gate) return GateRedirect(gate, OwnPathAndQuery());
        if (string.IsNullOrWhiteSpace(user_code))
            return Page(StatusCodes.Status200OK, DeviceEntryPage(notice: null), PublicOAuthPageTheme.SameOriginForms);
        string code = PublicOAuthTokenCodec.NormalizeUserCode(user_code);
        string? codeHash = PublicOAuthTokenCodec.HashUserCode(code);
        if (!limiter.TryAcquire("verify-ip", CallerIp, 20, TimeSpan.FromMinutes(1))
            || !limiter.TryAcquire("verify-code", codeHash, 10, TimeSpan.FromMinutes(1)))
            return Page(StatusCodes.Status429TooManyRequests, ErrorPage("too_many_requests"));
        PublicOAuthDeviceGrant? grant = await oauth.FindDeviceGrantAsync(code, ct);
        return grant is null
            ? Page(StatusCodes.Status200OK, DeviceEntryPage(Text.InvalidCode), PublicOAuthPageTheme.SameOriginForms)
            : Page(StatusCodes.Status200OK, DeviceConfirmPage(grant, code, FormToken()), PublicOAuthPageTheme.SameOriginForms);
    }

    [HttpPost("device")]
    public async Task<IActionResult> DecideDevice(
        [FromForm] string? user_code, [FromForm] string? decision, [FromForm] string? confirm_code, CancellationToken ct)
    {
        PublicOAuthSession? session = await SessionAsync(ct);
        if (session is null) return Redirect(SignInUrl(DevicePath(user_code)));
        if (session.Refused) return SessionRefusal();
        if (await CsrfRefusalAsync() is { } csrf) return csrf;
        if (session.GatePath is { } gate) return GateRedirect(gate, DevicePath(user_code));
        (Guid userId, Guid organizationId) = (session.UserId, session.OrganizationId);
        string? codeHash = string.IsNullOrWhiteSpace(user_code) ? null : PublicOAuthTokenCodec.HashUserCode(user_code);
        if (!limiter.TryAcquire("verify-ip", CallerIp, 10, TimeSpan.FromMinutes(1))
            || (codeHash is not null && !limiter.TryAcquire("verify-code", codeHash, 5, TimeSpan.FromMinutes(1))))
            return Page(StatusCodes.Status429TooManyRequests, ErrorPage("too_many_requests"));
        bool approve = string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase);
        string normalized = PublicOAuthTokenCodec.NormalizeUserCode(user_code);
        if (approve && !string.Equals(confirm_code, "yes", StringComparison.Ordinal))
        {
            PublicOAuthDeviceGrant? pending = await oauth.FindDeviceGrantAsync(normalized, ct);
            return pending is null
                ? Page(StatusCodes.Status200OK, DeviceEntryPage(Text.InvalidCode), PublicOAuthPageTheme.SameOriginForms)
                : Page(StatusCodes.Status400BadRequest,
                    DeviceConfirmPage(pending, normalized, FormToken(), Text.ConfirmMatch), PublicOAuthPageTheme.SameOriginForms);
        }

        bool decided = await oauth.DecideDeviceAsync(user_code, userId, organizationId, approve, ct);
        bool roleRefused = !decided && approve && await oauth.RoleRefusesDeviceAsync(user_code, userId, organizationId, ct);
        string notice = decided
            ? approve ? Text.Approved : Text.Denied
            : roleRefused
                ? Text.RoleRefused
                : Text.InvalidCode;
        return Page(StatusCodes.Status200OK, DeviceEntryPage(notice), PublicOAuthPageTheme.SameOriginForms);
    }

    private const string ChangePasswordPath = "/app/change-password";
    private const string AcceptTermsPath = "/app/accept-terms";

    private sealed record PublicOAuthSession(Guid UserId, Guid OrganizationId, bool Refused, string? GatePath = null);

    private static readonly PublicOAuthSession RefusedSession = new(Guid.Empty, Guid.Empty, true);

    private static bool IsNotADashboardSession(ClaimsPrincipal principal) =>
        McpScopeGuard.IsPublicApiCredential(principal)
        || McpScopeGuard.IsScoped(principal)
        || EngineTokenAuthentication.CarriesEngineActor(principal)
        || principal.HasClaim(c => c.Type == OnBehalfOfTokenIssuer.ExecutionIdClaim);

    private async Task<PublicOAuthSession?> SessionAsync(CancellationToken ct)
    {
        if (IsNotADashboardSession(User) || EngineTokenAuthentication.IsEnginePrincipal(HttpContext))
            return RefusedSession;

        AuthenticateResult jwt = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
        if (!jwt.Succeeded || jwt.Principal is not { } principal) return null;
        if (IsNotADashboardSession(principal)) return RefusedSession;
        string? subject = principal.FindFirstValue("sub") ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(subject, out Guid userId)) return null;
        if (AuthClaims.ReadOrganizationId(principal) is not Guid organizationId) return null;

        var user = await db.ApplicationUsers.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsServiceAccount, u.MustChangePassword, u.Locale })
            .FirstOrDefaultAsync(ct);
        if (user is null) return null;
        if (user.IsServiceAccount) return RefusedSession;
        if (PublicOAuthPageText.Normalize(user.Locale) is { } savedLocale) pageText = PublicOAuthPageText.For(savedLocale);
        bool claimsPasswordChange = principal.FindAll("mustChangePassword")
            .Any(c => string.Equals(c.Value, bool.TrueString, StringComparison.OrdinalIgnoreCase));
        string? gatePath = claimsPasswordChange || user.MustChangePassword
            ? ChangePasswordPath
            : await TermsAcceptanceIsDueAsync(userId, ct) ? AcceptTermsPath : null;
        return new PublicOAuthSession(userId, organizationId, false, gatePath);
    }

    private async Task<bool> TermsAcceptanceIsDueAsync(Guid userId, CancellationToken ct)
    {
        string? published = await db.LegalDocumentVersions.AsNoTracking()
            .Where(d => d.Document == LegalDocument.Terms)
            .Select(d => d.Version)
            .FirstOrDefaultAsync(ct);
        published = published?.Trim();
        if (string.IsNullOrEmpty(published)) return false;
        string? accepted = await db.LegalAcceptances.AsNoTracking()
            .Where(a => a.UserId == userId && a.Document == LegalDocument.Terms)
            .OrderByDescending(a => a.AcceptedAt).ThenByDescending(a => a.Id)
            .Select(a => a.Version)
            .FirstOrDefaultAsync(ct);
        return !string.Equals(accepted, published, StringComparison.Ordinal);
    }

    private IActionResult GateRedirect(string gatePath, string? next) =>
        Redirect(next is null ? gatePath : gatePath + "?next=" + Uri.EscapeDataString(next));

    private string OwnPathAndQuery() => Request.Path + Request.QueryString;

    private static string DevicePath(string? userCode)
    {
        string normalized = PublicOAuthTokenCodec.NormalizeUserCode(userCode);
        return normalized.Length == 0
            ? PublicOAuthGrantTypes.VerificationPath
            : PublicOAuthGrantTypes.VerificationPath + "?user_code=" + Uri.EscapeDataString(normalized);
    }

    private async Task<string?> PendingAuthorizeUrlAsync(Guid requestId, Guid? userId, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        var row = await db.PublicOAuthAuthorizationCodes.AsNoTracking()
            .Where(r => r.Id == requestId && (userId == null || r.UserId == userId)
                && r.ConsumedAt == null && r.CodeHash == null && r.ExpiresAt > now)
            .Select(r => new { r.ClientId, r.RedirectUri, r.Scope, r.State, r.CodeChallenge })
            .FirstOrDefaultAsync(ct);
        return row is null
            ? null
            : "/api/public/v1/oauth/authorize?response_type=code&client_id=" + Uri.EscapeDataString(row.ClientId)
                + "&redirect_uri=" + Uri.EscapeDataString(row.RedirectUri)
                + "&scope=" + Uri.EscapeDataString(row.Scope)
                + "&state=" + Uri.EscapeDataString(row.State)
                + "&code_challenge=" + Uri.EscapeDataString(row.CodeChallenge)
                + "&code_challenge_method=S256";
    }

    private string FormToken() => antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? string.Empty;

    private bool IsSameOriginPost()
    {
        string origin = Request.Headers.Origin.ToString();
        string source = origin.Length > 0 ? origin : Request.Headers.Referer.ToString();
        if (!Uri.TryCreate(source, UriKind.Absolute, out Uri? uri)) return false;
        if (ConfiguredPublicOrigin() is { } expected)
        {
            return string.Equals(uri.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(uri.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
                && uri.Port == expected.Port;
        }
        if (!string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.Scheme == Uri.UriSchemeHttp && Request.IsHttps) return false;
        int expectedPort = Request.Host.Port ?? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80);
        return uri.Port == expectedPort;
    }

    private Uri? ConfiguredPublicOrigin()
    {
        IConfiguration? configuration = HttpContext.RequestServices.GetService<IConfiguration>();
        if (configuration is null) return null;
        foreach (string key in new[] { "OutputLinks:PublicBaseUrl", "CloudStorage:PublicBaseUrl" })
        {
            string? value = configuration[key];
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                return uri;
        }
        return null;
    }

    private async Task<IActionResult?> CsrfRefusalAsync()
    {
        if (!IsSameOriginPost()) return Page(StatusCodes.Status403Forbidden, ErrorPage(CsrfFailedCode));
        try
        {
            await antiforgery.ValidateRequestAsync(HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return Page(StatusCodes.Status403Forbidden, ErrorPage(CsrfFailedCode));
        }
        return null;
    }

    private IActionResult SessionRefusal() => Page(StatusCodes.Status403Forbidden, ErrorPage(SessionRequiredCode));

    private string SignInUrl(string? returnTo = null) =>
        PublicOAuthGrantTypes.SignInPath + "?next=" + Uri.EscapeDataString(returnTo ?? Request.Path + Request.QueryString);

    private static string AddError(string redirectUri, string state, string error) =>
        redirectUri + "?error=" + Uri.EscapeDataString(error) + "&state=" + Uri.EscapeDataString(state);

    private IActionResult Redirect(string location) => new RedirectResult(location, permanent: false);

    private IActionResult Page(int status, string html, string formAction = PublicOAuthPageTheme.NoForms)
    {
        Response.Headers.ContentSecurityPolicy = PublicOAuthPageTheme.ContentSecurityPolicy(formAction);
        return new ContentResult { StatusCode = status, Content = html, ContentType = "text/html; charset=utf-8" };
    }

    private string Layout(string title, string body) => $"""
        <!doctype html>
        <html lang="{Text.HtmlLang}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="light dark">
        <title>{Html(title)}</title><style>{PublicOAuthPageTheme.Style}</style></head>
        <body><main>{PublicOAuthPageTheme.BrandMark}<h1>ReelBolt</h1><h2>{Html(title)}</h2>{body}</main></body></html>
        """;

    private string ConsentPage(Guid requestId, IReadOnlyList<string> scopes, string formToken)
    {
        string items = string.Join("", scopes.Select(s => $"<li><code>{Html(s)}</code></li>"));
        string form = $"""
            <form method="post" action="/api/public/v1/oauth/authorize/consent">
            <input type="hidden" name="__RequestVerificationToken" value="{Html(formToken)}">
            <input type="hidden" name="request_id" value="{requestId}">
            <p>{Text.ConsentAsking}</p>
            <ul>{items}</ul>
            <button type="submit" name="decision" value="approve">{Text.Approve}</button>
            <button type="submit" class="quiet" name="decision" value="deny">{Text.Deny}</button>
            </form>
            """;
        return Layout(Text.ConsentTitle, $"<p>{Text.ConsentSignedIn}</p>{form}");
    }

    private string DeviceEntryPage(string? notice)
    {
        string noticeHtml = notice is null ? "" : $"<p class='notice'><strong>{Html(notice)}</strong></p>";
        string form = $"""
            <form method="get" action="/api/public/v1/oauth/device">
            <p><label>{Text.DeviceCodeLabel}<br>
            <input name="user_code" autocomplete="off" required></label></p>
            <button type="submit">{Text.Continue}</button>
            </form>
            """;
        return Layout(Text.DeviceTitle, $"{noticeHtml}<p>{Text.DeviceCodeIntro}</p>{form}");
    }

    private string DeviceConfirmPage(PublicOAuthDeviceGrant grant, string userCode, string formToken, string? notice = null)
    {
        string noticeHtml = notice is null ? "" : $"<p class='notice'><strong>{Html(notice)}</strong></p>";
        string clientName = string.Equals(grant.ClientId, PublicOAuthTokenCodec.ClientId, StringComparison.Ordinal)
            ? "ReelBolt CLI"
            : grant.ClientId;
        string scopes = string.Join("", grant.Scope
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => $"<li><code>{Html(s)}</code></li>"));
        string created = DateTime.SpecifyKind(grant.CreatedAt, DateTimeKind.Utc).ToString("u", CultureInfo.InvariantCulture);
        string body = $"""
            {noticeHtml}
            <p><strong>{Html(clientName)}</strong> {Text.SignInRequest}</p>
            <p>{Text.RequestedAt} {Html(created)}.</p>
            <p>{Text.PermissionsIntro}</p><ul>{scopes}</ul>
            <p><strong>{Text.OnlyApprove}</strong> {Text.DenyHint}</p>
            <form method="post" action="/api/public/v1/oauth/device">
            <input type="hidden" name="__RequestVerificationToken" value="{Html(formToken)}">
            <input type="hidden" name="user_code" value="{Html(userCode)}">
            <p>{Text.CodeLabel} <code>{Html(userCode)}</code></p>
            <p><label><input type="checkbox" name="confirm_code" value="yes"> {Text.CodeMatches}</label></p>
            <button type="submit" name="decision" value="approve">{Text.Approve}</button>
            <button type="submit" class="quiet" name="decision" value="deny">{Text.Deny}</button>
            </form>
            """;
        return Layout(Text.DeviceTitle, body);
    }

    private string ErrorPage(string code) =>
        Layout(Text.ErrorTitle, $"<p>{Text.ErrorBody}</p><p><code>{Html(code)}</code></p>");

    private static string Html(string value) => WebUtility.HtmlEncode(value);
}
