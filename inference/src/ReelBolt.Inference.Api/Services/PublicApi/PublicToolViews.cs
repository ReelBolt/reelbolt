using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Inference.Api.Controllers.PublicApi.Dto;

namespace ReelBolt.Inference.Api.Services.PublicApi;

/// <summary>Shapes a successful tool answer into the typed public view; fields the view does not name are not published.</summary>
public static class PublicToolViews
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString
    };

    public static T? As<T>(JsonObject answer) where T : class
    {
        JsonObject copy = (JsonObject)answer.DeepClone();
        copy.Remove("ok");
        return copy.Deserialize<T>(Options);
    }

    public static PublicTimelineEditView Edit(JsonObject answer)
    {
        JsonNode? applied = answer["applied"];
        bool? appliedFlag = applied is JsonValue v && v.TryGetValue(out bool b) ? b : null;
        int? appliedCount = applied is JsonValue n && n.TryGetValue(out int c) ? c : applied is JsonArray a ? a.Count : null;
        IReadOnlyList<string>? appliedIds = applied is JsonArray ids
            ? [.. ids.Select(i => i?.ToString() ?? string.Empty)]
            : null;
        JsonObject copy = (JsonObject)answer.DeepClone();
        copy.Remove("ok");
        copy.Remove("applied");
        PublicTimelineEditView view = copy.Deserialize<PublicTimelineEditView>(Options) ?? new(null, null, null, null, null, null, null, null, null, null, null);
        return view with { Applied = appliedFlag ?? (appliedCount is > 0), AppliedCount = appliedCount, AppliedIds = appliedIds };
    }
}
