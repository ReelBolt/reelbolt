using System.Text.Json;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Workflows.RunTimeline.Tools;

namespace ReelBolt.WorkflowEngine.Execution.RunTimeline;

/// <summary>
/// Moderates the text a timeline tool writes through the project's content-moderation gate. It fails closed: a block,
/// a review that cannot be decided and an unavailable gate all refuse the text (the tool answers <c>text_refused</c>).
/// </summary>
public sealed class GateTimelineTextModerator(IContentModerationGate gate, ModerationAttribution attribution) : ITimelineTextModerator
{
    public async Task<TimelineTextVerdict> CheckAsync(string text, CancellationToken ct)
    {
        ModerationDecision decision = await gate.ModerateAsync(new ModerationInput(text, [], ModerationContentKind.Text), attribution, ct);
        // Review is a refusal too: nothing a timeline tool writes waits for a human to decide.
        return decision.Available && decision.Action is ModerationAction.Allow
            ? TimelineTextVerdict.Allow
            : TimelineTextVerdict.Refuse;
    }
}

/// <summary>The ids a step's timeline tools may name: only the run's own, never what an agent wrote.</summary>
public static class TimelineOfferedIds
{
    /// <summary>
    /// The ids the engine itself offered: the structured <c>Offered*Ids</c> lists of the analysis artifacts (the output of
    /// <c>VideoAnalyze</c> steps, never an agent step's free output, which is model-written), the item ids of the head
    /// document, and the ids an earlier live batch's action named (each was checked when it was written). An id in none
    /// of them is unknown to the tools.
    /// </summary>
    public static IReadOnlySet<string> Collect(string? headDocumentJson, IEnumerable<string?> analysisArtifactJson, IEnumerable<TimelineBatch> liveBatches)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(headDocumentJson))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(headDocumentJson);
                Walk(doc.RootElement, ids, 0);
            }
            catch (JsonException)
            {
                // Not JSON: it offers nothing.
            }
        }

        foreach (string? json in analysisArtifactJson)
        {
            if (string.IsNullOrWhiteSpace(json))
                continue;
            try
            {
                VideoAnalysisArtifact? artifact = ReelBolt.Shared.Workflows.VideoEvents.VideoEventReader.Parse(json);
                if (artifact is null)
                    continue;
                foreach (IReadOnlyList<string>? list in new[]
                {
                    artifact.OfferedPlacementIds, artifact.OfferedMusicIds, artifact.OfferedInsertRegionIds, artifact.OfferedSfxIds,
                    artifact.OfferedEventIds, artifact.OfferedMediaIds, artifact.OfferedOverlayWindowIds
                })
                {
                    if (list is not null)
                        ids.UnionWith(list.Where(i => !string.IsNullOrWhiteSpace(i) && i.Length <= 64));
                }
            }
            catch (JsonException)
            {
                // Not an artifact: it offers nothing.
            }
        }

        foreach (TimelineBatch batch in liveBatches)
        {
            foreach (TimelineAction action in batch.Actions)
                ids.UnionWith(action.Ids);
        }

        return ids;
    }

    private static void Walk(JsonElement element, HashSet<string> ids, int depth)
    {
        if (depth > 64 || ids.Count > 100_000)
            return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    if (property.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString() is { } id && TimelineAgentTools.IsStrictId(id))
                        ids.Add(id);
                    Walk(property.Value, ids, depth + 1);
                }

                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    Walk(item, ids, depth + 1);
                break;
        }
    }
}
