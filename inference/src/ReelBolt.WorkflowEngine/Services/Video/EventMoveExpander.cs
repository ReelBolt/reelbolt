using System.Text.Json.Nodes;
using ReelBolt.Shared.Workflows;
using ReelBolt.WorkflowEngine.Services.Video.Events;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>One event move's outcome, as reported in the step output.</summary>
internal sealed record EventMoveReportEntry(string EventId, bool Applied, string? Reason, int SourceIndex, int Keyframes);

/// <summary>The result of <see cref="EventMoveExpander.Expand"/>: the produced reframes and a per-entry report.</summary>
internal sealed record EventMoveExpansion(IReadOnlyList<VideoReframe> Reframes, IReadOnlyList<EventMoveReportEntry> Report)
{
    internal static readonly EventMoveExpansion Empty = new([], []);

    internal JsonObject ToNode()
    {
        var dropped = new JsonArray();
        var applied = new JsonArray();
        foreach (EventMoveReportEntry e in Report)
        {
            if (e.Applied)
                applied.Add(new JsonObject { ["eventId"] = e.EventId, ["sourceIndex"] = e.SourceIndex, ["keyframes"] = e.Keyframes });
            else
                dropped.Add(new JsonObject { ["eventId"] = e.EventId, ["reason"] = e.Reason });
        }

        return new JsonObject { ["movesApplied"] = applied, ["dropped"] = dropped };
    }
}

/// <summary>
/// Turns <see cref="VideoCompileStepConfig.EventMoves"/> into ordinary <see cref="VideoReframe"/>s (docs/video-editing.md
/// "Moves on events"). The event id resolves to the source second and region in the analysis; every number below comes from
/// the word tables in this file, never from config. Pure: no I/O, deterministic (the shake seed is a hash of the event).
/// </summary>
internal static class EventMoveExpander
{
    public const string UnknownAnchorReason = "unknown_anchor_id";
    public const string CutAwayReason = "anchor_cut_away";
    public const string NotInSourceReason = "event_not_in_source";
    public const string OverlapReason = "overlaps_other_reframe";

    internal static double PeakZoom(EventMoveIntensity i) => EventMoveKeyframes.PeakZoom(i);

    internal static double PanZoom(EventMoveIntensity i) => EventMoveKeyframes.PanZoom(i);

    internal static double PanTravel(EventMoveIntensity i) => EventMoveKeyframes.PanTravel(i);

    internal static double HoldSeconds(EventMoveHold h) => EventMoveKeyframes.HoldSeconds(h);

    internal static double ShakeAmplitude(EventMoveIntensity i) => EventMoveKeyframes.ShakeAmplitude(i);

    internal const double ShakeZoom = EventMoveKeyframes.ShakeZoom;
    internal const double ShakeHz = EventMoveKeyframes.ShakeHz;
    internal const double SnapSeconds = EventMoveKeyframes.SnapSeconds;
    internal const double ReleaseSeconds = EventMoveKeyframes.ReleaseSeconds;
    internal const double ShakeLeadSeconds = EventMoveKeyframes.ShakeLeadSeconds;

    /// <summary>The 3x3 centre of an event region (or the middle when it has none).</summary>
    internal static (double X, double Y) CellCentre(ReelBolt.Shared.Workflows.VideoEvents.VideoEventRegion? region) =>
        EventMoveKeyframes.CellCentre(region);

    internal static ulong Seed(string eventId, int sourceIndex, int frame) => EventMoveKeyframes.Seed(eventId, sourceIndex, frame);

    /// <summary>The keyframes of one move, times relative to the reframe's start (which is the first keyframe at 0).</summary>
    internal static List<ReframeKeyframe> Keyframes(EventMoveRequest m, double cx, double cy, ulong seed) =>
        EventMoveKeyframes.Keyframes(m, cx, cy, seed);

    /// <summary>
    /// Expands every entry. Unknown ids, events outside the kept cut, events not in a source clip and moves that would
    /// overlap another reframe of the same source are dropped with a reason, never relocated.
    /// </summary>
    internal static EventMoveExpansion Expand(
        VideoCompileStepConfig config,
        VideoAnalysisArtifact artifact,
        IReadOnlyList<(int SourceIndex, double Start, double End)> keptSpans)
    {
        if (config.EventMoves is not { Count: > 0 } requests)
            return EventMoveExpansion.Empty;

        var offered = new HashSet<string>(artifact.OfferedEventIds ?? [], StringComparer.Ordinal);
        var taken = new Dictionary<int, List<(double From, double To)>>();
        foreach (VideoReframe r in config.Reframes ?? [])
        {
            if (r is null)
                continue;
            if (!taken.TryGetValue(r.SourceIndex, out var list))
                taken[r.SourceIndex] = list = [];
            double to = r.ToSec ?? r.StartSec + (r.Keyframes.Count > 0 ? r.Keyframes[^1].AtSec : 0);
            list.Add((r.StartSec, r.ToSec is null && r.FromSec is null ? double.PositiveInfinity : to));
        }

        // A followSubject entry that names its source owns that range too: a move there drops (overlaps_other_reframe)
        // instead of failing REFRAME_OVERLAP once the follow is expanded. Entries without a SourceIndex resolve later.
        foreach (FollowSubjectRequest f in config.FollowSubject ?? [])
        {
            if (f?.SourceIndex is not { } fs)
                continue;
            if (!taken.TryGetValue(fs, out var fl))
                taken[fs] = fl = [];
            fl.Add((f.FromSec ?? 0, f.ToSec ?? double.PositiveInfinity));
        }

        var produced = new List<VideoReframe>();
        var report = new List<EventMoveReportEntry>();
        foreach (EventMoveRequest request in requests)
        {
            if (request.WordId is { } wordId)
            {
                // Emphasis (S47): the move lands on the named transcript word's own start, centred; no event is involved.
                VideoAnalysisWord? word = artifact.Words?.FirstOrDefault(w => string.Equals(w.Id, wordId, StringComparison.Ordinal));
                if (word is null)
                {
                    report.Add(new(wordId, false, UnknownAnchorReason, -1, 0));
                    continue;
                }

                double wordAt = word.StartSec;
                if (!keptSpans.Any(s => s.SourceIndex == word.SourceIndex && wordAt >= s.Start - 1e-9 && wordAt < s.End))
                {
                    report.Add(new(wordId, false, CutAwayReason, word.SourceIndex, 0));
                    continue;
                }

                List<ReframeKeyframe> wordKeys = Keyframes(request, 0.5, 0.5, Seed(wordId, word.SourceIndex, (int)Math.Round(wordAt * 1000)));
                double wordFrom = request.Move == EventMoveKind.Shake ? Math.Max(0, wordAt - ShakeLeadSeconds) : wordAt;
                double wordTo = wordFrom + wordKeys[^1].AtSec;
                if (taken.GetValueOrDefault(word.SourceIndex) is { } wordEarlier && wordEarlier.Any(t => wordFrom < t.To - 1e-9 && t.From < wordTo - 1e-9))
                {
                    report.Add(new(wordId, false, OverlapReason, word.SourceIndex, 0));
                    continue;
                }

                if (!taken.TryGetValue(word.SourceIndex, out var wordMine))
                    taken[word.SourceIndex] = wordMine = [];
                wordMine.Add((wordFrom, wordTo));
                produced.Add(new VideoReframe(word.SourceIndex, wordFrom, wordTo, wordKeys));
                report.Add(new(wordId, true, null, word.SourceIndex, wordKeys.Count));
                continue;
            }

            if (!offered.Contains(request.EventId) || VideoEventOffers.Find(artifact, request.EventId) is not { } ev)
            {
                report.Add(new(request.EventId, false, UnknownAnchorReason, -1, 0));
                continue;
            }

            if (ev.SourceIndex is not { } source)
            {
                report.Add(new(request.EventId, false, NotInSourceReason, -1, 0));
                continue;
            }

            double at = ev.ContentSec;
            if (!keptSpans.Any(s => s.SourceIndex == source && at >= s.Start - 1e-9 && at < s.End))
            {
                report.Add(new(request.EventId, false, CutAwayReason, source, 0));
                continue;
            }

            (double cx, double cy) = CellCentre(ev.Region);
            List<ReframeKeyframe> keys = Keyframes(request, cx, cy, Seed(request.EventId, source, ev.Frame));
            // The framing starts on the event's own second; a shake starts a beat earlier so its first jolt lands on the event.
            double from = request.Move == EventMoveKind.Shake ? Math.Max(0, at - ShakeLeadSeconds) : at;
            double span = keys[^1].AtSec;
            double reframeTo = from + span;

            if (taken.GetValueOrDefault(source) is { } earlier && earlier.Any(t => from < t.To - 1e-9 && t.From < reframeTo - 1e-9))
            {
                report.Add(new(request.EventId, false, OverlapReason, source, 0));
                continue;
            }

            if (!taken.TryGetValue(source, out var mine))
                taken[source] = mine = [];
            mine.Add((from, reframeTo));
            produced.Add(new VideoReframe(source, from, reframeTo, keys));
            report.Add(new(request.EventId, true, null, source, keys.Count));
        }

        return new EventMoveExpansion(produced, report);
    }
}
