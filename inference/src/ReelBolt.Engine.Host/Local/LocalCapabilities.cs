using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using ReelBolt.Engine.Local;

namespace ReelBolt.Engine.Host.Local;

internal static class LocalCapabilities
{
    public const string UnavailableReason = "Needs ReelBolt cloud or your own keys";
    public const string FeatureRefusal = "This needs ReelBolt cloud or your own keys.";
    public const string UnservedRefusal = "This route is not available on the local engine.";

    public static readonly IReadOnlyList<string> FeatureIds =
        ["ai-helpers", "billing", "avatars", "object-effects", "objects", "anchors", "hub-links"];

    public const string TranscriptionFeature = "transcription";

    private static readonly (string Feature, Regex Route)[] FeatureRoutes =
    [
        ("billing", Route("^/api/v1/billing(/|$)")),
        ("avatars", Route("^/api/v1/projects/[^/]+/avatars(/|$)")),
        ("object-effects", Route("^/api/v1/projects/[^/]+/object-effects(/|$)")),
        ("objects", Route("^/api/v1/projects/[^/]+/media/[^/]+/objects(/|$)")),
        ("anchors", Route("^/api/v1/projects/[^/]+/edit-timelines/[^/]+/anchors(/|$)")),
        ("ai-helpers", Route("^/api/v1/assistant(/|$)")),
        ("ai-helpers", Route("^/api/v1/projects/[^/]+/(assistant|proposals)(/|$)")),
        ("ai-helpers", Route("^/api/v1/projects/[^/]+/edit-timelines/[^/]+/(assistant|proposals|suggestions)(/|$)")),
    ];

    public static JsonObject Describe(TranscriptionAccess transcription)
    {
        var features = new JsonObject();
        foreach (var id in FeatureIds)
        {
            features[id] = new JsonObject { ["available"] = false, ["reason"] = UnavailableReason };
        }

        features[TranscriptionFeature] = transcription.Configured
            ? new JsonObject { ["available"] = true }
            : new JsonObject { ["available"] = false, ["reason"] = transcription.UnavailableReason };
        return new JsonObject { ["engine"] = "reelbolt-engine/" + EngineVersion.Current, ["features"] = features };
    }

    public static string? FeatureOf(string path) =>
        FeatureRoutes.FirstOrDefault(entry => entry.Route.IsMatch(path)).Feature;

    public static void Map(WebApplication app, TranscriptionAccess transcription)
    {
        app.MapGet("/api/v1/local/capabilities", () => Results.Json(Describe(transcription)));
        app.Map("/api/v1/{**rest}", (HttpContext context) =>
        {
            var feature = FeatureOf(context.Request.Path.Value ?? string.Empty);
            return ApiResults.Flat(
                StatusCodes.Status404NotFound,
                ApiResults.NotAvailableLocally,
                feature is null ? UnservedRefusal : FeatureRefusal,
                feature);
        });
    }

    private static Regex Route(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
}
