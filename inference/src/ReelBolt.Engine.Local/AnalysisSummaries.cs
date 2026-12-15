using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Engine.Local;

/// <summary>The short counts the editor shows beside a ready kind, worked out from the stored result in the hosted summary shape.</summary>
public static class AnalysisSummaries
{
    private const string StillClass = "still";
    private static readonly JsonSerializerOptions Json = MediaAnalysisJson.Options;

    /// <summary>The summary of one stored result; null when the kind has no summary. Throws <see cref="JsonException"/> when the stored result cannot be read.</summary>
    public static JsonObject? Of(string kind, string json) => kind switch
    {
        FootageKinds.Silence => Silence(Read<AnalysisSilenceResult>(json)),
        FootageKinds.Shots => new JsonObject { ["shotCount"] = Read<AnalysisShotsResult>(json).Shots.Count },
        FootageKinds.Motion => Motion(Read<AnalysisMotionResult>(json)),
        FootageKinds.Events => Events(Read<AnalysisEventsResult>(json)),
        FootageKinds.Beats => Beats(Read<AnalysisBeatsResult>(json)),
        FootageKinds.Transcript => Transcript(Read<AnalysisTranscriptResult>(json)),
        _ => null,
    };

    private static T Read<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Json) ?? throw new JsonException("The stored result is empty.");

    private static JsonObject Silence(AnalysisSilenceResult result) => new()
    {
        ["rangeCount"] = result.Ranges.Count,
        ["totalSeconds"] = Math.Round(result.Ranges.Sum(r => r.EndSec - r.StartSec), 3),
    };

    private static JsonObject Motion(AnalysisMotionResult result) => new()
    {
        ["windowCount"] = result.Windows.Count,
        ["stillSeconds"] = Math.Round(result.Windows.Where(w => w.MotionClass == StillClass).Sum(w => w.EndSec - w.StartSec), 3),
    };

    private static JsonObject Events(AnalysisEventsResult result)
    {
        var byType = new JsonObject();
        foreach (var group in result.Events.GroupBy(e => e.Type))
        {
            byType[group.Key] = group.Count();
        }

        var summary = new JsonObject
        {
            ["eventCount"] = result.Events.Count,
            ["byType"] = byType,
            ["suppressed"] = result.Suppressed,
        };
        if (result.Version is not null)
        {
            summary["version"] = result.Version;
        }

        if (result.Degraded)
        {
            summary["degraded"] = true;
        }

        return summary;
    }

    private static JsonObject Transcript(AnalysisTranscriptResult result)
    {
        var estimated = result.Words.Count(w => w.Estimated);
        return new JsonObject
        {
            ["wordCount"] = result.Words.Count,
            ["estimatedWordCount"] = estimated,
            ["measuredWordCount"] = result.Words.Count - estimated,
            ["gapCount"] = result.Gaps?.Count,
            ["language"] = result.Language,
        };
    }

    private static JsonObject Beats(AnalysisBeatsResult result) => new()
    {
        ["bpm"] = result.Bpm,
        ["confidence"] = result.Confidence,
        ["beatCount"] = result.BeatTimesSec.Count,
        ["tempoWord"] = result.TempoWord,
    };
}
