using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Local;

internal static class ApiResults
{
    public const string NotAvailableLocally = "not_available_locally";

    public static IResult Error(int status, string code, string message, object? extras = null) =>
        Results.Json(Envelope(code, message, extras), statusCode: status);

    public static Task WriteAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(Envelope(code, message));
    }

    public static IResult Flat(int status, string code, string message, string? feature = null) =>
        Results.Json(FlatBody(code, message, feature), statusCode: status);

    public static IResult FlatWith(int status, string code, string message, object? extras) =>
        Results.Json(Merge(new JsonObject { ["code"] = code, ["message"] = message }, extras), statusCode: status);

    public static Task WriteFlatAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(FlatBody(code, message, null));
    }

    private static JsonObject FlatBody(string code, string message, string? feature)
    {
        var body = new JsonObject { ["code"] = code, ["message"] = message };
        if (feature is not null)
        {
            body["feature"] = feature;
        }

        return body;
    }

    private static JsonObject Envelope(string code, string message, object? extras = null)
    {
        return new JsonObject { ["error"] = Merge(new JsonObject { ["code"] = code, ["message"] = message }, extras) };
    }

    private static JsonObject Merge(JsonObject body, object? extras)
    {
        if (extras is not null && JsonSerializer.SerializeToNode(extras, ExtrasOptions) is JsonObject fields)
        {
            foreach (var field in fields)
            {
                body[field.Key] = field.Value?.DeepClone();
            }
        }

        return body;
    }

    private static readonly JsonSerializerOptions ExtrasOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
}
