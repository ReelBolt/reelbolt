using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video;

/// <summary>
/// The author-facing knobs of the tracked-screen-insert chroma pass, in the same terms as
/// <c>VideoAnalyzeStepConfig</c>. Every clamp the hosted executor applies lives in
/// <see cref="ChromaInsertRegions.Track"/>, so the workflow step and the engine binary's
/// <c>analysis.run</c> pass compute the very same tracks from the same footage and seed.
/// </summary>
public sealed record ChromaInsertRegionOptions(
    string ColorName = "green",
    double MinAreaRatio = 0.004,
    double MinTrackSeconds = 1.0,
    int MaxRegions = 8,
    int MaxPlatesPerFrame = 1,
    bool MeasureCurvature = true,
    bool SolveChromaKey = true,
    int GridWidth = 0,
    int GridHeight = 0,
    double SampleFps = 0,
    int MaxSampleFrames = 3000);

/// <summary>How one source will be sampled for the chroma pass: grid, rate and frame cap.</summary>
public sealed record ChromaSamplingPlan(int GridWidth, int GridHeight, double SampleFps, int MaxSampleFrames);

/// <summary>
/// The provider-free half of tracked screen inserts: the sampling plan, one frame-grid sample, and
/// the one call into <see cref="ChromaQuadTracker"/>. <c>VideoAnalyzeStepExecutor</c> (through its
/// cache-aware grid pass) and the engine host's seeded <c>analysis.run</c> chroma pass call the same
/// methods, so the seeded answer cannot drift from the hosted analysis. Ids are the tracker's own
/// (<c>r0</c>, <c>r1</c>, …); <c>ShotId</c> is resolved by whoever holds the shot list, exactly as the
/// hosted executor does after this call.
/// </summary>
public static class ChromaInsertRegions
{
    /// <summary>Grid dimensions for a source, honouring an explicit author pair (see <c>ChromaQuadTracker.DeriveGridSize</c>).</summary>
    public static (int Width, int Height) GridSize(int sourceWidth, int sourceHeight, int configuredWidth, int configuredHeight) =>
        ChromaQuadTracker.DeriveGridSize(sourceWidth, sourceHeight, configuredWidth, configuredHeight);

    /// <summary>The frame cap the sampler must enforce for a grid of this size.</summary>
    public static int FrameCap(int gridWidth, int gridHeight, int maxSampleFrames) =>
        ChromaQuadTracker.SampleFrameCap(gridWidth, gridHeight, maxSampleFrames);

    /// <summary>The pass's sample rate: the author override, else the source rate or an exact divisor of it.</summary>
    public static double SampleFps(double configuredFps, double sourceFps, double durationSec, int gridWidth, int gridHeight, int maxFrames) =>
        ChromaQuadTracker.ResolveSampleFps(configuredFps, sourceFps, durationSec, gridWidth, gridHeight, maxFrames);

    /// <summary>The grid, rate and frame cap one source is sampled at.</summary>
    public static ChromaSamplingPlan Plan(MediaProbeResult probe, ChromaInsertRegionOptions options)
    {
        (int gridWidth, int gridHeight) = GridSize(probe.Width, probe.Height, options.GridWidth, options.GridHeight);
        int cap = FrameCap(gridWidth, gridHeight, options.MaxSampleFrames);
        double sourceFps = probe.FpsDen > 0 ? probe.FpsNum / (double)probe.FpsDen : 0;
        double fps = SampleFps(options.SampleFps, sourceFps, probe.DurationSec, gridWidth, gridHeight, cap);
        return new ChromaSamplingPlan(gridWidth, gridHeight, fps, cap);
    }

    /// <summary>
    /// Runs the pass: plan the sample, take it, then track. <paramref name="sample"/> is the storage
    /// seam — the hosted executor supplies its cache-aware grid pass, the engine binary samples the
    /// file directly.
    /// </summary>
    public static async Task<IReadOnlyList<VideoInsertRegionTrack>> RunAsync(
        MediaProbeResult probe,
        ChromaInsertRegionOptions options,
        Func<ChromaSamplingPlan, Task<FrameGridResult>> sample,
        CancellationToken cancellationToken)
    {
        ChromaSamplingPlan plan = Plan(probe, options);
        FrameGridResult grid = await sample(plan).ConfigureAwait(false);
        return grid.FrameCount <= 0
            ? Array.Empty<VideoInsertRegionTrack>()
            : Track(grid, options, probe.Width, probe.Height);
    }

    /// <summary>
    /// Tracks the configured chroma plate through one sampled grid. The clamps mirror the values
    /// <c>VideoAnalyzeStepExecutor</c> has always applied; <paramref name="sourceWidth"/>/
    /// <paramref name="sourceHeight"/> are the source's real dimensions, used only for physical
    /// distance measurements (never the grid's).
    /// </summary>
    public static IReadOnlyList<VideoInsertRegionTrack> Track(
        FrameGridResult grid, ChromaInsertRegionOptions options, int sourceWidth, int sourceHeight) =>
        ChromaQuadTracker.Track(
            grid.PixelData,
            grid.FrameCount,
            grid.GridWidth,
            grid.GridHeight,
            grid.EffectiveFps,
            new ChromaQuadTracker.Options(
                ColorName: options.ColorName,
                MinAreaRatio: Math.Clamp(options.MinAreaRatio, 0.0001, 0.9),
                MinTrackSeconds: Math.Max(0.1, options.MinTrackSeconds),
                MaxRegions: Math.Clamp(options.MaxRegions, 0, 32),
                MaxPlatesPerFrame: Math.Clamp(options.MaxPlatesPerFrame, 1, 16),
                MeasureCurvature: options.MeasureCurvature,
                SolveChromaKey: options.SolveChromaKey),
            sourceWidth,
            sourceHeight);
}
