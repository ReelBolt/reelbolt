using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video.Tracking;

/// <summary>
/// The provider-free half of markerless object tracking: frame sizing and sampling limits, the
/// seed-frame planar tracking call, and the conversion of tracked quads into an insert-region
/// track. <c>ObjectTrackingService</c> (which adds the Vision-provider seeds) and the engine
/// binary's seeded <c>analysis.run</c> feature pass both go through these, so a hosted analysis and
/// a local one compute the very same track from the same footage and seed. See
/// docs/video-editing.md "Tracking objects".
/// </summary>
public static class FeatureTracking
{
    /// <summary>Overlap (IoU of bounding boxes) above which a new seed is the object an existing track already follows.</summary>
    public const double SameObjectIou = 0.3;

    /// <summary>Cap on sampled frames for one pass.</summary>
    public const int MaxSampleFrames = 3000;

    /// <summary>Cap on the sampled grayscale buffer, in bytes.</summary>
    public const long MaxSampleBytes = 600L * 1024 * 1024;

    /// <summary>Why a track may stop before the video ends: the frame pass filled its sample cap.</summary>
    public const string SamplingStoppedEarlyReason =
        "the video is longer than its file says, so the objects were followed only up to the point the frame reading stopped";

    /// <summary>The fixed part of <see cref="TrackLimitReason"/>: how a recorded reason is known to be that one.</summary>
    public const string TrackLimitReasonMark = " sighting(s) were not tracked because MaxObjectTracks (";

    /// <summary>Why a sighting was left untracked: the per-source track cap was reached.</summary>
    public static string TrackLimitReason(int untracked, int maxTracks) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{untracked}{TrackLimitReasonMark}{maxTracks}) was reached");

    /// <summary>
    /// True when the gray pass returned as many frames as it may write: an honest file asked for
    /// <paramref name="maxSampleFrames"/> stays below that, so a full buffer means frames were left
    /// unread.
    /// </summary>
    public static bool SamplingStoppedEarly(int frameCount, int maxSampleFrames) =>
        frameCount >= FfmpegFrameGridSampler.PlanMaxGrayFrames(maxSampleFrames);

    /// <summary>Tracking resolution: the source scaled so its longest side is at most <paramref name="maxSide"/>, even dimensions.</summary>
    public static (int Width, int Height) TrackingSize(int sourceWidth, int sourceHeight, int maxSide)
    {
        int side = Math.Clamp(maxSide, 320, 1920);
        double scale = Math.Min(1.0, side / (double)Math.Max(sourceWidth, sourceHeight));
        int w = Math.Max(16, (int)Math.Round(sourceWidth * scale / 2) * 2);
        int h = Math.Max(16, (int)Math.Round(sourceHeight * scale / 2) * 2);
        return (w, h);
    }

    /// <summary>The sampled-frame cap for a tracking size, bounded by <see cref="MaxSampleBytes"/>.</summary>
    public static int MaxFrames(int width, int height) =>
        (int)Math.Clamp(MaxSampleBytes / ((long)width * height), 30, MaxSampleFrames);

    /// <summary>0, then every <paramref name="everySec"/>, capped at <paramref name="max"/> lookups spread over the whole clip.</summary>
    public static IReadOnlyList<double> DetectionTimes(double durationSec, double everySec, int max)
    {
        if (durationSec <= 0)
            return [0];

        int wanted = (int)Math.Floor(durationSec / everySec) + 1;
        double step = wanted <= max ? everySec : durationSec / max;
        int count = Math.Min(wanted, max);
        return Enumerable.Range(0, count).Select(i => Math.Round(i * step, 3)).ToList();
    }

    /// <summary>Tunes the tracker for this seed's footage, then follows the seed forward and backward.</summary>
    public static (List<TrackedQuad> Quads, VideoInsertTrackTuning Tuning) TrackSeed(
        GrayFrames frames, int seedFrame, (double X, double Y)[] corners)
    {
        var tuned = PlanarTrackerTuner.Tune(frames, seedFrame, corners, new PlanarTrackerOptions());
        return (PlanarTracker.Track(frames, seedFrame, corners, tuned.Options), tuned.Tuning);
    }

    /// <summary>
    /// Does an existing track already follow this seed's object at the seed's frame? Overlap, OR
    /// the seed's centre inside the track's quad grown by half: a vision box is often looser or a
    /// little offset compared with the tracked quad of the same plate, and IoU alone let the same
    /// plate start a second and third track — on a real clip those duplicates used up the track
    /// cap and a plate that reappeared later went untracked.
    /// </summary>
    public static bool Covers(List<TrackedQuad> quads, int seedFrame, (double X, double Y)[] seedCorners)
    {
        TrackedQuad? at = quads.FirstOrDefault(q => q.FrameIndex == seedFrame);
        if (at is null)
            return false;
        if (Iou(at.Corners, seedCorners) > SameObjectIou)
            return true;
        double cx = seedCorners.Average(c => c.X), cy = seedCorners.Average(c => c.Y);
        return Geometry.PointInPolygon(PlanarTracker.Grow(at.Corners, 0.5), cx, cy);
    }

    /// <summary>Intersection over union of two quads' bounding boxes.</summary>
    public static double Iou((double X, double Y)[] a, (double X, double Y)[] b)
    {
        double ax0 = a.Min(p => p.X), ay0 = a.Min(p => p.Y), ax1 = a.Max(p => p.X), ay1 = a.Max(p => p.Y);
        double bx0 = b.Min(p => p.X), by0 = b.Min(p => p.Y), bx1 = b.Max(p => p.X), by1 = b.Max(p => p.Y);
        double iw = Math.Max(0, Math.Min(ax1, bx1) - Math.Max(ax0, bx0));
        double ih = Math.Max(0, Math.Min(ay1, by1) - Math.Max(ay0, by0));
        double inter = iw * ih;
        double union = (ax1 - ax0) * (ay1 - ay0) + (bx1 - bx0) * (by1 - by0) - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>One tracker run as an insert-region track, coordinates normalized to the frame.</summary>
    public static VideoInsertRegionTrack? ToTrack(
        string label, List<TrackedQuad> quads, VideoInsertTrackTuning tuning, GrayFrames frames, int sourceWidth, int sourceHeight)
    {
        if (quads.Count == 0)
            return null;

        double w = frames.Width, h = frames.Height, fps = frames.Fps;
        List<TrackedQuad> smoothed = SmoothCorners(quads);
        var keyframes = smoothed
            .Select(q => new VideoInsertQuadKeyframe(
                Math.Round(q.FrameIndex / fps, 4),
                Math.Round(q.Corners[0].X / w, 5), Math.Round(q.Corners[0].Y / h, 5),
                Math.Round(q.Corners[1].X / w, 5), Math.Round(q.Corners[1].Y / h, 5),
                Math.Round(q.Corners[3].X / w, 5), Math.Round(q.Corners[3].Y / h, 5),
                Math.Round(q.Corners[2].X / w, 5), Math.Round(q.Corners[2].Y / h, 5)))
            .ToList();

        double meanArea = quads.Average(q => Math.Abs(Geometry.Area(q.Corners)) / (w * h));
        double sx = sourceWidth / w, sy = sourceHeight / h;
        double meanAspect = quads.Average(q =>
        {
            double top = Dist(q.Corners[0], q.Corners[1], sx, sy), bottom = Dist(q.Corners[3], q.Corners[2], sx, sy);
            double left = Dist(q.Corners[0], q.Corners[3], sx, sy), right = Dist(q.Corners[1], q.Corners[2], sx, sy);
            double hh = (left + right) / 2;
            return hh > 1e-6 ? (top + bottom) / 2 / hh : 1.0;
        });

        int span = quads[^1].FrameIndex - quads[0].FrameIndex + 1;
        double coverage = quads.Count / (double)Math.Max(1, span);
        double confidence = Math.Clamp(coverage * quads.Average(q => q.Confidence), 0, 1);

        return new VideoInsertRegionTrack(
            Id: string.Empty,
            ShotId: null,
            StartSec: Math.Round(quads[0].FrameIndex / fps, 4),
            EndSec: Math.Round((quads[^1].FrameIndex + 1) / fps, 4),
            Keyframes: keyframes,
            Confidence: Math.Round(confidence, 4),
            MeanAreaRatio: Math.Round(meanArea, 5),
            MeanAspectRatio: Math.Round(meanAspect, 3),
            MotionClass: ClassifyMotion(quads, fps, w, h),
            ColorName: "none",
            Tuning: tuning,
            Method: "feature",
            Label: label);

        static double Dist((double X, double Y) a, (double X, double Y) b, double sx, double sy) =>
            Math.Sqrt(Math.Pow((a.X - b.X) * sx, 2) + Math.Pow((a.Y - b.Y) * sy, 2));
    }

    /// <summary>3-frame centred average of each corner — the tracker's per-frame estimates carry sub-pixel jitter a corner pin would show as shimmer.</summary>
    public static List<TrackedQuad> SmoothCorners(List<TrackedQuad> quads)
    {
        if (quads.Count < 3)
            return quads;
        var output = new List<TrackedQuad>(quads.Count);
        for (int i = 0; i < quads.Count; i++)
        {
            int from = Math.Max(0, i - 1), to = Math.Min(quads.Count - 1, i + 1);
            var corners = new (double X, double Y)[4];
            for (int c = 0; c < 4; c++)
            {
                double x = 0, y = 0;
                for (int j = from; j <= to; j++)
                {
                    x += quads[j].Corners[c].X;
                    y += quads[j].Corners[c].Y;
                }

                corners[c] = (x / (to - from + 1), y / (to - from + 1));
            }

            output.Add(quads[i] with { Corners = corners });
        }

        return output;
    }

    private static string ClassifyMotion(List<TrackedQuad> quads, double fps, double w, double h) =>
        TrackMotion.Classify(quads.Count, fps, i => (quads[i].Corners.Average(c => c.X), quads[i].Corners.Average(c => c.Y)), w, h);
}
