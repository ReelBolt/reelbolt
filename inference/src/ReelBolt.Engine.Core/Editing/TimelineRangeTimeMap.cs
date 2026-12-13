using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Editing;

/// <summary>
/// One stretch of a rendered timeline range that plays one clip at a constant rate. Frames of the range are counted from the
/// range's own start; <see cref="TimelineStartFrame"/> is the timeline frame the stretch begins at.
/// </summary>
/// <param name="RangeStartFrame">First frame of the stretch inside the rendered range (inclusive).</param>
/// <param name="RangeEndFrame">End frame of the stretch inside the rendered range (exclusive).</param>
/// <param name="TimelineStartFrame">The timeline frame <paramref name="RangeStartFrame"/> plays.</param>
/// <param name="ClipId">The real timeline clip on screen: for a stretch of a speed-ramped, compound or multicam clip, the clip the document holds.</param>
/// <param name="AssetRef">The asset the clip reads.</param>
/// <param name="SourceStartSec">The source time the stretch starts at, in seconds of the asset.</param>
/// <param name="Rate">The playback rate the render applies to the clip.</param>
/// <param name="Reverse">The clip plays backwards: source time falls as the range advances. Omitted when false.</param>
/// <param name="Hold">The clip holds one source frame. Omitted when false.</param>
/// <param name="PieceId">The id the renderer plans the stretch under when it differs from <paramref name="ClipId"/> (a ramp piece, a clip expanded from a compound or multicam clip). Omitted when equal.</param>
public sealed record TimelineTimeMapSegment(
    long RangeStartFrame,
    long RangeEndFrame,
    long TimelineStartFrame,
    Guid ClipId,
    AssetRef AssetRef,
    double SourceStartSec,
    double Rate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Reverse = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Hold = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? PieceId = null);

/// <summary>Where a time inside a rendered range lands on the timeline.</summary>
/// <param name="TimelineFrame">The timeline frame playing at that time.</param>
/// <param name="TimelineSec">The same position in seconds of the timeline.</param>
/// <param name="ClipId">The clip on screen, or null in a gap.</param>
/// <param name="AssetRef">The clip's asset, or null in a gap.</param>
/// <param name="SourceSec">The source time of the clip at that moment, or null in a gap.</param>
public sealed record TimelineTimeMapPoint(long TimelineFrame, double TimelineSec, Guid? ClipId, AssetRef? AssetRef, double? SourceSec);

/// <summary>
/// The map from a rendered timeline range back to the timeline (docs/design/apps-on-timeline.md): every analysed second of the
/// range file lands on a timeline frame, a clip and a source time, so an id found by an analysis can be put back on the timeline.
/// Pure data: no I/O, deterministic for one document revision and range.
/// </summary>
/// <param name="Version">The shape version, 1.</param>
/// <param name="Fps">The timeline's frame rate.</param>
/// <param name="InFrame">First timeline frame of the range (inclusive).</param>
/// <param name="OutFrame">End timeline frame of the range (exclusive).</param>
/// <param name="Segments">The stretches in range order; where stretches overlap (several video tracks) the later one is on top.</param>
public sealed record TimelineTimeMap(int Version, double Fps, long InFrame, long OutFrame, IReadOnlyList<TimelineTimeMapSegment> Segments)
{
    /// <summary>The shape version this code writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>A time within half a millisecond below a frame boundary is on that frame: a time rounded to the millisecond or computed as frame over rate must not land a frame early.</summary>
    public const double FrameToleranceSec = 0.0005 + 1e-9;

    /// <summary>The length of the range in frames.</summary>
    [JsonIgnore]
    public long RangeFrames => OutFrame - InFrame;

    /// <summary>
    /// Maps a time in the rendered range file (seconds from its start) to the timeline: the frame, and the topmost clip and its
    /// source time when one plays there. Null when the time lies outside the range.
    /// </summary>
    public TimelineTimeMapPoint? MapRangeSecToTimeline(double rangeSec)
    {
        if (double.IsNaN(rangeSec) || double.IsInfinity(rangeSec) || rangeSec < 0 || Fps <= 0)
            return null;

        double rangeFrame = rangeSec * Fps;
        long wholeFrame = (long)Math.Floor(rangeFrame + FrameToleranceSec * Fps);
        if (wholeFrame >= RangeFrames)
            return null;
        rangeFrame = Math.Max(rangeFrame, wholeFrame);
        TimelineTimeMapSegment? hit = null;
        for (int i = Segments.Count - 1; i >= 0; i--)
        {
            TimelineTimeMapSegment candidate = Segments[i];
            if (wholeFrame >= candidate.RangeStartFrame && wholeFrame < candidate.RangeEndFrame)
            {
                hit = candidate;
                break;
            }
        }

        double timelineFrame = InFrame + rangeFrame;
        long frame = InFrame + wholeFrame;
        if (hit is null)
            return new TimelineTimeMapPoint(frame, timelineFrame / Fps, null, null, null);

        double intoSegment = rangeFrame - hit.RangeStartFrame;
        double sourceSec = hit.Hold
            ? hit.SourceStartSec
            : hit.SourceStartSec + (hit.Reverse ? -1 : 1) * intoSegment * hit.Rate / Fps;
        return new TimelineTimeMapPoint(frame, timelineFrame / Fps, hit.ClipId, hit.AssetRef, Math.Max(0, sourceSec));
    }
}
