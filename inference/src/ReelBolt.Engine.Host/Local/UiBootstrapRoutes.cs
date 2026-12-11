using System.Net;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace ReelBolt.Engine.Host.Local;

internal static class UiBootstrapRoutes
{
    public const string MintPath = "/api/public/v1/ui/bootstrap-code";
    public const string RedeemPath = "/app/bootstrap";
    public const string DefaultNext = "/app/editor/local/";
    private const int MaxNextLength = 512;

    public static void Map(WebApplication app, UiBootstrap bootstrap) =>
        app.MapPost(MintPath, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { code = bootstrap.Mint(), expiresInSeconds = bootstrap.ExpiresInSeconds });
        });

    public static bool IsNextAcceptable(string? next)
    {
        if (next is null || next.Length > MaxNextLength || !next.StartsWith("/app/", StringComparison.Ordinal))
        {
            return false;
        }

        var current = next;
        for (var round = 0; round < 4; round++)
        {
            if (!IsCleanForm(current))
            {
                return false;
            }

            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (decoded == current)
            {
                return true;
            }

            current = decoded;
        }

        return false;
    }

    private static bool IsCleanForm(string value)
    {
        if (!value.StartsWith("/app/", StringComparison.Ordinal) || value.Contains("//", StringComparison.Ordinal) || value.Contains('\\'))
        {
            return false;
        }

        if (value.Any(c => c <= ' ' || c >= 0x7F))
        {
            return false;
        }

        var end = value.IndexOfAny(['?', '#']);
        var path = end < 0 ? value : value[..end];
        return !path.Split('/').Contains("..");
    }

    public static bool IsRedeemRequest(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) && RoutePath.Is(context.Request.Path, RedeemPath);

    public static bool IsCrossSite(HttpRequest request)
    {
        var values = request.Headers["Sec-Fetch-Site"];
        return values.Count > 1 || (values.Count == 1
            && !string.Equals(values[0], "same-origin", StringComparison.Ordinal)
            && !string.Equals(values[0], "none", StringComparison.Ordinal));
    }

    public static bool IsForeignOrigin(HttpContext context)
    {
        var origins = context.Request.Headers.Origin;
        var port = context.Connection.LocalPort;
        return origins.Count > 1 || (origins.Count == 1
            && !string.Equals(origins[0], $"http://127.0.0.1:{port}", StringComparison.Ordinal)
            && !string.Equals(origins[0], $"http://localhost:{port}", StringComparison.Ordinal));
    }

    public static void ApplyAnswerHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
    }

    public static bool IsAcceptableCode(StringValues values) =>
        values.Count == 1
        && values[0] is { Length: > 0 and <= UiBootstrap.MaxCodeLength } code
        && code.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');
}

internal sealed class UiBootstrapMiddleware(RequestDelegate next, UiBootstrap? bootstrap, UiCredential? credential)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (RoutePath.Is(context.Request.Path, UiBootstrapRoutes.MintPath))
        {
            UiBootstrapRoutes.ApplyAnswerHeaders(context.Response);
        }

        if (!UiBootstrapRoutes.IsRedeemRequest(context))
        {
            return next(context);
        }

        if (bootstrap is null || credential is null)
        {
            return ApiResults.WriteFlatAsync(context, StatusCodes.Status404NotFound, "not_found", "Nothing is served at this path.");
        }

        var response = context.Response;
        UiBootstrapRoutes.ApplyAnswerHeaders(response);
        StaticEditor.ApplyBaselineHeaders(context);
        if (UiBootstrapRoutes.IsCrossSite(context.Request) || UiBootstrapRoutes.IsForeignOrigin(context))
        {
            return ApiResults.WriteFlatAsync(context, StatusCodes.Status403Forbidden, "forbidden_origin", "Navigations from another site are refused.");
        }

        var query = context.Request.Query;
        var requestedNext = query.TryGetValue("next", out var requested) ? requested : default;
        var target = requestedNext.Count == 0 ? UiBootstrapRoutes.DefaultNext : requestedNext.Count == 1 ? requestedNext[0] : null;
        if (!UiBootstrapRoutes.IsNextAcceptable(target))
        {
            return ApiResults.WriteFlatAsync(context, StatusCodes.Status400BadRequest, "invalid_request", "The next parameter must be a relative path under /app/.");
        }

        var codes = query["code"];
        if (UiBootstrapRoutes.IsAcceptableCode(codes) && bootstrap.TryConsume(codes[0]!))
        {
            return Redeemed(context, target!);
        }

        if (bootstrap.RetryAfter() is { } wait)
        {
            response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            bootstrap.RecordFailure();
            return ApiResults.WriteFlatAsync(context, 429, "rate_limited", "Too many failed attempts; try again later.");
        }

        bootstrap.RecordFailure();
        return ApiResults.WriteFlatAsync(context, StatusCodes.Status401Unauthorized, "invalid_bootstrap_code", "The bootstrap code is not valid.");
    }

    private Task Redeemed(HttpContext context, string target)
    {
        var response = context.Response;
        response.Headers.SetCookie = $"{UiCredential.CookieName}={credential.Value}; Path=/; HttpOnly; SameSite=Strict";
        response.StatusCode = StatusCodes.Status302Found;
        response.Headers.Location = target;
        return Task.CompletedTask;
    }
}
