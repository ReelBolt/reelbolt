using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;
using ReelBolt.Shared.Workflows.VideoEvents;

namespace ReelBolt.Engine.Agentic;

/// <summary>Where a stored event lands on the program: its source frame and time, and the output time.</summary>
public sealed record EventPlacement(long? Frame, double TimeSec, double OutputSec);

/// <summary>The pure item shapes of the analysis reads: shot ranges and detected events.</summary>
public static class TimelineAnalysisShapes
{
    public static JsonArray ShotItems(IReadOnlyList<JsonElement> items, int offset)
    {
        JsonArray shaped = [];
        for (int i = 0; i < items.Count; i++)
        {
            AnalysisRange shot = items[i].Deserialize<AnalysisRange>(MediaAnalysisJson.Options)!;
            shaped.Add(new JsonObject
            {
                ["id"] = $"s{offset + i + 1}",
                ["startSec"] = shot.StartSec,
                ["endSec"] = shot.EndSec
            });
        }

        return shaped;
    }

    public static JsonObject EventItem(AnalysisEvent stored, IReadOnlyList<EventPlacement> placements)
    {
        VideoEventType? type = VideoEventWords.ParseType(stored.Type);
        string label = type is null
            ? stored.Type
            : VideoEventWords.What(
                  type.Value, stored.Frame, stored.EndFrame,
                  stored.Region is null ? null : new VideoEventRegion(stored.Region.X, stored.Region.Y, stored.Region.W, stored.Region.H),
                  stored.Direction, stored.Speed)
              ?? VideoEventWords.TypeWord(type.Value);
        EventPlacement? placement = placements.FirstOrDefault(p =>
            p.Frame == stored.Frame && Math.Abs(p.TimeSec - stored.TimeSec) < 1e-9);
        return new JsonObject
        {
            ["id"] = stored.Id,
            ["type"] = stored.Type,
            ["label"] = TimelineAnswers.Fence(label, 240),
            ["sourceSec"] = stored.TimeSec,
            ["sourceFrame"] = stored.Frame,
            ["outputSec"] = placement is { } placed ? JsonValue.Create(placed.OutputSec) : null,
            ["strength"] = stored.Strength,
            ["confidence"] = stored.Confidence
        };
    }
}
