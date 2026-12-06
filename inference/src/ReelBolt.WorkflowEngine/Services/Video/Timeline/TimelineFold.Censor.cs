using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows.RunTimeline;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

public sealed partial class TimelineFold
{
    /// <summary>
    /// DISPLAY ONLY: what the editor shows for a censored stretch. The film's privacy does NOT rest on this fold: every render of a run timeline
    /// blanks the picture in the compile's stored <c>censorWindows</c> as its last stage (<c>RunTimelineCensorGuard</c>), whatever the head holds.
    /// WithholdPicture [windowId]: no original picture inside the window. Every media clip of a video track is trimmed or split so it
    /// does not play there (a hole is left), the right piece's source in-point advancing with its start; an insert over the window is
    /// dropped; a nested clip (which this fold never creates) refuses, so nothing is left to play. Captions, titles and graphics stay.
    /// A window the anchors do not know drops with <see cref="TimelineDropReason.AnchorCutAway"/>, and the compile reports it.
    /// </summary>
    private Step CompileWithholdPicture(EditTimeline document, TimelineAction action, string key)
    {
        if (action.Ids.Count == 0) return Step.Fail(TimelineDropReason.TargetGone);
        if (anchors.Resolve(action.Ids[0]) is not { } span || ProgramRange(document, span) is not { } window)
            return Step.Fail(TimelineDropReason.AnchorCutAway);

        int piece = 0;
        List<Track> tracks = [];
        foreach (Track track in document.Tracks)
        {
            if (track.Kind != TrackKind.Video)
            {
                tracks.Add(track);
                continue;
            }

            List<Item> items = [];
            foreach (Item item in track.Items)
            {
                if (item.RecordIn >= window.End || item.RecordOut <= window.Start)
                {
                    items.Add(item);
                    continue;
                }

                switch (item)
                {
                    case MediaClip { SpeedRamp: not null } or MediaClip { Reverse: true } or MediaClip { Hold: true }:
                        // A ramp, a reversed or a held clip does not map program time to source time linearly, so it cannot be split here
                        // without guessing: it drops (reported) and the render-time blanking still hides the stretch.
                        return Step.Fail(TimelineDropReason.ValidatorRefused);
                    case MediaClip clip:
                        if (clip.RecordIn < window.Start)
                            items.Add(Rebuilt(clip, clip.Id, clip.RecordIn, window.Start, clip.SourceIn, clip.FadeInFrames, 0, clip.LinkId));
                        if (clip.RecordOut > window.End)
                        {
                            long skipped = (long)Math.Round((window.End - clip.RecordIn) * clip.PlaybackRate);
                            items.Add(Rebuilt(
                                clip, ItemIdOf(key, ++piece), window.End, clip.RecordOut, clip.SourceIn + skipped, 0, clip.FadeOutFrames,
                                // One link group has one clip per track, and the validator refuses two linked clips on one track: the right piece
                                // therefore loses its link to the camera audio (which keeps playing, as in the compile: picture only).
                                clip.RecordIn < window.Start ? null : clip.LinkId));
                        }

                        break;
                    case InsertClip:
                    case Transition:
                        break; // dropped: it would show, or join, the withheld picture
                    case CompoundClip:
                    case MulticamClip:
                        return Step.Fail(TimelineDropReason.ValidatorRefused);
                    default:
                        items.Add(item); // titles, captions, generators, adjustments carry no original picture
                        break;
                }
            }

            tracks.Add(track with { Items = [.. items.OrderBy(i => i.RecordIn)] });
        }

        return Step.Ok(document with { Tracks = tracks });
    }

    /// <summary>
    /// The whips a trimmed piece keeps: a piece that keeps the original start keeps the "in" whip, a piece that keeps the original end keeps
    /// the "out" whip, and a new interior edge of a split keeps none — the compile never whips a cut it did not make.
    /// </summary>
    internal static IReadOnlyList<ClipWhip>? PieceWhips(MediaClip c, long recordIn, long recordOut)
    {
        if (c.Whips is not { Count: > 0 } all) return null;
        List<ClipWhip> kept = [.. all.Where(w => w.Side == ClipWhip.SideIn ? recordIn == c.RecordIn : recordOut == c.RecordOut)];
        return kept.Count == 0 ? null : kept;
    }

    /// <summary>A clip's fields are read-only on the record, so a trimmed piece is rebuilt field for field (every member, the ramp, the border and its edge whips included).</summary>
    internal static MediaClip Rebuilt(MediaClip c, Guid id, long recordIn, long recordOut, long sourceIn, long fadeIn, long fadeOut, string? linkId) =>
        new(id, c.Name, recordIn, recordOut, c.AssetRef, sourceIn, c.PlaybackRate, c.Enabled, c.Provenance, c.GainDb, c.Transform, c.Crop,
            c.Reverse, c.Hold, fadeIn, fadeOut, c.Grade, c.Mask, c.Keyer, c.Effects, c.Stabilize, c.Reframe, c.RetimeQuality, c.CornerPin,
            c.ChannelMap, linkId, c.RegionEffects, c.InputProfile, c.SourceRotation, c.BlendMode, c.SpeedRamp, c.Border, c.Purpose, c.Overlay, c.FadeOutSec,
            ReframeZoompan: c.ReframeZoompan, Whips: PieceWhips(c, recordIn, recordOut), Audio: c.Audio)
        {
            Intent = c.Intent
        };
}
