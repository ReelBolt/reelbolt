using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.IntegrationEvents;

namespace ReelBolt.Shared.Analysis;

/// <summary>
/// The one place a stored screening row is parsed. A row that is valid JSON of the wrong shape (an empty object, a missing or null
/// list, a null entry in a list) is refused here with a <see cref="JsonException"/> carrying the named code, so no reader or join
/// ever meets a null member.
/// </summary>
public static class StoredRowShape
{
    public static string Code(string kind) => $"{kind}_result_unreadable";

    public static JsonElement Root(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("The stored result is not an object.");
        return document.RootElement.Clone();
    }

    public static JsonNode Node(string json) =>
        JsonNode.Parse(json) is JsonObject root ? root : throw new JsonException("The stored result is not an object.");

    public static T Parse<T>(string kind, string json, JsonSerializerOptions options, Func<T, bool> valid)
        where T : class
    {
        T? result = JsonSerializer.Deserialize<T>(json, options);
        return result is not null && valid(result) ? result : throw new JsonException(Code(kind));
    }

    public static T? TryParse<T>(string json, JsonSerializerOptions options) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool Complete<T>(IReadOnlyList<T>? list) where T : class => list is not null && list.All(item => item is not null);

    public static TransitionsResult Transitions(string json) =>
        Parse<TransitionsResult>(MediaAnalysisKinds.Transitions, json, TransitionsFormat.Json, r =>
            Complete(r.Boundaries) && Complete(r.Shots));

    public static CutPointResult Cutpoints(string json) =>
        Parse<CutPointResult>(MediaAnalysisKinds.Cutpoints, json, CutPointFormat.Json, r =>
            r.Version == CutPointFormat.Version
            && Complete(r.Candidates) && Complete(r.NoCut)
            && r.Candidates.All(c => c.Id is not null && c.Grade is not null && c.Reasons is not null && double.IsFinite(c.TimeSec) && double.IsFinite(c.Score))
            && r.NoCut.All(n => n.Reason is not null && double.IsFinite(n.StartSec) && double.IsFinite(n.EndSec)));

    public static AudioTimelineResult Audio(string json) =>
        Parse<AudioTimelineResult>(MediaAnalysisKinds.Audio, json, AudioTimelineReaderView.Options, r =>
            r.Tempo is not null && r.BinDbfs is not null && Complete(r.Spans) && Complete(r.Events) && Complete(r.Seconds));

    public static AnalysisTextResult Text(string json) =>
        Parse<AnalysisTextResult>(MediaAnalysisKinds.Text, json, MediaAnalysisJson.Options, r => Complete(r.Items));
}
