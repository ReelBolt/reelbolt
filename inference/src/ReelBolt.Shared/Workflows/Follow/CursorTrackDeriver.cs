namespace ReelBolt.Shared.Workflows.Follow;

/// <summary>One frame's moving-blob candidates from the frame analysis (the small-window motion centroid); null/absent = none.</summary>
public sealed record CursorFrameSample(double TimeSec, double? X, double? Y);

/// <summary>
/// Derives a screen-recording cursor track from per-frame small-motion centroids (the frame analysis' motion windows). Pure.
/// A cursor is a small point that is present for most of a run and actually travels; anything else yields no track,
/// which means no cursor-follow motion.
/// </summary>
public static class CursorTrackDeriver
{
    public const int MinPresentSamples = 6;
    public const double MinPresentShare = 0.6;
    public const double MinTravel = 0.03;
    public const double MaxStep = 0.35;

    /// <summary>The cursor points, or an empty list when the samples do not look like a cursor.</summary>
    public static IReadOnlyList<VideoCursorPoint> Derive(IReadOnlyList<CursorFrameSample> samples)
    {
        if (samples is not { Count: > 0 })
            return [];
        var points = new List<VideoCursorPoint>();
        foreach (CursorFrameSample s in samples.OrderBy(s => s.TimeSec))
        {
            if (s.X is not { } x || s.Y is not { } y || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(s.TimeSec))
                continue;
            if (x < 0 || x > 1 || y < 0 || y > 1)
                continue;
            // A jump across the frame is a scene change or a window opening, not a pointer.
            if (points.Count > 0 && Math.Abs(points[^1].X - x) + Math.Abs(points[^1].Y - y) > MaxStep)
                continue;
            points.Add(new VideoCursorPoint(s.TimeSec, x, y));
        }

        if (points.Count < MinPresentSamples || (double)points.Count / samples.Count < MinPresentShare)
            return [];
        double travel = 0;
        for (int i = 1; i < points.Count; i++)
            travel += Math.Abs(points[i].X - points[i - 1].X) + Math.Abs(points[i].Y - points[i - 1].Y);
        return travel < MinTravel ? [] : points;
    }

    /// <summary>Follow samples (a small box around the pointer) for <see cref="SubjectCameraPath"/>.</summary>
    public static IReadOnlyList<SubjectSample> ToSubjectSamples(VideoCursorTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        const double side = 0.08;
        return (track.Points ?? [])
            .Select(p => new SubjectSample(p.TimeSec, Math.Clamp(p.X - side / 2, 0, 1 - side), Math.Clamp(p.Y - side / 2, 0, 1 - side), side, side, true))
            .ToList();
    }
}
