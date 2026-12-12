using static ReelBolt.Engine.Agentic.TimelineAnswers;
using static ReelBolt.Engine.Agentic.TimelineJson;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using ReelBolt.Inference.Api.Controllers.Dto;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.Editing;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Inference.Api.Services.Assistant;

/// <summary>
/// The anchor half of the MCP timeline host: a write may name a namespaced catalogue anchor id in addition to the
/// document's own engine ids. The catalogue resolves the frame against this project, the item stores the canonical
/// namespaced id, and every read answers <c>unplacedAnchors</c> for attached items whose anchor no enabled clip plays.
/// </summary>
public sealed partial class McpTimelineToolFactory
{
    /// <summary>The reserved action word that carries the namespaced anchor id a write named, so apply can stamp it.</summary>
    internal const string AnchorWord = "catalogueanchor";

    /// <summary>The reserved action word that carries the anchor kind, so a stamped intent stays in the intent catalogue.</summary>
    internal const string AnchorKindWord = "catalogueanchorkind";

    private static readonly HashSet<string> AnchorTools = new(StringComparer.Ordinal)
    {
        "PlaceMusic", "PlaceSound", "AddTitle", "AddGraphicAsset", "SetLook", "AddMove", "AddRamp", "AddFlash", "ReviseItem", "AddNote"
    };

    private static string? AnchorArgument(string tool) => tool switch
    {
        "AddRamp" => "span",
        _ => "anchor"
    };

    /// <summary>The anchor-kind word an item of this tool carries, so the stamped intent stays in the closed catalogue.</summary>
    private static string IntentKindFor(TimelineActionKind kind) => kind switch
    {
        TimelineActionKind.PlaceMusic => "duck",
        TimelineActionKind.PlaceSound => "sfx",
        TimelineActionKind.AddTitle or TimelineActionKind.AddGraphicAsset => "title",
        TimelineActionKind.AddFlash => "flash",
        TimelineActionKind.AddNote => "note",
        _ => "note"
    };

    /// <summary>
    /// Rewrites a namespaced anchor argument into a synthetic moment alias, so the unchanged engine tool places the item
    /// on the catalogue's resolved frame. A namespaced id that is stale, unknown or another project's is a typed refusal
    /// before anything is staged.
    /// </summary>
    internal async Task<(EditProposalView View, AIFunctionArguments Arguments, Dictionary<string, string> AliasToAnchor, string? Refusal)>
        ResolveAnchorArgumentsAsync(
            string tool, AIFunctionArguments arguments, Guid projectId, EditTimeline document, EditProposalView view, double fps, CancellationToken ct)
    {
        Dictionary<string, string> aliasToAnchor = new(StringComparer.Ordinal);
        if (!AnchorTools.Contains(tool) || AnchorArgument(tool) is not { } argumentName
            || !arguments.TryGetValue(argumentName, out object? raw))
            return (view, arguments, aliasToAnchor, null);

        string? text = TextOf(raw);
        if (string.IsNullOrWhiteSpace(text) || !text.Contains(':'))
            return (view, arguments, aliasToAnchor, null);

        List<string> tokens = [.. text.Split([',', ' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)];
        if (!tokens.Any(token => TimelineAnchorAttachment.IsNamespacedId(token)))
            return (view, arguments, aliasToAnchor, null);

        List<ViewMoment> moments = [.. view.MomentRefs.Values];
        int next = 1;
        List<string> rewritten = [];
        foreach (string token in tokens)
        {
            if (!TimelineAnchorAttachment.IsNamespacedId(token))
            {
                rewritten.Add(token);
                continue;
            }

            TimelineAnchorAttachment.Resolution resolution =
                await TimelineAnchorAttachment.ResolveAsync(db, projectId, document, token, ct);
            if (!resolution.IsPlaced)
                return (view, arguments, aliasToAnchor, AnchorRefusal(token, resolution));

            TimelineAnchor? anchor = await TimelineAnchorAttachment.FindAsync(db, projectId, document, token, ct);
            if (anchor?.Output is null)
                return (view, arguments, aliasToAnchor, AnchorRefusal(token, resolution));

            long frame = TimelineAnchorAttachment.FrameOf(document, anchor.Output);
            if (PlayingItem(document, frame) is not { } playing)
                return (view, arguments, aliasToAnchor, AnchorNotPlayed(token, anchor, frame));

            string clipAlias = view.ItemAliases.FirstOrDefault(p => p.Value == playing.Id).Key ?? string.Empty;
            string alias = NextAnchorAlias(view, ref next);
            moments.Add(new ViewMoment(alias, playing.Id, clipAlias, frame, "anchor", anchor.Label));
            aliasToAnchor[alias] = token;
            rewritten.Add(alias);
        }

        EditProposalView withMoments = view with { Moments = moments.GroupBy(m => m.Alias).Select(g => g.First()).ToDictionary(m => m.Alias, StringComparer.Ordinal) };
        AIFunctionArguments forwarded = new();
        foreach ((string key, object? value) in arguments)
            forwarded[key] = key == argumentName ? string.Join(',', rewritten) : value;

        return (withMoments, forwarded, aliasToAnchor, null);
    }

    /// <summary>
    /// Rebuilds the synthetic moments of a stored set from its reserved anchor words, so apply resolves the same frame and
    /// stamps the namespaced id. An anchor no longer placed leaves its action without a moment, so it is dropped and reported.
    /// </summary>
    internal static async Task<(EditProposalView View, Dictionary<string, string> AliasToAnchor)> PrepareAnchorViewAsync(
        InferenceApiDbContext db, Guid projectId, EditTimeline document, EditProposalView view, IReadOnlyList<TimelineAction> actions, CancellationToken ct)
    {
        Dictionary<string, string> aliasToAnchor = new(StringComparer.Ordinal);
        List<ViewMoment> moments = [.. view.MomentRefs.Values];
        foreach (TimelineAction action in actions)
        {
            if (!action.Words.TryGetValue(AnchorWord, out string? anchorId) || !TimelineAnchorAttachment.IsNamespacedId(anchorId))
                continue;

            TimelineAnchorAttachment.Resolution resolution =
                await TimelineAnchorAttachment.ResolveAsync(db, projectId, document, anchorId, ct);
            if (!resolution.IsPlaced)
                continue;

            TimelineAnchor? anchor = await TimelineAnchorAttachment.FindAsync(db, projectId, document, anchorId, ct);
            if (anchor?.Output is null || PlayingItem(document, TimelineAnchorAttachment.FrameOf(document, anchor.Output)) is not { } playing)
                continue;

            long frame = TimelineAnchorAttachment.FrameOf(document, anchor.Output);
            string alias = action.Ids.FirstOrDefault(id => TimelineAnchorAttachment.IsEngineId(id) && id.StartsWith('q'))
                ?? $"q{moments.Count(m => m.Alias.StartsWith('q')) + 1}";
            if (moments.All(m => m.Alias != alias))
                moments.Add(new ViewMoment(alias, playing.Id, view.ItemAliases.FirstOrDefault(p => p.Value == playing.Id).Key ?? string.Empty, frame, "anchor", anchor.Label));

            foreach (string label in moments.Where(m => m.ItemId == playing.Id && m.Frame == frame).Select(m => m.Alias))
                aliasToAnchor[label] = anchorId;
            aliasToAnchor[alias] = anchorId;
        }

        if (moments.Count == view.MomentRefs.Count)
            return (view, aliasToAnchor);

        EditProposalView withMoments = view with { Moments = moments.GroupBy(m => m.Alias).Select(g => g.First()).ToDictionary(m => m.Alias, StringComparer.Ordinal) };
        return (withMoments, aliasToAnchor);
    }

    /// <summary>Adds the reserved anchor words to the actions of this turn, so apply can rebuild the anchor and stamp it.</summary>
    internal static List<TimelineAction> WithAnchorWords(
        IReadOnlyList<TimelineAction> actions, int alreadyStored, IReadOnlyDictionary<string, string> aliasToAnchor)
    {
        if (aliasToAnchor.Count == 0)
            return [.. actions];

        List<TimelineAction> result = [.. actions];
        for (int i = Math.Max(0, alreadyStored); i < result.Count; i++)
        {
            TimelineAction action = result[i];
            string? alias = action.Ids.FirstOrDefault(id => aliasToAnchor.ContainsKey(id));
            if (alias is null || action.Words.ContainsKey(AnchorWord))
                continue;

            Dictionary<string, string> words = new(action.Words, StringComparer.Ordinal)
            {
                [AnchorWord] = aliasToAnchor[alias],
                [AnchorKindWord] = IntentKindFor(action.Kind)
            };
            result[i] = action with { Words = words };
        }

        return result;
    }

    /// <summary>
    /// Stamps the namespaced anchor id onto the items a turn's groups place, and records the catalogue kind. The record
    /// frame is the one the compile wrote from the resolved moment; nothing here moves an item.
    /// </summary>
    internal static void StampAnchorIntents(
        List<EditProposalGroupResponse> groups, IEnumerable<TimelineAction> actions, EditProposalView view,
        IReadOnlyDictionary<string, string> aliasToAnchor)
    {
        if (aliasToAnchor.Count == 0)
            return;

        HashSet<int> used = [];
        foreach (TimelineAction action in actions)
        {
            string? alias = ActionAnchorAlias(action);
            string? anchorId = alias is not null
                ? aliasToAnchor.GetValueOrDefault(alias) ?? (action.Words.TryGetValue(AnchorWord, out string? word) ? word : null)
                : (action.Words.TryGetValue(AnchorWord, out string? w) ? w : null);
            if (anchorId is null)
                continue;

            Guid? anchorGuid = alias is null ? null : GuidOf(view, alias);
            string kind = action.Words.TryGetValue(AnchorKindWord, out string? storedKind) && EditTimelineValidator.IntentKinds.Contains(storedKind)
                ? storedKind
                : IntentKindFor(action.Kind);

            int at = -1;
            for (int i = 0; i < groups.Count; i++)
            {
                if (used.Contains(i))
                    continue;
                if (anchorGuid is { } id && groups[i].TouchedItemIds.Contains(id))
                {
                    at = i;
                    break;
                }
            }

            if (at < 0)
                continue;

            if (StampGroup(groups[at], anchorId, kind) is { } stamped)
            {
                groups[at] = stamped;
                used.Add(at);
            }
        }
    }

    private static EditProposalGroupResponse? StampGroup(EditProposalGroupResponse group, string anchorId, string kind)
    {
        if (group.Ops.ValueKind != JsonValueKind.Array)
            return null;

        JsonArray ops = (JsonArray)JsonNode.Parse(group.Ops.GetRawText())!;
        bool changed = false;
        foreach (JsonNode? op in ops)
        {
            if (op is not JsonObject opObject || opObject["type"]?.GetValue<string>() != "placeOnTop" || opObject["item"] is not JsonObject item)
                continue;

            JsonObject? existing = item["intent"] as JsonObject;
            string itemKind = existing?["kind"]?.GetValue<string>() ?? kind;
            item["intent"] = new JsonObject
            {
                ["kind"] = itemKind,
                ["anchorId"] = anchorId,
                ["text"] = existing?["text"]?.DeepClone()
            };
            changed = true;
        }

        return changed ? group with { Ops = JsonSerializer.SerializeToElement(ops, Web) } : null;
    }

    /// <summary>Every attached item whose anchor no enabled clip plays at read time, derived from the document.</summary>
    internal async Task<JsonArray> UnplacedAnchorsJsonAsync(Guid projectId, EditTimeline document, CancellationToken ct)
    {
        IReadOnlyList<TimelineAnchorAttachment.UnplacedAnchor> unplaced =
            await TimelineAnchorAttachment.UnplacedAsync(db, projectId, document, ct);
        return new JsonArray([.. unplaced.Select(u => (JsonNode?)new JsonObject
        {
            ["itemId"] = u.ItemId.ToString(),
            ["anchorId"] = Fence(u.AnchorId, 96),
            ["reason"] = u.Reason
        })]);
    }

    private static string AnchorRefusal(string anchorId, TimelineAnchorAttachment.Resolution resolution) =>
        new JsonObject
        {
            ["ok"] = false,
            ["error"] = resolution.Reason ?? TimelineAnchorAttachment.UnknownAnchor,
            ["code"] = resolution.State == TimelineAnchorAttachment.UnplacedState ? "ANCHOR_UNPLACED" : "ANCHOR_UNKNOWN",
            ["anchorId"] = Fence(anchorId, 96)
        }.ToJsonString();

    private static string AnchorNotPlayed(string anchorId, TimelineAnchor anchor, long frame)
    {
        double seconds = anchor.Output?.StartSec ?? 0;
        string detail =
            $"The anchor {anchor.Id} ({anchor.Label}) resolves at {seconds:0.###} s (frame {frame}), but no clip in this timeline plays that moment; " +
            "the anchor sits in a gap or in material this timeline does not cover. Move the item, extend a clip to cover that source, or pick another anchor.";
        return new JsonObject
        {
            ["ok"] = false,
            ["error"] = "anchor_not_played",
            ["code"] = "ANCHOR_NOT_PLAYED",
            ["anchorId"] = Fence(anchorId, 96),
            ["detail"] = Fence(detail, 400)
        }.ToJsonString();
    }

    private static string NextAnchorAlias(EditProposalView view, ref int next)
    {
        while (true)
        {
            string alias = $"q{next++}";
            if (!view.ItemAliases.ContainsKey(alias) && !view.FileAliases.ContainsKey(alias)
                && !view.MomentRefs.ContainsKey(alias) && !view.LineRefs.ContainsKey(alias))
                return alias;
        }
    }

    private static Item? PlayingItem(EditTimeline document, long frame) =>
        TimelineAnchorAttachment.AllItems(document).FirstOrDefault(i => i.RecordIn <= frame && frame < i.RecordOut);

    private static Guid? GuidOf(EditProposalView view, string alias)
    {
        if (view.MomentRefs.TryGetValue(alias, out ViewMoment? moment)) return moment.ItemId;
        return view.ItemAliases.TryGetValue(alias, out Guid id) ? id : null;
    }

    /// <summary>Which id token of an action names its anchor, or null for an action that creates nothing.</summary>
    private static string? ActionAnchorAlias(TimelineAction action) => action.Kind switch
    {
        TimelineActionKind.PlaceMusic or TimelineActionKind.PlaceSound or TimelineActionKind.AddGraphicAsset when action.Ids.Count > 1 => action.Ids[1],
        TimelineActionKind.AddTitle or TimelineActionKind.SetLook or TimelineActionKind.AddMove or TimelineActionKind.AddRamp
            or TimelineActionKind.AddFlash or TimelineActionKind.AddNote when action.Ids.Count > 0 => action.Ids[0],
        TimelineActionKind.ReviseItem when action.Ids.Count > 1 => action.Ids[1],
        _ => null
    };

    private static string? TextOf(object? raw) => raw switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        _ => null
    };
}
