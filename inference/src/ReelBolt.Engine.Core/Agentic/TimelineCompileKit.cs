using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Agentic;

/// <summary>The building blocks every timeline action compile shares: locating items by alias, and shaping the staged ops and their review group.</summary>
public static class TimelineCompileKit
{
    public static string? WordOf(TimelineAction action, string name) =>
        action.Words.TryGetValue(name, out string? value) && value.Length > 0 ? value : null;

    public static bool TryLocate(EditTimeline document, Guid id, out Item item)
    {
        foreach (Track track in document.Tracks)
        {
            foreach (Item candidate in track.Items)
            {
                if (candidate.Id != id) continue;
                item = candidate;
                return true;
            }
        }

        item = null!;
        return false;
    }

    public static bool TryAnchor(string alias, EditProposalView view, EditTimeline document, out Item item, out ViewMoment? moment)
    {
        moment = null;
        Guid id;
        if (view.MomentRefs.TryGetValue(alias, out ViewMoment? at))
        {
            moment = at;
            id = at.ItemId;
        }
        else if (!view.ItemAliases.TryGetValue(alias, out id))
        {
            item = null!;
            return false;
        }

        return TryLocate(document, id, out item);
    }

    public static long ProgramEnd(EditTimeline document) =>
        document.Tracks.SelectMany(t => t.Items).Select(i => i.RecordOut).DefaultIfEmpty(0).Max();

    public static JsonObject StagedOp(object shape) =>
        (JsonObject)JsonSerializer.SerializeToNode(shape, EditTimelineJson.Options)!;

    public static JsonObject TrackOp(EditTimeline document, TrackKind kind, string name, out Guid trackId)
    {
        trackId = Guid.NewGuid();
        Track track = new(trackId, kind, name, null, 64, false, true, false, false, null, []);
        return StagedOp(new { type = "addTrack", index = document.Tracks.Count, track = JsonSerializer.SerializeToNode(track, EditTimelineJson.Options) });
    }

    public static JsonObject PlaceOp(Guid trackId, Item item) =>
        StagedOp(new { type = "placeOnTop", trackId, item = JsonSerializer.SerializeToNode(item, EditTimelineJson.Options) });

    public static Provenance StagedBy(TimelineAction action) =>
        new(ProvenanceOrigin.Generated, Rationale: string.IsNullOrWhiteSpace(action.Reason) ? null : OverlayTextSanitizer.Sanitize(action.Reason, TimelineAction.MaxReasonLength), AgentName: action.AuthorAgent);

    public static EditProposalGroup StagedGroup(
        string label, IReadOnlyList<JsonObject> ops, IReadOnlyList<Guid> touched, bool userOwned, string? reason) =>
        new(
            OverlayTextSanitizer.Sanitize(label, 160),
            ops,
            touched,
            userOwned,
            string.IsNullOrWhiteSpace(reason) ? null : OverlayTextSanitizer.Sanitize(reason, TimelineAction.MaxReasonLength));
}
