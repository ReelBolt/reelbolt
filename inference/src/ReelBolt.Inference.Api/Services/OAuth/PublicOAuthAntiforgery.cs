using Microsoft.AspNetCore.Antiforgery;

namespace ReelBolt.Inference.Api.Services.OAuth;

/// <summary>
/// The anti-forgery settings of the two browser forms (consent and device approval): a Strict, HTTP-only cookie
/// and a hidden form field, so a cross-site POST cannot approve a grant on the signed-in user's behalf.
/// </summary>
public static class PublicOAuthAntiforgery
{
    public const string CookieName = "reelbolt-oauth-csrf";
    public const string FormFieldName = "__RequestVerificationToken";

    public static void Configure(AntiforgeryOptions options)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.FormFieldName = FormFieldName;
    }
}
