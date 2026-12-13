using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// Builds the <see cref="TimelineTimeMap"/> of a rendered range from the same plan the renderer draws
/// (<see cref="SegmentPlanner.Plan"/>) over the flattened document, so the map and the picture cannot disagree.
/// Pure: no I/O, deterministic for one document and range.
/// </summary>
public static class TimelineRangeTimeMapBuilder
{
    /// <summary>
    /// The map for <paramref name="range"/> (null is the whole timeline) of <paramref name="document"/>. The document is flattened
    /// and its speed ramps expanded here, exactly as the renderer does before planning; a clip on a video track becomes one segment
    /// per stretch, and a stretch of a transition is attributed to the clip it blends from. Segments are ordered by track (lower
    /// first) and then by time, so where stretches overlap the later one is on top.
    /// </summary>
    public static TimelineTimeMap Build(EditTimeline document, TimelineRenderRange? range)
    {
        ArgumentNullException.ThrowIfNull(document);

        EditTimeline flattened = TimelineFlattener.Flatten(document);
        EditTimeline planned = SpeedRampExpander.Expand(flattened);
        RenderPlan plan = SegmentPlanner.Plan(planned, range);
        double fps = planned.Settings.Rate.Den <= 0 ? 30.0 : planned.Settings.Rate.Num / (double)planned.Settings.Rate.Den;

        IReadOnlyDictionary<Guid, Guid> origins = OriginsOf(document, flattened, fps);
        SortedDictionary<int, List<TimelineTimeMapSegment>> byTrack = [];
        foreach (RenderRegion region in plan.Regions)
        {
            foreach (RenderLayer layer in region.Layers)
            {
                MediaClip? clip = layer.Item as MediaClip ?? layer.Transition?.From;
                if (clip is null)
                    continue;

                if (!byTrack.TryGetValue(layer.TrackIndex, out List<TimelineTimeMapSegment>? segments))
                {
                    segments = [];
                    byTrack[layer.TrackIndex] = segments;
                }

                long rangeStart = region.StartFrame - plan.RangeStartFrame;
                long rangeEnd = region.EndFrame - plan.RangeStartFrame;
                if (segments.Count > 0 && segments[^1] is { } previous
                    && (previous.PieceId ?? previous.ClipId) == clip.Id && previous.RangeEndFrame == rangeStart
                    && previous.Reverse == clip.Reverse && previous.Hold == clip.Hold)
                {
                    segments[^1] = previous with { RangeEndFrame = rangeEnd };
                    continue;
                }

                Guid realId = origins.GetValueOrDefault(clip.Id, clip.Id);
                double sourceFrame = SegmentPlanner.SourceFrameAt(clip, region.StartFrame) - (clip.Reverse && !clip.Hold ? 1 : 0);
                segments.Add(new TimelineTimeMapSegment(
                    rangeStart,
                    rangeEnd,
                    region.StartFrame,
                    realId,
                    clip.AssetRef,
                    Math.Max(0, sourceFrame) / fps,
                    SegmentPlanner.EffectiveRate(clip),
                    clip.Reverse,
                    clip.Hold,
                    realId == clip.Id ? null : clip.Id));
            }
        }

        return new TimelineTimeMap(
            TimelineTimeMap.CurrentVersion,
            fps,
            plan.RangeStartFrame,
            plan.RangeEndFrame,
            [.. byTrack.SelectMany(t => t.Value)]);
    }

    private static Dictionary<Guid, Guid> OriginsOf(EditTimeline document, EditTimeline flattened, double fps)
    {
        Dictionary<Guid, Guid> hostOf = [];
        foreach (Track track in document.Tracks)
        {
            foreach (Item host in track.Items.Where(item => item is CompoundClip or MulticamClip))
            {
                EditTimeline solo = document with { Tracks = [track with { Items = [host] }] };
                foreach (MediaClip derived in TimelineFlattener.Flatten(solo).Tracks.SelectMany(t => t.Items).OfType<MediaClip>())
                    hostOf[derived.Id] = host.Id;
            }
        }

        Dictionary<Guid, Guid> origins = new(hostOf);
        foreach (MediaClip ramped in flattened.Tracks.SelectMany(t => t.Items).OfType<MediaClip>().Where(c => c.SpeedRamp is not null))
        {
            Guid real = hostOf.GetValueOrDefault(ramped.Id, ramped.Id);
            foreach (MediaClip piece in SpeedRampExpander.Blade(ramped, fps))
                origins[piece.Id] = real;
        }

        return origins;
    }
}
