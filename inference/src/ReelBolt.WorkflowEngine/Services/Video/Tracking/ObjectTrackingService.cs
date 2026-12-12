using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Services.Video.Tracking;

/// <summary>What one source's object-tracking pass produced, plus what it cost and what degraded.</summary>
public sealed record ObjectTrackingResult(
    IReadOnlyList<VideoInsertRegionTrack> Tracks,
    int SeedCount,
    int VisionCalls,
    bool Degraded,
    string? DegradedReason);

/// <summary>Runs <see cref="VideoAnalyzeStepConfig.TrackObjects"/> for one source.</summary>
public interface IObjectTrackingService
{
    Task<ObjectTrackingResult> TrackAsync(
        string localVideoPath,
        VideoScratchSpace scratch,
        int sourceWidth,
        int sourceHeight,
        double durationSec,
        VideoAnalyzeStepConfig config,
        Func<string, Task> reportProgress,
        CancellationToken ct);
}

/// <summary>
/// Finds and follows the configured objects through one source: samples grayscale frames, turns
/// every target into SEEDS (a region the author placed, or boxes a vision model found on frames
/// sampled across the clip, each refined on a zoomed crop), and hands each seed not already
/// covered by an earlier track to <see cref="PlanarTracker"/>, tuned per label by
/// <see cref="PlanarTrackerTuner"/>. See docs/video-editing.md "Tracking objects".
/// </summary>
public sealed class ObjectTrackingService : IObjectTrackingService
{
    /// <summary>Overlap (IoU of bounding boxes) above which a new seed is the same object an existing track already follows.</summary>
    internal const double SameObjectIou = FeatureTracking.SameObjectIou;
    private const int LocatorImageWidth = 1280;
    private const int RefineImageWidth = 768;

    private readonly IFrameGridSampler _sampler;
    private readonly IKeyframeExtractor _keyframes;
    private readonly IObjectLocator? _locator;
    private readonly IInferenceProviderResolver? _providers;
    private readonly ILogger<ObjectTrackingService> _logger;

    public ObjectTrackingService(
        IFrameGridSampler sampler,
        IKeyframeExtractor keyframes,
        IObjectLocator locator,
        IInferenceProviderResolver providers,
        ILogger<ObjectTrackingService> logger)
    {
        _sampler = sampler;
        _keyframes = keyframes;
        _locator = locator;
        _providers = providers;
        _logger = logger;
    }

    /// <summary>
    /// A placed-targets-only service: every target carries its own region, so the Vision provider
    /// (and the keyframe extractor) is never consulted. The engine binary's seeded feature pass
    /// uses this so it stays provider-free by construction; a target without a region degrades
    /// with the ordinary "no Vision provider" reason instead of failing.
    /// </summary>
    public ObjectTrackingService(IFrameGridSampler sampler, IKeyframeExtractor keyframes, ILogger<ObjectTrackingService> logger)
    {
        _sampler = sampler;
        _keyframes = keyframes;
        _logger = logger;
    }

    private sealed record Seed(string Label, int Frame, (double X, double Y)[] Corners, string Origin);

    public async Task<ObjectTrackingResult> TrackAsync(
        string localVideoPath,
        VideoScratchSpace scratch,
        int sourceWidth,
        int sourceHeight,
        double durationSec,
        VideoAnalyzeStepConfig config,
        Func<string, Task> reportProgress,
        CancellationToken ct)
    {
        // Only Feature targets belong to this pass. A segmentation target is a hosted model call with its
        // own mask artifact (SegmentationTrackingService): following it with the planar tracker would
        // publish an insert region where the author asked for a prompted mask.
        IReadOnlyList<ObjectTrackTarget> targets = (config.TrackObjects ?? [])
            .Where(t => !string.IsNullOrWhiteSpace(t.Label) && t.Method == ObjectTrackMethod.Feature)
            .ToList();
        if (targets.Count == 0 || sourceWidth <= 0 || sourceHeight <= 0)
            return new ObjectTrackingResult([], 0, 0, false, null);

        (int w, int h) = TrackingSize(sourceWidth, sourceHeight, config.ObjectTrackMaxSide);
        double fps = Math.Clamp(config.ObjectTrackSampleFps, 2, 30);

        await reportProgress("Sampling frames for object tracking");
        // Frames are held in one buffer: cap them by bytes, not just count, so a long clip at a
        // high tracking resolution lowers the sample rate instead of overflowing the 2 GB array
        // limit (3000 frames at 1280x720 is 2.8 GB) — which would degrade, and then fail every
        // censor compile behind it.
        int maxFrames = FeatureTracking.MaxFrames(w, h);
        FrameGridResult grid = await _sampler.SampleGrayAsync(localVideoPath, scratch, fps, w, h, durationSec, maxFrames, ct);
        var frames = new GrayFrames(grid.PixelData, grid.GridWidth, grid.GridHeight, grid.FrameCount, grid.EffectiveFps);
        if (frames.Count == 0)
            return new ObjectTrackingResult([], 0, 0, true, "no frames could be sampled");

        var seeds = new List<Seed>();
        int visionCalls = 0;
        // The frame pass stops at a fixed number of frames whatever the file says about its own length. A file with
        // no length, or one longer than its header says, fills that cap before its end: every track then stops there
        // while the video plays on. That is not a clean run for a censor pass, so it is said.
        bool degraded = SamplingStoppedEarly(frames.Count, maxFrames);
        string? degradedReason = degraded ? SamplingStoppedEarlyReason : null;
        if (degraded)
        {
            _logger.LogWarning(
                "Object tracking read {Frames} frames, the most it reads (declared duration {DurationSec}s); tracks may stop before the video ends.",
                frames.Count, durationSec);
        }

        // Placed targets: exactly where the author put them.
        foreach (ObjectTrackTarget t in targets.Where(t => t.Region is not null))
        {
            int frame = Math.Clamp((int)Math.Round((t.AtSec ?? 0) * frames.Fps), 0, frames.Count - 1);
            VideoInsertSurfaceQuad r = t.Region!;
            seeds.Add(new Seed(t.Label.Trim(), frame,
                [(r.X0 * w, r.Y0 * h), (r.X1 * w, r.Y1 * h), (r.X3 * w, r.Y3 * h), (r.X2 * w, r.Y2 * h)],
                "placed"));
        }

        // Found targets: the vision provider looks on frames spread across the clip.
        List<ObjectTrackTarget> found = targets.Where(t => t.Region is null).ToList();
        if (found.Count > 0)
        {
            ResolvedInferenceProvider? vision = _providers is null ? null : await _providers.ResolveVisionAsync(config.ObjectVisionProviderId, ct);
            if (vision is null)
            {
                degraded = true;
                degradedReason ??= NoVisionProviderReason;
            }
            else
            {
                IReadOnlyList<double> times = DetectionTimes(frames.Count / frames.Fps,
                    Math.Clamp(config.ObjectDetectEverySec, 0.25, 30), Math.Clamp(config.MaxObjectDetectFrames, 1, 60));
                foreach (ObjectTrackTarget target in found)
                {
                    string label = target.Label.Trim();
                    foreach (double at in times)
                    {
                        ct.ThrowIfCancellationRequested();
                        await reportProgress($"Looking for \"{VisionObjectLocator.Sanitize(label)}\" at {at:0.0}s");
                        try
                        {
                            (IReadOnlyList<LocatedBox> boxes, int calls) = await LocateRefinedAsync(
                                vision, localVideoPath, scratch, at, label, ct);
                            visionCalls += calls;
                            int frame = Math.Clamp((int)Math.Round(at * frames.Fps), 0, frames.Count - 1);
                            foreach (LocatedBox b in boxes)
                            {
                                seeds.Add(new Seed(label, frame,
                                    [(b.X0 * w, b.Y0 * h), (b.X1 * w, b.Y0 * h), (b.X1 * w, b.Y1 * h), (b.X0 * w, b.Y1 * h)],
                                    "found"));
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Object locator failed for '{Label}' at {At}s; continuing.", label, at);
                            degraded = true;
                            degradedReason ??= VisionLookupFailedReason;
                        }
                    }
                }
            }
        }

        // Track every seed no earlier track already covers.
        var runs = new List<(string Label, List<TrackedQuad> Quads, VideoInsertTrackTuning Tuning)>();
        var tunedByLabel = new Dictionary<string, (PlanarTrackerOptions Options, VideoInsertTrackTuning Tuning)>(StringComparer.OrdinalIgnoreCase);
        int maxTracks = Math.Clamp(config.MaxObjectTracks, 0, 64);
        int untracked = 0;
        foreach (Seed seed in seeds.OrderBy(s => s.Origin == "placed" ? 0 : 1).ThenBy(s => s.Frame))
        {
            if (runs.Any(r => string.Equals(r.Label, seed.Label, StringComparison.OrdinalIgnoreCase) && Covers(r.Quads, seed)))
                continue;
            if (runs.Count >= maxTracks)
            {
                // A sighting nothing follows is not a detail for a censor pass: report it, so the
                // compile refuses to publish rather than leave that object visible.
                untracked++;
                continue;
            }

            ct.ThrowIfCancellationRequested();
            await reportProgress($"Tracking \"{VisionObjectLocator.Sanitize(seed.Label)}\" from {seed.Frame / frames.Fps:0.0}s");
            if (!tunedByLabel.TryGetValue(seed.Label, out var tuned))
            {
                tuned = PlanarTrackerTuner.Tune(frames, seed.Frame, seed.Corners, new PlanarTrackerOptions());
                tunedByLabel[seed.Label] = tuned;
            }

            List<TrackedQuad> quads = PlanarTracker.Track(frames, seed.Frame, seed.Corners, tuned.Options);
            runs.Add((seed.Label, quads, tuned.Tuning));
        }

        var tracks = runs
            .Select(r => ToTrack(r.Label, r.Quads, r.Tuning, frames, sourceWidth, sourceHeight))
            .Where(t => t is not null)
            .Select(t => t!)
            .OrderBy(t => t.StartSec)
            .ToList();

        if (untracked > 0)
        {
            degraded = true;
            degradedReason ??= TrackLimitReason(untracked, maxTracks);
        }

        return new ObjectTrackingResult(tracks, seeds.Count, visionCalls, degraded, degradedReason);
    }

    internal const string SamplingStoppedEarlyReason = FeatureTracking.SamplingStoppedEarlyReason;

    internal const string NoVisionProviderReason = "no Vision provider is configured to find labelled objects";

    internal const string VisionLookupFailedReason = "a vision lookup failed";

    /// <summary>The fixed part of <see cref="TrackLimitReason"/>: how a recorded reason is known to be that one.</summary>
    private const string TrackLimitReasonMark = FeatureTracking.TrackLimitReasonMark;

    internal static string TrackLimitReason(int untracked, int maxTracks) =>
        FeatureTracking.TrackLimitReason(untracked, maxTracks);

    /// <summary>
    /// What to do about a recorded reason, as the last sentence of a refusal that names it. A reason a new run of the
    /// same analysis cannot change (the track limit, a file whose length is wrong) says its own next step; a reason
    /// about the Vision provider (or none recorded) points there; anything else may pass on its own.
    /// </summary>
    internal static string NextStepFor(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return FixVisionNextStep;
        return reason switch
        {
            NoVisionProviderReason or VisionLookupFailedReason => FixVisionNextStep,
            SamplingStoppedEarlyReason =>
                "save the video again as a new file so its length is right, upload that file, and run the analysis on it. Running the same file again gives the same result.",
            _ when reason.Contains(TrackLimitReasonMark, StringComparison.Ordinal) =>
                "raise MaxObjectTracks on the analyze step, or track fewer objects, and run again. Running it unchanged gives the same result.",
            _ => "run the analysis again once that is settled."
        };
    }

    private const string FixVisionNextStep = "fix the Vision provider and run again.";

    /// <summary>
    /// True when the gray pass returned as many frames as it may write (<see cref="FfmpegFrameGridSampler.PlanMaxGrayFrames"/>):
    /// an honest file asked for <paramref name="maxSampleFrames"/> stays below that, so a full buffer means frames were left unread.
    /// </summary>
    internal static bool SamplingStoppedEarly(int frameCount, int maxSampleFrames) =>
        FeatureTracking.SamplingStoppedEarly(frameCount, maxSampleFrames);

    /// <summary>
    /// Coarse boxes on the whole frame, then each refined on a zoomed crop around it — vision
    /// models place boxes loosely on a full frame and much more tightly when the object fills the
    /// image. A refinement that finds nothing near the crop's centre keeps the coarse box.
    /// </summary>
    private async Task<(IReadOnlyList<LocatedBox> Boxes, int Calls)> LocateRefinedAsync(
        ResolvedInferenceProvider vision, string video, VideoScratchSpace scratch, double at, string label, CancellationToken ct)
    {
        string full = scratch.GetPath($"locate-{Guid.NewGuid():N}.jpg");
        await _keyframes.ExtractKeyframeAsync(video, full, at, LocatorImageWidth, ct);
        IObjectLocator locator = _locator ?? throw new InvalidOperationException("Object location needs a vision locator; this service was built for placed targets only.");
        IReadOnlyList<LocatedBox> coarse = await locator.LocateAsync(vision, full, label, ct);
        int calls = 1;

        var refined = new List<LocatedBox>(coarse.Count);
        foreach (LocatedBox box in coarse)
        {
            LocatedBox crop = CropAround(box);
            string zoom = scratch.GetPath($"locate-zoom-{Guid.NewGuid():N}.jpg");
            try
            {
                await _keyframes.ExtractCroppedKeyframeAsync(video, zoom, at, crop.X0, crop.Y0, crop.Width, crop.Height, RefineImageWidth, ct);
                IReadOnlyList<LocatedBox> inner = await locator.LocateAsync(vision, zoom, label, ct);
                calls++;
                LocatedBox? best = inner
                    .OrderBy(b => Math.Pow((b.X0 + b.X1) / 2 - 0.5, 2) + Math.Pow((b.Y0 + b.Y1) / 2 - 0.5, 2))
                    .Cast<LocatedBox?>()
                    .FirstOrDefault();
                refined.Add(best is { } b2
                    ? new LocatedBox(
                        crop.X0 + b2.X0 * crop.Width, crop.Y0 + b2.Y0 * crop.Height,
                        crop.X0 + b2.X1 * crop.Width, crop.Y0 + b2.Y1 * crop.Height)
                    : box);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Zoomed refinement failed; keeping the coarse box.");
                refined.Add(box);
            }
        }

        return (refined, calls);
    }

    /// <summary>The box grown to 2.5x (at least 12% of the frame each way), centred, clamped into the frame.</summary>
    internal static LocatedBox CropAround(LocatedBox box)
    {
        double cw = Math.Min(1, Math.Max(0.12, box.Width * 2.5));
        double ch = Math.Min(1, Math.Max(0.12, box.Height * 2.5));
        double cx = Math.Clamp((box.X0 + box.X1) / 2 - cw / 2, 0, 1 - cw);
        double cy = Math.Clamp((box.Y0 + box.Y1) / 2 - ch / 2, 0, 1 - ch);
        return new LocatedBox(cx, cy, cx + cw, cy + ch);
    }

    /// <summary>0, then every <paramref name="everySec"/>, capped at <paramref name="max"/> lookups spread over the whole clip.</summary>
    internal static IReadOnlyList<double> DetectionTimes(double durationSec, double everySec, int max) =>
        FeatureTracking.DetectionTimes(durationSec, everySec, max);

    /// <summary>
    /// Does an existing track already follow this seed's object at the seed's frame? Overlap, OR
    /// the seed's centre inside the track's quad grown by half: a vision box is often looser or a
    /// little offset compared with the tracked quad of the same plate, and IoU alone let the same
    /// plate start a second and third track — on a real clip those duplicates used up the track
    /// cap and a plate that reappeared later went untracked.
    /// </summary>
    private static bool Covers(List<TrackedQuad> quads, Seed seed) =>
        FeatureTracking.Covers(quads, seed.Frame, seed.Corners);

    internal static double Iou((double X, double Y)[] a, (double X, double Y)[] b) =>
        FeatureTracking.Iou(a, b);

    /// <summary>Tracking resolution: the source scaled so its longest side is at most <paramref name="maxSide"/>, even dimensions.</summary>
    internal static (int Width, int Height) TrackingSize(int sourceWidth, int sourceHeight, int maxSide) =>
        FeatureTracking.TrackingSize(sourceWidth, sourceHeight, maxSide);

    /// <summary>One tracker run as an insert-region track, coordinates normalized to the frame.</summary>
    internal static VideoInsertRegionTrack? ToTrack(
        string label, List<TrackedQuad> quads, VideoInsertTrackTuning tuning, GrayFrames frames, int sourceWidth, int sourceHeight) =>
        FeatureTracking.ToTrack(label, quads, tuning, frames, sourceWidth, sourceHeight);
}
