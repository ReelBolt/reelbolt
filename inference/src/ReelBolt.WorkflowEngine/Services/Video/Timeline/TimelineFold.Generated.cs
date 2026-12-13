using System.Text.Json.Nodes;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The generated family: each generated clip the compile resolved is laid at its kept window — a cold open or end card as a picture
/// segment of its own (prepended or appended, the body moving by its length), a seam bridge spliced before its anchor, and a cutaway as
/// a picture replacement over its anchor window with the film's own sound left alone. Every number comes from the resolved span the
/// resolver wrote (<see cref="AnchorResolvedSpan"/>), never from the action.
/// </summary>
public sealed partial class TimelineFold
{
    /// <summary>The video track cutaways are painted on, above the cut.</summary>
    public const string GeneratedCutawayTrack = "Generated Cutaways";

    /// <summary>The audio track a cold open's or end card's own sound plays on, when the compile keeps it.</summary>
    public const string GeneratedAudioTrack = "Generated Audio";

    private Step CompilePlaceGeneratedClip(EditTimeline document, TimelineAction action, string key)
    {
        AnchorResolvedSpan? span = anchors.ResolvedSpans?.FirstOrDefault(s => s.Id == action.Ids.FirstOrDefault());
        if (span is null) return Step.Fail(TimelineDropReason.AnchorCutAway);
        if (!AnchorResolvedSpanKinds.IsLaidGenerated(span.Kind)) return Step.Fail(TimelineDropReason.PartMissing);
        if (span.FileId == Guid.Empty) return Step.Fail(TimelineDropReason.PartMissing);

        AssetRef reference = new(AssetRefKind.ProjectFile, span.FileId);
        long start = Frames(document, span.OutputStartSec);
        long length = Math.Max(1, (long)Math.Floor(Math.Max(0, span.OutputEndSec - span.OutputStartSec) * Fps(document)));
        long available = Math.Max(1, (long)Math.Floor(Math.Max(0, span.SourceEndSec - span.SourceStartSec) * Fps(document)));
        length = Math.Min(length, available);
        if (length <= 0) return Step.Fail(TimelineDropReason.AnchorCutAway);

        if (span.Kind == AnchorResolvedSpanKinds.Cutaway)
        {
            MediaClip picture = new(ItemIdOf(key), Truncate(span.Purpose ?? span.Kind, 40), start, start + length, reference, Purpose: AnchorResolvedSpanKinds.Cutaway);
            return PlaceFree(document, GeneratedCutawayTrack, TrackKind.Video, picture) is { } placed
                ? Step.Ok(placed) : Step.Fail(TimelineDropReason.Overlap);
        }

        bool crossing = document.Tracks.SelectMany(t => t.Items).Any(i => i.RecordIn < start && start < i.RecordOut);
        if (crossing) return Step.Fail(TimelineDropReason.AnchorCutAway);
        EditTimeline shifted = ShiftFrom(document, start, length);
        if (shifted.Tracks.Where(t => t.Kind == TrackKind.Video).SelectMany(t => t.Items).Any(i => i.RecordIn < start + length && start < i.RecordOut))
            return Step.Fail(TimelineDropReason.Overlap);

        MediaClip segment = new(ItemIdOf(key), Truncate(span.Purpose ?? span.Kind, 40), start, start + length, reference, Purpose: span.Kind);
        EditTimeline withPicture = InsertVideo(shifted, segment);
        if (!span.Audio) return Step.Ok(withPicture);

        MediaClip sound = new(ItemIdOf(key, 1), segment.Name, start, start + length, reference, Purpose: span.Kind);
        return PlaceFree(withPicture, GeneratedAudioTrack, TrackKind.Audio, sound) is { } withSound
            ? Step.Ok(withSound) : Step.Fail(TimelineDropReason.Overlap);
    }

    private EditTimeline InsertVideo(EditTimeline document, MediaClip clip)
    {
        (EditTimeline withTrack, Track track) = EnsureTrack(document, VideoTrack, TrackKind.Video);
        return withTrack with { Tracks = [.. withTrack.Tracks.Select(t => t.Id == track.Id ? t with { Items = t.Items.Append(clip).OrderBy(i => i.RecordIn).ToList() } : t)] };
    }

    private static EditTimeline ShiftFrom(EditTimeline document, long at, long by) =>
        by <= 0
            ? document
            : document with
            {
                Tracks = [.. document.Tracks.Select(t => t with
                {
                    Items = [.. t.Items.Select(i => i.RecordIn >= at
                        ? Patch(i, n => { n["recordIn"] = i.RecordIn + by; n["recordOut"] = i.RecordOut + by; })
                        : i)]
                })]
            };
}
