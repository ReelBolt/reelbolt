using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Editing.Silence;

namespace ReelBolt.Engine.Agentic;

/// <summary>The pure parts of ApplySilenceTrim: scope aliases, the report and refusal answers, and the closed-catalogue ops of a trim.</summary>
public static class TimelineSilenceTrimShapes
{
    public const int UnprocessableStatus = 422;

    public static string ScopeRef(string reference, EditProposalView view)
    {
        string token = reference.Trim();
        return view.FileAliases.TryGetValue(token, out Guid file) ? $"file:{file:D}" : token;
    }

    public static string RefusalAnswer(string error, string code, int limit, int count, string message) => new JsonObject
    {
        ["ok"] = false,
        ["error"] = error,
        ["status"] = UnprocessableStatus,
        ["code"] = code,
        ["limit"] = limit,
        ["count"] = count,
        ["message"] = message
    }.ToJsonString();

    public static JsonObject ReportJson(SilenceTrimReport report) => new()
    {
        ["source"] = report.Source.ToString(),
        ["gapsConsidered"] = report.GapsConsidered,
        ["gapsTouched"] = report.GapsTouched,
        ["secondsRemoved"] = report.SecondsRemoved,
        ["secondsMuted"] = report.SecondsMuted,
        ["leftAlone"] = new JsonArray([.. report.LeftAlone.Select(gap => (JsonNode)new JsonObject
        {
            ["startSec"] = gap.StartSec,
            ["endSec"] = gap.EndSec,
            ["reason"] = gap.Reason.ToString()
        })])
    };

    /// <summary>
    /// The trim as the closed op catalogue expresses it: a changed track is removed and re-added whole at its own
    /// index, so any ripple or mute the service planned is written without a new op. Its inverse is the applier's own
    /// (remove the new track, add the old one back), so the stored undo restores the document exactly.
    /// </summary>
    public static List<JsonObject> TrimOps(EditTimeline before, EditTimeline after)
    {
        List<JsonObject> ops = [];
        int count = Math.Min(before.Tracks.Count, after.Tracks.Count);
        for (int index = 0; index < count; index++)
        {
            Track current = before.Tracks[index];
            Track updated = after.Tracks[index];
            if (JsonSerializer.Serialize(current, EditTimelineJson.Options) == JsonSerializer.Serialize(updated, EditTimelineJson.Options))
                continue;

            ops.Add(new JsonObject { ["type"] = "removeTrack", ["trackId"] = current.Id.ToString("D") });
            ops.Add(new JsonObject
            {
                ["type"] = "addTrack",
                ["index"] = index,
                ["track"] = JsonSerializer.SerializeToNode(updated, EditTimelineJson.Options)
            });
        }

        return ops;
    }
}
