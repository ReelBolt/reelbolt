using System.Globalization;
using System.Text;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Execution.Caching;

/// <summary>
/// What each lane holds at the head of a run timeline, as canonical text for <see cref="TimelineLaneDigest"/>. The
/// document itself does not say which agent wrote which item, but the action log does: a lane's content is the ordered
/// actions of the live batches that wrote it (id, kind, words, text), up to the head revision. The <c>cut</c> lane
/// additionally holds the seed document, the film every other lane is placed on.
/// </summary>
public static class TimelineLaneProjection
{
    public static IReadOnlyDictionary<TimelineLane, string> Project(
        IReadOnlyList<TimelineBatch> liveBatches, long headRevision, string? seedDocumentJson)
    {
        Dictionary<TimelineLane, StringBuilder> lanes = [];
        foreach (TimelineBatch batch in liveBatches.Where(b => b.ResultRevision <= headRevision).OrderBy(b => b.Sequence))
        {
            foreach (TimelineAction action in batch.Actions)
            {
                if (!lanes.TryGetValue(action.Lane, out StringBuilder? sb))
                    lanes[action.Lane] = sb = new StringBuilder();
                Field(sb, action.Kind.ToString());
                Field(sb, action.Ids.Count.ToString(CultureInfo.InvariantCulture));
                foreach (string id in action.Ids)
                    Field(sb, id);
                Field(sb, action.Words.Count.ToString(CultureInfo.InvariantCulture));
                foreach (KeyValuePair<string, string> word in action.Words.OrderBy(w => w.Key, StringComparer.Ordinal))
                {
                    Field(sb, word.Key);
                    Field(sb, word.Value);
                }

                Field(sb, action.Text);
                sb.Append('\n');
            }
        }

        Dictionary<TimelineLane, string> result = lanes.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        if (seedDocumentJson is not null)
        {
            StringBuilder cut = new();
            Field(cut, "seed");
            Field(cut, seedDocumentJson);
            result[TimelineLane.Cut] = cut + result.GetValueOrDefault(TimelineLane.Cut, string.Empty);
        }

        return result;
    }

    /// <summary>Every field is length-prefixed, so no value can run into the next one.</summary>
    private static void Field(StringBuilder sb, string value) =>
        sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('|');
}
