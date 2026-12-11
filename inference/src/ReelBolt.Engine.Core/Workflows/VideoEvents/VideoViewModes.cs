using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Workflows.VideoEvents;

/// <summary>
/// Reads <see cref="VideoViewMode"/> from a stored <c>VideoAnalyze</c> config JSON through the SAME deserializer the step itself
/// uses (Web defaults, string enums), so the grant of the read tools and the view the step writes can never disagree about
/// the mode. False for anything unreadable, so every existing config stays a Full view.
/// </summary>
public static class VideoViewModes
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>True when <paramref name="configJson"/> names the Receipt view mode.</summary>
    public static bool IsReceipt(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return false;
        try
        {
            return JsonSerializer.Deserialize<VideoAnalyzeStepConfig>(configJson, ConfigJsonOptions)?.ViewMode == VideoViewMode.Receipt;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
