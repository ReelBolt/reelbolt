using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Editing.Proposals;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.Engine.Core.Tests.Agentic;

internal static class TimelineActionTestKit
{
    internal static TimelineAction Action(TimelineActionKind kind, params string[] ids) =>
        new(kind, TimelineLane.Cut, ids, new Dictionary<string, string>(), string.Empty, "reason", "Editor", Guid.Empty);

    internal static EditProposalView View(
        Dictionary<string, Guid>? items = null,
        Dictionary<string, Guid>? files = null,
        Dictionary<string, ProposalLineRef>? lines = null,
        Dictionary<string, ViewMoment>? moments = null) =>
        new("view", items ?? [], files ?? [], 0, 1000, Lines: lines, Moments: moments);

    internal static TimelineAction Worded(TimelineActionKind kind, Dictionary<string, string> words, params string[] ids) =>
        new(kind, TimelineLane.Cut, ids, words, string.Empty, "reason", "Editor", Guid.Empty);

    internal static MediaClip Clip(Guid id, long recordIn, long recordOut, Guid? file = null) =>
        new(id, "clip", recordIn, recordOut, new AssetRef(AssetRefKind.ProjectFile, file ?? Guid.NewGuid()));

    internal static EditTimeline Timeline(params Item[] items) =>
        new(1, Guid.NewGuid(), Guid.NewGuid(), "t",
            new EditTimelineSettings(1920, 1080, new Rational(30, 1), 48000, new Rational(1, 1), AspectPolicy.Fit, 0),
            [new Track(Guid.NewGuid(), TrackKind.Video, "V1", null, 64, false, true, false, false, null, items)],
            []);
}
