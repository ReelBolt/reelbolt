using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>Stable bindings of the aliases a staged action names, so a staged set can be rebound onto a changed document.</summary>
public static class TimelineActionBindings
{
    public const string BoundKey = "mcpBound";

    /// <summary>The stable binding of each id an action names (null for an id that is not an alias of the document view): item, file, line and moment aliases are positional, so what they point at is stored beside them.</summary>
    public static string?[] BindingsFor(TimelineAction a, EditProposalView view) =>
        [.. a.Ids.Select(id =>
        {
            if (view.ItemAliases.TryGetValue(id, out Guid item)) return $"i:{item}";
            if (view.FileAliases.TryGetValue(id, out Guid file)) return $"f:{file}";
            if (view.LineRefs.TryGetValue(id, out ProposalLineRef? line) && view.ItemAliases.TryGetValue(line.ClipAlias, out Guid clip))
                return string.Create(CultureInfo.InvariantCulture, $"l:{clip}:{line.StartSec:R}:{line.EndSec:R}");
            if (view.MomentRefs.TryGetValue(id, out ViewMoment? moment)) return $"e:{moment.ItemId}:{moment.Frame}";
            return null;
        })];

    /// <summary>
    /// Brings stored actions onto the current document: every id with a stored binding is looked up by what it pointed at (not by its
    /// number, which moves when the document changes). An action whose item, file, line or moment is gone is dropped and reported.
    /// </summary>
    public static (List<TimelineAction> Actions, List<string> Dropped, List<int> Kept) Rebind(
        IReadOnlyList<TimelineAction> actions, IReadOnlyList<string?[]?>? bound, EditProposalView view)
    {
        List<TimelineAction> kept = [];
        List<int> keptIndex = [];
        List<string> dropped = [];
        for (int i = 0; i < actions.Count; i++)
        {
            TimelineAction a = actions[i];
            string?[]? bindings = bound is not null && i < bound.Count ? bound[i] : null;
            if (bindings is null || bindings.Length != a.Ids.Count)
            {
                kept.Add(a);
                keptIndex.Add(i);
                continue;
            }

            List<string> ids = [];
            string? gone = null;
            for (int k = 0; k < a.Ids.Count; k++)
            {
                if (bindings[k] is not { } binding)
                {
                    ids.Add(a.Ids[k]);
                    continue;
                }

                string? alias = AliasOf(binding, view);
                if (alias is null)
                {
                    gone = a.Ids[k];
                    break;
                }

                ids.Add(alias);
            }

            if (gone is not null)
                dropped.Add($"{a.Kind}: '{gone}' is no longer in the timeline, so this change was dropped");
            else
            {
                kept.Add(a with { Ids = ids });
                keptIndex.Add(i);
            }
        }

        return (kept, dropped, keptIndex);
    }

    public static List<string?[]?>? ReadBound(string? outcomeJson)
    {
        if (string.IsNullOrEmpty(outcomeJson))
            return null;
        try
        {
            return JsonNode.Parse(outcomeJson)?[BoundKey]?.AsArray().Select(n => n is JsonArray arr ? arr.Select(x => x?.GetValue<string>()).ToArray() : null).ToList();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? AliasOf(string binding, EditProposalView view)
    {
        string[] part = binding.Split(':');
        switch (part[0])
        {
            case "i":
                return view.ItemAliases.Where(p => p.Value.ToString() == part[1]).Select(p => p.Key).FirstOrDefault();
            case "f":
                return view.FileAliases.Where(p => p.Value.ToString() == part[1]).Select(p => p.Key).FirstOrDefault();
            case "l" when part.Length == 4:
                string? clipAlias = view.ItemAliases.Where(p => p.Value.ToString() == part[1]).Select(p => p.Key).FirstOrDefault();
                return clipAlias is null ? null : view.LineRefs.Values.Where(l => l.ClipAlias == clipAlias
                    && l.StartSec.ToString("R", CultureInfo.InvariantCulture) == part[2]
                    && l.EndSec.ToString("R", CultureInfo.InvariantCulture) == part[3]).Select(l => l.Alias).FirstOrDefault();
            case "e" when part.Length == 3:
                return view.MomentRefs.Values.Where(m => m.ItemId.ToString() == part[1] && m.Frame.ToString(CultureInfo.InvariantCulture) == part[2])
                    .Select(m => m.Alias).FirstOrDefault();
            default:
                return null;
        }
    }
}
