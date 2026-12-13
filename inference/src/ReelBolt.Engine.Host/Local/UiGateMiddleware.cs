using Microsoft.Net.Http.Headers;

namespace ReelBolt.Engine.Host.Local;

internal sealed class UiGateMiddleware(RequestDelegate next, UiCredential credential, StaticEditor editor)
{
    public const string AuthenticatedItem = "reelbolt.ui.authenticated";

    public Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        var isApi = path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase);
        var isApp = path.StartsWithSegments("/app", StringComparison.OrdinalIgnoreCase);
        if (!isApi && !isApp)
        {
            return path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                ? next(context)
                : ApiResults.WriteFlatAsync(context, StatusCodes.Status404NotFound, "not_found", "Nothing is served at this path.");
        }

        context.Response.Headers.CacheControl = "no-store";
        if (isApp)
        {
            StaticEditor.ApplyBaselineHeaders(context);
        }

        if (!credential.Matches(context.Request.Cookies[UiCredential.CookieName]))
        {
            return ApiResults.WriteFlatAsync(context, StatusCodes.Status401Unauthorized, "unauthorized", "A valid engine token is required.");
        }

        if (IsWrite(context.Request.Method) && !IsSameOriginJson(context))
        {
            return ApiResults.WriteFlatAsync(context, StatusCodes.Status403Forbidden, "forbidden_origin", "Writes must come from the engine's own origin as application/json.");
        }

        if (isApi)
        {
            context.Items[AuthenticatedItem] = true;
            return next(context);
        }

        return editor.ServeAsync(context);
    }

    private static bool IsWrite(string method) =>
        !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method);

    private static bool IsSameOriginJson(HttpContext context)
    {
        var headers = context.Request.Headers;
        var port = context.Connection.LocalPort;
        var sameOrigin = headers.Origin.Count > 0
            ? headers.Origin.Count == 1
                && (string.Equals(headers.Origin[0], $"http://127.0.0.1:{port}", StringComparison.Ordinal)
                    || string.Equals(headers.Origin[0], $"http://localhost:{port}", StringComparison.Ordinal))
            : headers["Sec-Fetch-Site"].Count == 1 && string.Equals(headers["Sec-Fetch-Site"][0], "same-origin", StringComparison.Ordinal);
        return sameOrigin
            && MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type)
            && string.Equals(type.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);
    }
}
