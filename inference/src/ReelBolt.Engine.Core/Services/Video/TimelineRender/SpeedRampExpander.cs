using System.Security.Cryptography;
using System.Text;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// S13 (shared-project-engine): speed-ramp parity. A <see cref="MediaClip"/> that carries a <see cref="SpeedRamp"/> is bladed, in
/// one pass before planning, into back-to-back constant-rate pieces (the same shape <c>SpeedRampApplier</c>/<c>RampTimeline</c> give
/// the render plan: piecewise constant-rate stretches of the source). The document already stores output-time positions, so every
/// later item (captions, sfx, overlays, other tracks) is untouched and rides along exactly as in the render plan, where everything
/// is composed on the program and mapped through the ramp. Pure; a document without a ramp is returned as the same instance.
/// </summary>
public static class SpeedRampExpander
{
    private const int MinPieces = 2;
    private const int MaxPieces = 24;
    private const int TargetPieceFrames = 4;
    private const int SamplesPerPiece = 16;

    public static EditTimeline Expand(EditTimeline document) => Expand(document, null);

    /// <summary>As <see cref="Expand(EditTimeline)"/>, but only the clips <paramref name="only"/> accepts are bladed (null accepts every ramped clip).</summary>
    public static EditTimeline Expand(EditTimeline document, Func<MediaClip, bool>? only)
    {
        ArgumentNullException.ThrowIfNull(document);
        bool Wanted(Item i) => i is MediaClip { SpeedRamp: not null } m && (only?.Invoke(m) ?? true);
        if (!document.Tracks.Any(t => t.Items.Any(Wanted)))
            return document;

        double fps = document.Settings.Rate.Num / (double)document.Settings.Rate.Den;
        List<Track> tracks = [];
        foreach (Track track in document.Tracks)
        {
            if (!track.Items.Any(Wanted))
            {
                tracks.Add(track);
                continue;
            }

            List<Item> items = [];
            foreach (Item item in track.Items)
            {
                if (Wanted(item))
                    items.AddRange(Blade((MediaClip)item, fps));
                else
                    items.Add(item);
            }

            tracks.Add(track with { Items = items });
        }

        return document with { Tracks = tracks };
    }

    /// <summary>The constant-rate pieces of one ramped clip, in output order, covering exactly its record span.</summary>
    public static IReadOnlyList<MediaClip> Blade(MediaClip clip, double fps = 0)
    {
        SpeedRamp ramp = clip.SpeedRamp!;
        long duration = clip.RecordOut - clip.RecordIn;
        if (clip.Hold || duration <= 0)
            return [Piece(clip, clip.Id, clip.RecordIn, clip.RecordOut, clip.SourceIn, clip.PlaybackRate, clip.FadeInFrames, clip.FadeOutFrames, fps)];

        bool flat = Math.Abs(ramp.FromRate - ramp.ToRate) < 1e-9;
        int n = flat ? 1 : (int)Math.Clamp((duration + TargetPieceFrames - 1) / TargetPieceFrames, MinPieces, MaxPieces);
        n = (int)Math.Min(n, duration);

        // Source frames consumed by each piece: the mean rate over the piece times its length.
        long[] bounds = new long[n + 1];
        for (int k = 0; k <= n; k++)
            bounds[k] = (long)Math.Round((double)duration * k / n);

        // A fade is a linear gain ramp inside ONE piece, so the first/last piece is made at least as long as its fade (when the clip allows).
        // Every other piece keeps at least one frame, so the bounds stay strictly increasing for any fade lengths.
        if (n >= 2)
        {
            long first = Math.Max(bounds[1], Math.Min(clip.FadeInFrames, duration - (n - 1)));
            bounds[1] = first;
            if (n >= 3)
            {
                long lastStart = Math.Max(first + (n - 2), Math.Min(bounds[n - 1], Math.Max(duration - clip.FadeOutFrames, 0)));
                bounds[n - 1] = lastStart;
                for (int k = 2; k < n - 1; k++)
                    bounds[k] = Math.Clamp(bounds[k], first + (k - 1), lastStart - (n - 1 - k));
            }
        }

        // The rate of each piece is the ramp's mean over it, kept inside the renderer's one playback-rate range BEFORE the source
        // position accumulates (so the source actually read is the source the pieces say they read).
        double[] consumed = new double[n];
        double[] rates = new double[n];
        for (int k = 0; k < n; k++)
        {
            long len = bounds[k + 1] - bounds[k];
            double sum = 0;
            for (int s = 0; s < SamplesPerPiece; s++)
            {
                double t = ((bounds[k] + (s + 0.5) / SamplesPerPiece * len)) / duration;
                sum += ClampRate(RateAt(ramp, t));
            }

            rates[k] = sum / SamplesPerPiece;
        }

        // playbackRate is the clip's MEAN rate (the validator's source-extent check reads it): the curve is always scaled to it, so the source the pieces read is the source the check counted. Rates stay inside the renderer's [0.1, 10] range (the document allows up to 16; the clamp is the one the picture and sound share).
        if (clip.PlaybackRate > 0)
        {
            double mean = 0;
            for (int k = 0; k < n; k++)
                mean += rates[k] * (bounds[k + 1] - bounds[k]);
            mean /= duration;
            if (mean > 0)
            {
                double scale = clip.PlaybackRate / mean;
                for (int k = 0; k < n; k++)
                    rates[k] = ClampRate(rates[k] * scale);
            }
        }

        double total = 0;
        for (int k = 0; k < n; k++)
        {
            consumed[k] = rates[k] * (bounds[k + 1] - bounds[k]);
            total += consumed[k];
        }

        List<MediaClip> pieces = [];
        double cursor = 0;
        for (int k = 0; k < n; k++)
        {
            long recIn = clip.RecordIn + bounds[k];
            long recOut = clip.RecordIn + bounds[k + 1];
            // Forwards the piece starts at the running total; reversed, the clip reads from its end back towards sourceIn.
            double lowest = clip.Reverse ? total - cursor - consumed[k] : cursor;
            long sourceIn = clip.SourceIn + (long)Math.Round(lowest);
            long fadeIn = k == 0 ? Math.Min(clip.FadeInFrames, recOut - recIn) : 0;
            long fadeOut = k == n - 1 ? Math.Min(clip.FadeOutFrames, recOut - recIn) : 0;
            Guid id = k == 0 ? clip.Id : PieceId(clip.Id, k);
            pieces.Add(Piece(clip, id, recIn, recOut, sourceIn, rates[k], fadeIn, fadeOut, fps));
            cursor += consumed[k];
        }

        return pieces;
    }

    private static double ClampRate(double rate) =>
        Math.Clamp(rate, RegionFilterGraphBuilder.MinPlaybackRate, RegionFilterGraphBuilder.MaxPlaybackRate);

    /// <summary>The rate at normalised output time <paramref name="t"/> (0..1) along the ramp's easing.</summary>
    public static double RateAt(SpeedRamp ramp, double t)
    {
        double x = Math.Clamp(t, 0, 1);
        double e = ramp.Easing switch
        {
            "easeIn" => x * x,
            "easeOut" => 1 - (1 - x) * (1 - x),
            "easeInOut" => x < 0.5 ? 2 * x * x : 1 - 2 * (1 - x) * (1 - x),
            _ => x,
        };
        return ramp.FromRate + (ramp.ToRate - ramp.FromRate) * e;
    }

    private static Guid PieceId(Guid id, int index)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"speed-ramp:{id:N}:{index}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>A copy of <paramref name="c"/> with other region effects (the record has no init setters).</summary>
    internal static MediaClip Clone(MediaClip c, IReadOnlyList<RegionClipEffect>? regionEffects) =>
        new(c.Id, c.Name, c.RecordIn, c.RecordOut, c.AssetRef, c.SourceIn, c.PlaybackRate, c.Enabled, c.Provenance,
            c.GainDb, c.Transform, c.Crop, c.Reverse, c.Hold, c.FadeInFrames, c.FadeOutFrames,
            c.Grade, c.Mask, c.Keyer, c.Effects, c.Stabilize, c.Reframe, c.RetimeQuality, c.CornerPin, c.ChannelMap, c.LinkId,
            regionEffects, c.InputProfile, c.SourceRotation, c.BlendMode, c.SpeedRamp, c.Border, c.Purpose, c.Overlay, FadeOutSec: c.FadeOutSec, Whips: c.Whips, Audio: c.Audio)
        { Intent = c.Intent, ReframeZoompan = c.ReframeZoompan };

    private static IReadOnlyList<ClipWhip>? PieceWhips(MediaClip c, long recordIn, long recordOut)
    {
        if (c.Whips is not { Count: > 0 } all) return null;
        List<ClipWhip> kept = [.. all.Where(w => w.Side == ClipWhip.SideIn ? recordIn == c.RecordIn : recordOut == c.RecordOut)];
        return kept.Count == 0 ? null : kept;
    }

    private static MediaClip Piece(MediaClip c, Guid id, long recordIn, long recordOut, long sourceIn, double rate, long fadeIn, long fadeOut, double fps) =>
        new(id, c.Name, recordIn, recordOut, c.AssetRef, sourceIn, rate, c.Enabled, c.Provenance,
            c.GainDb, c.Transform, c.Crop, c.Reverse, c.Hold, fadeIn, fadeOut,
            c.Grade, c.Mask, c.Keyer, c.Effects, c.Stabilize, c.Reframe, c.RetimeQuality, c.CornerPin, c.ChannelMap, c.LinkId,
            c.RegionEffects, c.InputProfile, c.SourceRotation, c.BlendMode, null, c.Border, c.Purpose, c.Overlay, FadeOutSec: c.FadeOutSec,
            Whips: PieceWhips(c, recordIn, recordOut), Audio: c.Audio)
        { Intent = c.Intent, ReframeZoompan = SliceReframe(c.ReframeZoompan, c.SourceIn, sourceIn, (recordOut - recordIn) * rate, fps) };

    private static ReframeZoompanTrack? SliceReframe(ReframeZoompanTrack? track, long clipSourceIn, long sourceIn, double sourceFrames, double fps)
    {
        if (track is null || fps <= 0) return track;
        double start = (sourceIn - clipSourceIn) / fps;
        return track.Slice(start, start + (sourceFrames / fps));
    }
}
