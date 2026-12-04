using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// Where one source clip's own picture actually lands on the canonical output canvas, in
/// pixels. A tracked quad's corners are normalized to its OWN source frame, so turning them
/// into canvas pixels means going through whatever geometry the encode applied to that source.
///
/// <para>
/// On the single-source path that is the identity — the canvas IS the source. On the segmented
/// path with more than one distinct clip, every span is normalized with
/// <c>scale=cw:ch:force_original_aspect_ratio=decrease, pad=cw:ch:(ow-iw)/2:(oh-ih)/2</c>, so a
/// clip whose aspect differs from the canvas is letterboxed or pillarboxed and occupies only
/// part of it. Multiplying normalized corners straight by the canvas dimensions then places
/// the insert far outside the plate — confirmed on a real three-source compile, where a
/// 1080x1920 phone clip pillarboxed into a 1920x1080 canvas had its insert drawn roughly three
/// times too wide and spilling across the whole frame.
/// </para>
/// </summary>
internal readonly record struct SourceCanvasFit(double OffsetX, double OffsetY, double Width, double Height)
{
    public static SourceCanvasFit Identity(VideoAnalysisMedia canvas) =>
        new(0, 0, Math.Max(2, canvas.Width), Math.Max(2, canvas.Height));

    /// <summary>
    /// Keyframed reframing / the subject safe area (docs/video-editing.md "Keyframed
    /// reframing"): the part of this clip's fit that varies over its own time. Null — every
    /// compile without either — leaves the fit static, exactly as before.
    /// </summary>
    public ReframeFitTimeline? Timeline { get; init; }

    /// <summary>
    /// QA-P1-13: the source seconds at which <see cref="Timeline"/> changes shape — the clip's own
    /// reframe boundaries and keyframe times. The tracked-insert and censor keyframe series are
    /// sampled AT these moments (as well as at the tracker's own keyframes) so the ffmpeg
    /// <c>perspective</c> expressions, which interpolate linearly between keyframes, land on the
    /// knots of the time-varying fit: without them a <c>Hold</c> cut is smeared across the hold
    /// and a one-keyframe track never moves at all. Null/empty (every compile with no reframe)
    /// leaves the sample set exactly as it was.
    /// </summary>
    public IReadOnlyList<double>? ReframeBreakpoints { get; init; }

    /// <summary>The fit at <paramref name="sourceSec"/> of this clip — itself when nothing varies.</summary>
    public SourceCanvasFit At(double sourceSec) => Timeline is null ? this : Timeline.Apply(this, sourceSec);

    /// <summary>
    /// Mirrors ffmpeg's own <c>force_original_aspect_ratio=decrease</c> + centered <c>pad</c>
    /// arithmetic — or, with <paramref name="cover"/>, <c>force_original_aspect_ratio=increase</c>
    /// + centered <c>crop</c> (OutputFit=Crop), where the picture overflows the canvas and the
    /// offsets go negative: a corner that lands outside the canvas was cropped away. Degenerate/
    /// unknown source dimensions fall back to the identity fit, which is exactly the
    /// pre-existing behavior.
    /// </summary>
    public static SourceCanvasFit For(
        VideoAnalysisMedia source, VideoAnalysisMedia canvas, bool cover = false, CropFocus? focus = null)
    {
        if (source.Width <= 0 || source.Height <= 0)
            return Identity(canvas);

        ReelBolt.Shared.Editing.CanvasFitRect rect = ReelBolt.Shared.Editing.CanvasFitGeometry.For(
            source.Width, source.Height, canvas.Width, canvas.Height, cover,
            focus?.X, focus?.Y, focus is { Pad: true });
        return new SourceCanvasFit(rect.OffsetX, rect.OffsetY, rect.Width, rect.Height);
    }
}
