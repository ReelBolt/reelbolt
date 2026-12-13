using System.Security.Cryptography;
using System.Text;

namespace ReelBolt.Shared.Workflows.RunTimeline;

/// <summary>
/// Content-key item ids (design "Item ids are derived from a content key"): the writing step, the kind, the anchor
/// ids and an ordinal among equal keys, never the action's position in its batch.
/// </summary>
public static class TimelineItemKeys
{
    /// <summary>Length-prefixed, so no id can fake a separator and collide with another list of ids.</summary>
    private static string IdsPart(IReadOnlyList<string> ids) =>
        ids.Count + ":" + string.Concat(ids.Select(i => i.Length + ":" + i));

    public static string Key(Guid step, TimelineActionKind kind, IReadOnlyList<string> ids, int ordinal, string salt = "")
    {
        string raw = $"{step:N}|{kind}|{IdsPart(ids)}|{ordinal}|{salt.Length}:{salt}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }

    /// <summary>
    /// The salt that keeps ids apart. An Amend turn is salted with the batch's result revision; a Replace batch with the slot it
    /// occupies (turn, loop slot, station step and use), so a pass that writes the slot again re-emits the same ids while a different
    /// turn, slot or station never collides with it.
    /// </summary>
    public static string SaltFor(TimelineBatch batch)
    {
        string slot = $"t{batch.TurnIndex}|l{batch.LoopSlot}|s{batch.StationStep:N}|u{batch.StationUseIndex}";
        return batch.Mode == TimelineBatchMode.Amend ? $"a{batch.ResultRevision}|{slot}" : $"r|{slot}";
    }

    /// <summary>Keys for a batch's actions in order; equal (step, kind, ids) get rising ordinals.</summary>
    public static IReadOnlyList<string> KeysFor(IReadOnlyList<TimelineAction> actions, string salt = "")
    {
        Dictionary<string, int> seen = new();
        List<string> keys = new(actions.Count);
        foreach (TimelineAction a in actions)
        {
            string g = $"{a.AuthorStep:N}|{a.Kind}|{IdsPart(a.Ids)}";
            int n = seen.GetValueOrDefault(g);
            seen[g] = n + 1;
            keys.Add(Key(a.AuthorStep, a.Kind, a.Ids, n, salt));
        }

        return keys;
    }
}
