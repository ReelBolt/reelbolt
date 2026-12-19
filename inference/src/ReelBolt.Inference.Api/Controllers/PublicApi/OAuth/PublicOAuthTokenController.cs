using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using ReelBolt.Inference.Api.Services.OAuth;
using ReelBolt.Inference.Api.Services.PublicApi;

namespace ReelBolt.Inference.Api.Controllers.PublicApi.OAuth;

/// <summary>
/// The public CLI's token endpoints: device-code issuance, the token endpoint (authorization_code,
/// refresh_token and device_code grants) and revocation. Anonymous by design; every response is a
/// generic OAuth error, so neither a token nor a user can be enumerated.
/// </summary>
[ApiController]
[AllowAnonymous]
[ApiExplorerSettings(GroupName = PublicApiControllerBase.DocumentName)]
[Route("api/public/v1/oauth")]
public sealed class PublicOAuthTokenController(
    IPublicOAuthService oauth,
    PublicOAuthAttemptLimiter limiter,
    PublicApiTrustedProxies trustedProxies,
    IConfiguration configuration) : ControllerBase
{
    private string CallerIp => PublicOAuthClientAddress.From(HttpContext, trustedProxies);

    [PublicOperationId("oauth.deviceCode.create")]
    [HttpPost("device/code")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> DeviceCode([FromForm] string? client_id, [FromForm] string? scope, CancellationToken ct)
    {
        NoStore();
        if (!limiter.TryAcquire("device", CallerIp, 10, TimeSpan.FromMinutes(1))) return RateLimited();
        string verificationUri = $"{PublicOrigin()}{PublicOAuthGrantTypes.VerificationPath}";
        (PublicOAuthDeviceCodeResponse? response, PublicOAuthError? error) =
            await oauth.CreateDeviceCodeAsync(client_id, scope, verificationUri, ct);
        if (error is not null) return Error(error);
        return new JsonResult(new PublicOAuthDeviceCodeBody(
            response!.DeviceCode, response.UserCode, response.VerificationUri,
            response.VerificationUriComplete, response.ExpiresIn, response.Interval));
    }

    private string PublicOrigin() =>
        AbsoluteOrigin(configuration["OutputLinks:PublicBaseUrl"])
        ?? AbsoluteOrigin(configuration["CloudStorage:PublicBaseUrl"])
        ?? $"{Request.Scheme}://{Request.Host}";

    private static string? AbsoluteOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim().TrimEnd('/');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? trimmed
            : null;
    }

    [PublicOperationId("oauth.token.create")]
    [HttpPost("token")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Token(
        [FromForm] string? grant_type,
        [FromForm] string? code,
        [FromForm] string? redirect_uri,
        [FromForm] string? client_id,
        [FromForm] string? code_verifier,
        [FromForm] string? refresh_token,
        [FromForm] string? device_code,
        [FromForm] string? scope,
        CancellationToken ct)
    {
        NoStore();
        if (!limiter.TryAcquire("token", CallerIp, 30, TimeSpan.FromMinutes(1))) return RateLimited();
        (PublicOAuthTokenSet? tokens, PublicOAuthError? error) = grant_type switch
        {
            PublicOAuthGrantTypes.AuthorizationCode =>
                await oauth.ExchangeAuthorizationCodeAsync(code, redirect_uri, client_id, code_verifier, scope, ct),
            PublicOAuthGrantTypes.RefreshToken => await oauth.RefreshAsync(refresh_token, client_id, scope, ct),
            PublicOAuthGrantTypes.DeviceCode => await oauth.PollDeviceCodeAsync(device_code, client_id, ct),
            _ => (null, new PublicOAuthError("unsupported_grant_type", "The grant type is not supported."))
        };
        if (error is not null) return Error(error);
        return new JsonResult(new PublicOAuthTokenBody(
            tokens!.AccessToken, "Bearer", tokens.ExpiresIn, tokens.RefreshToken, tokens.Scope));
    }

    [PublicOperationId("oauth.revoke")]
    [HttpPost("revoke")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<IActionResult> Revoke(
        [FromForm] string? token, [FromForm] string? client_id, CancellationToken ct)
    {
        await oauth.RevokeAsync(token, client_id, ct);
        return Ok();
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private IActionResult RateLimited()
    {
        Response.Headers.RetryAfter = "60";
        Response.Headers["RateLimit-Reset"] = "60";
        return StatusCode(StatusCodes.Status429TooManyRequests,
            new PublicOAuthErrorBody("too_many_requests", "Too many attempts. Try again later."));
    }

    private IActionResult Error(PublicOAuthError error)
    {
        int status = error.Code == "invalid_client"
            ? StatusCodes.Status401Unauthorized
            : StatusCodes.Status400BadRequest;
        return StatusCode(status, new PublicOAuthErrorBody(error.Code, error.Description));
    }
}

/// <summary>The token endpoint's success body (RFC 6749 section 5.1).</summary>
public sealed record PublicOAuthTokenBody(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("scope")] string Scope);

/// <summary>The device authorization response (RFC 8628 section 3.2).</summary>
public sealed record PublicOAuthDeviceCodeBody(
    [property: JsonPropertyName("device_code")] string DeviceCode,
    [property: JsonPropertyName("user_code")] string UserCode,
    [property: JsonPropertyName("verification_uri")] string VerificationUri,
    [property: JsonPropertyName("verification_uri_complete")] string VerificationUriComplete,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("interval")] int Interval);

/// <summary>An OAuth refusal (RFC 6749 section 5.2): a named code and a human description.</summary>
public sealed record PublicOAuthErrorBody(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("error_description")] string ErrorDescription);
