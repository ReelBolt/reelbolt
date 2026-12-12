using System.Globalization;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>Maps the actions a host staged onto the proposal actions the compiler turns into ops.</summary>
public static class TimelineActionMapper
{
    /// <summary>Maps what the host staged to proposal actions, ids and words 1:1; a removed or revised action is folded away, an unmapped kind is counted.</summary>
    public static (List<EditProposalAction> Actions, int Unsupported) Map(IReadOnlyList<TimelineBatch> batches)
    {
        List<(string Key, TimelineAction Action)> live = [];
        HashSet<string> removed = new(StringComparer.OrdinalIgnoreCase);
        foreach (TimelineBatch batch in batches)
        {
            IReadOnlyList<string> keys = TimelineItemKeys.KeysFor(batch.Actions);
            for (int i = 0; i < batch.Actions.Count; i++)
            {
                TimelineAction a = batch.Actions[i];
                if (a.Kind == TimelineActionKind.RemoveItem && a.Ids.Count > 0) removed.Add(a.Ids[0]);
                else if (a.Kind != TimelineActionKind.ReviseItem) live.Add((keys[i], a));
            }
        }

        List<EditProposalAction> actions = [];
        int unsupported = 0;
        foreach ((string key, TimelineAction a) in live.Where(l => !removed.Contains(l.Key)))
        {
            EditProposalAction? mapped = MapOne(a);
            if (mapped is null) unsupported++;
            else actions.Add(mapped);
        }

        return (actions, unsupported);
    }

    /// <summary>KeepSpans takes the offered spoken-line aliases (l1..) and keeps only those lines of each clip: the editor's own keep-lines cut. An id that is not an offered line is rejected with its reason.</summary>
    public static (List<EditProposalAction> Actions, List<string> Rejected) KeepLines(IReadOnlyList<TimelineBatch> batches, EditProposalView view)
    {
        List<EditProposalAction> actions = [];
        List<string> rejected = [];
        foreach (TimelineAction keep in batches.SelectMany(b => b.Actions).Where(a => a.Kind == TimelineActionKind.KeepSpans))
        {
            List<string> offered = [];
            foreach (string id in keep.Ids)
            {
                if (view.LineRefs.ContainsKey(id)) offered.Add(id);
                else rejected.Add($"KeepSpans: '{id}' is not an offered line");
            }

            foreach (IGrouping<string, string> byClip in offered.GroupBy(id => view.LineRefs[id].ClipAlias))
                actions.Add(new EditProposalAction { Kind = "keepLines", ItemId = byClip.Key, Text = string.Join(' ', byClip), Reason = keep.Reason });
        }

        return (actions, rejected);
    }

    private static string Cap(string w) => w.Length == 0 ? w : char.ToUpper(w[0], CultureInfo.InvariantCulture) + w[1..];

    private static string W(TimelineAction a, string name) => a.Words.TryGetValue(name, out string? v) ? v : string.Empty;

    private static EditProposalAction? MapOne(TimelineAction a)
    {
        string Id(int i) => i < a.Ids.Count ? a.Ids[i] : string.Empty;
        switch (a.Kind)
        {
            case TimelineActionKind.RemoveSpan:
                return new() { Kind = "remove", ItemId = Id(0), Reason = a.Reason };
            case TimelineActionKind.AddTitle:
                return new()
                {
                    Kind = "addTitle",
                    ItemId = Id(0),
                    Text = a.Text,
                    Reason = a.Reason,
                    Word = W(a, "kind") switch { "lowerthird" => "lowerThird", "callout" => "card", "tag" => "boxed", _ => "plain" }
                };
            case TimelineActionKind.PlaceSound:
                return new() { Kind = "addSfx", Text = Id(0), ItemId = Id(1), Word = Cap(W(a, "volume") is { Length: > 0 } v ? v : "normal"), Reason = a.Reason };
            case TimelineActionKind.SetLook:
                string look = W(a, "look");
                if (look is "" or "none") return null;
                List<string> text = [];
                foreach (string name in new[] { "strength", "shadowtone", "highlighttone" })
                    if (W(a, name) is { Length: > 0 } w && w != "neutral") text.Add(Cap(w));
                return new() { Kind = "setLook", ItemId = Id(0), Word = Cap(look), Text = string.Join(' ', text), Reason = a.Reason };
            case TimelineActionKind.AddNote:
                return new() { Kind = "note", ItemId = Id(0), Text = a.Text, Word = "info", Reason = a.Reason };
            default:
                return null;
        }
    }
}
