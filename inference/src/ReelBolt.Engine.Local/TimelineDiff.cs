using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;

namespace ReelBolt.Engine.Local;

/// <summary>The item-level difference between two revisions of a timeline, as the hosted change list answers it.</summary>
public static class TimelineDiff
{
    public static JsonObject Between(TimelineStore timelines, TimelineRecord head, int? sinceRevision)
    {
        var current = head.Revision;
        if (sinceRevision is { } since && (since < 1 || since > current))
        {
            return new JsonObject { ["ok"] = false, ["error"] = "invalid_since_revision", ["headRevision"] = current };
        }

        int from;
        string? fromJson;
        if (sinceRevision is { } named)
        {
            from = named;
            fromJson = from == current ? head.DocumentJson : timelines.SnapshotDocument(head.Id, from);
            if (fromJson is null)
            {
                return new JsonObject { ["ok"] = false, ["error"] = "revision_snapshot_missing", ["revision"] = from };
            }
        }
        else if (timelines.SnapshotBefore(head.Id, current) is { } previous)
        {
            (from, fromJson) = previous;
        }
        else
        {
            return Result(current, current, [], [], []);
        }

        var before = Parse(fromJson);
        var after = Parse(head.DocumentJson);
        if (before is null || after is null)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "revision_unreadable", ["revision"] = from };
        }

        var beforeItems = ItemsOf(before);
        var afterItems = ItemsOf(after);
        var added = new JsonArray();
        var removed = new JsonArray();
        var changed = new JsonArray();
        foreach (var (id, entry) in afterItems)
        {
            if (!beforeItems.TryGetValue(id, out var prior))
            {
                added.Add(Entry(id, entry.Track));
                continue;
            }

            var fields = ChangedFields(prior.Item, entry.Item);
            if (fields.Count > 0)
            {
                var node = Entry(id, entry.Track);
                node["fields"] = new JsonArray([.. fields.Select(field => (JsonNode?)JsonValue.Create(field))]);
                changed.Add(node);
            }
        }

        foreach (var (id, entry) in beforeItems.Where(pair => !afterItems.ContainsKey(pair.Key)))
        {
            removed.Add(Entry(id, entry.Track));
        }

        return Result(from, current, added, removed, changed);
    }

    private static JsonObject Result(int from, int to, JsonArray added, JsonArray removed, JsonArray changed) => new()
    {
        ["fromRevision"] = from,
        ["toRevision"] = to,
        ["added"] = added,
        ["removed"] = removed,
        ["changed"] = changed,
    };

    private static JsonObject Entry(Guid id, string track) => new()
    {
        ["id"] = id.ToString(),
        ["track"] = track.ToLowerInvariant(),
    };

    private static EditTimeline? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<EditTimeline>(json, EditTimelineJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<Guid, (string Track, Item Item)> ItemsOf(EditTimeline document)
    {
        var items = new Dictionary<Guid, (string Track, Item Item)>();
        foreach (var track in document.Tracks.Concat((document.Sequences ?? []).SelectMany(sequence => sequence.Tracks)))
        {
            foreach (var item in track.Items)
            {
                items.TryAdd(item.Id, (track.Kind.ToString(), item));
            }
        }

        return items;
    }

    private static List<string> ChangedFields(Item before, Item after)
    {
        if (JsonSerializer.SerializeToNode(before, EditTimelineJson.Options) is not JsonObject a
            || JsonSerializer.SerializeToNode(after, EditTimelineJson.Options) is not JsonObject b)
        {
            return [];
        }

        return [.. a.Select(pair => pair.Key).Concat(b.Select(pair => pair.Key)).Distinct(StringComparer.Ordinal)
            .Where(key => !JsonNode.DeepEquals(a[key], b[key]))];
    }
}
