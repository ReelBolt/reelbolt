using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>
/// The stored shape of an MCP staged change set: the keys written into <c>EditTimelineChangeSet.OutcomeJson</c>, and the
/// parsers every caller (the hosted store and the future local store) uses to read them back without duplicating the format.
/// </summary>
public static class TimelineStagedSet
{
    public const string StagedKey = "mcpActions";
    public const string WritesKey = "mcpWrites";
    public const string SeqKey = "mcpSeq";
    public const string NextSeqKey = "mcpNextSeq";
    public const string OpsAfterSeqKey = "mcpOpsAfterSeq";
    public const string OpsKey = "mcpOps";
    public const string RevisionKey = "mcpRevision";

    public static readonly JsonSerializerOptions StagedJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static List<DateTime> WriteTimes(string? outcomeJson)
    {
        if (string.IsNullOrEmpty(outcomeJson))
            return [];
        try
        {
            return JsonNode.Parse(outcomeJson)?[WritesKey]?.Deserialize<List<DateTime>>(StagedJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static List<string?[]?>? StagedBoundOf(string? outcomeJson) => TimelineActionBindings.ReadBound(outcomeJson);

    /// <summary>
    /// The highest action sequence staged before the set's op batch, so the one program applies actions and ops in the order they
    /// were staged. A set with no marker predates the order record: its actions come before its ops, as before.
    /// </summary>
    public static int OpsAfterSeqOf(string? outcomeJson)
    {
        try
        {
            if (!string.IsNullOrEmpty(outcomeJson) && JsonNode.Parse(outcomeJson)?[OpsAfterSeqKey] is JsonNode n)
                return n.GetValue<int>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return int.MaxValue;
    }

    /// <summary>
    /// The sequence number of each stored action (they only ever rise, and a dropped action's number is not reused), so "the actions
    /// the person saw" stays exact when an action is dropped. A set from before this was kept numbers its actions 1..n.
    /// </summary>
    public static List<int> StagedSeqOf(string? outcomeJson, int count)
    {
        try
        {
            if (!string.IsNullOrEmpty(outcomeJson) && JsonNode.Parse(outcomeJson)?[SeqKey] is JsonArray arr && arr.Count == count)
                return [.. arr.Select(n => n!.GetValue<int>())];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return [.. Enumerable.Range(1, count)];
    }

    public static int NextSeqOf(string? outcomeJson, List<int> seqs)
    {
        try
        {
            if (!string.IsNullOrEmpty(outcomeJson) && JsonNode.Parse(outcomeJson)?[NextSeqKey] is JsonNode n)
                return Math.Max(n.GetValue<int>(), seqs.Count == 0 ? 1 : seqs.Max() + 1);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return seqs.Count == 0 ? 1 : seqs.Max() + 1;
    }

    public static List<TimelineAction> StagedActionsOf(string? outcomeJson) =>
        ReadActions(outcomeJson) ?? [];

    public static List<TimelineAction>? ReadActions(string? outcomeJson)
    {
        if (string.IsNullOrEmpty(outcomeJson))
            return null;
        try
        {
            return JsonNode.Parse(outcomeJson)?[StagedKey]?.Deserialize<List<TimelineAction>>(StagedJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static List<List<JsonObject>> StagedOpsOf(string? outcomeJson)
    {
        List<List<JsonObject>> batches = [];
        if (string.IsNullOrEmpty(outcomeJson)) return batches;
        try
        {
            if (JsonNode.Parse(outcomeJson) is not JsonObject outcome || outcome[OpsKey] is not JsonArray arrays) return batches;
            foreach (JsonNode? node in arrays)
            {
                if (node is not JsonArray batch) continue;
                batches.Add([.. batch.Select(op => op!.AsObject())]);
            }
        }
        catch (JsonException)
        {
        }

        return batches;
    }

    public static int RevisionOf(string? outcomeJson, IReadOnlyList<TimelineAction> actions, IReadOnlyList<IReadOnlyList<JsonObject>> ops)
    {
        try
        {
            if (!string.IsNullOrEmpty(outcomeJson) && JsonNode.Parse(outcomeJson)?[RevisionKey] is JsonNode n)
                return n.GetValue<int>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return actions.Count + ops.Sum(batch => batch.Count);
    }
}
