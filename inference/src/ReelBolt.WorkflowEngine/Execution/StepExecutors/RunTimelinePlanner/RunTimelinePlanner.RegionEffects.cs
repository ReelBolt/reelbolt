using ReelBolt.WorkflowEngine.Services.Voiceover;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Amazon.S3;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReelBolt.Shared;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Data.OutputSchemas;
using ReelBolt.Shared.Inference;
using ReelBolt.Shared.Metering;
using ReelBolt.Shared.Moderation;
using ReelBolt.Shared.Storage;
using ReelBolt.Shared.Styles;
using ReelBolt.Shared.Tenancy;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Data;
using ReelBolt.WorkflowEngine.Execution.Caching;
using ReelBolt.WorkflowEngine.Services.Compute;
using ReelBolt.WorkflowEngine.Services.DesignSystems;
using ReelBolt.WorkflowEngine.Services.Segmentation;
using ReelBolt.WorkflowEngine.Services.Storage;
using ReelBolt.WorkflowEngine.Services.Briefs;
using ReelBolt.WorkflowEngine.Services.Styles;
using HdrToneMap = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.HdrToneMap;
using ReelBolt.WorkflowEngine.Services.Video;
using ReelBolt.WorkflowEngine.Services.Video.Dynamics;
using ReelBolt.WorkflowEngine.Services.Video.Timeline;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Anchors;
using ReelBolt.WorkflowEngine.Services.Video.Timeline.Translators;
using ReelBolt.Shared.Editing.Color;
using ReelBolt.Shared.Editing.Silence;
using CameraProfileStage = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.CameraProfileStage;
using FfmpegCameraProfileCapability = ReelBolt.WorkflowEngine.Services.Video.TimelineRender.FfmpegCameraProfileCapability;
using TimelinePrimitives = ReelBolt.Shared.Editing.TimelinePrimitives;

namespace ReelBolt.WorkflowEngine.Execution.StepExecutors;

public partial class RunTimelinePlanner
{
    /// <summary>Keyframe cap for one censor window's perspective expressions — higher than an insert's, since a fast-moving plate must not slip out from under its mask between keyframes.</summary>
    private const int MaxCensorKeyframes = 240;

    /// <summary>
    /// Every feature-tracked region whose label is in <see cref="RunTimelineStepConfig.CensorLabels"/>,
    /// mapped into EVERY output stretch its (held) source window survives into, with its quad grown
    /// by <see cref="RunTimelineStepConfig.CensorPadding"/>. Confidence is deliberately not a gate.
    /// </summary>
    internal static (List<ResolvedCensorRegion> Regions, JsonObject Node) ResolveCensorRegions(
        RunTimelineStepConfig config, VideoAnalysisArtifact artifact, OutputTimeline timeline,
        VideoAnalysisMedia canonicalMedia, bool sourcesNormalizedToCanvas, bool coverFit = false,
        IReadOnlyDictionary<int, CropFocus>? cropFocus = null,
        Func<int, ReframeFitTimeline?>? fitTimeline = null)
    {
        var labels = (config.CensorLabels ?? [])
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l.Trim())
            .ToList();
        bool all = labels.Contains("*");
        double padding = Math.Clamp(config.CensorPadding, 0, 1);
        double hold = Math.Clamp(config.CensorHoldSec, 0, 3);
        int fpsNum = canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30;
        int fpsDen = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1;

        var regions = new List<ResolvedCensorRegion>();
        var matchedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (VideoInsertRegionTrack track in artifact.InsertRegions ?? [])
        {
            if (track.Method != "feature" || track.Keyframes is not { Count: > 0 })
                continue;
            string? match = labels.FirstOrDefault(l => l != "*" && string.Equals(l, track.Label, StringComparison.OrdinalIgnoreCase));
            if (match is null && !all)
                continue;
            if (match is not null)
                matchedLabels.Add(match);
            if (all)
                matchedLabels.Add("*");

            VideoInsertRegionTrack held = HoldTrackEnds(track, hold);
            SourceCanvasFit fit = SourceCanvasFit.Identity(canonicalMedia);
            if (sourcesNormalizedToCanvas)
            {
                VideoAnalysisMedia? media = (artifact.Sources ?? []).FirstOrDefault(s => s.SourceIndex == track.SourceIndex)?.Media;
                if (media is not null)
                    fit = SourceCanvasFit.For(media, canonicalMedia, coverFit, cropFocus?.GetValueOrDefault(track.SourceIndex));
            }

            fit = fit with
            {
                Timeline = fitTimeline?.Invoke(track.SourceIndex),
                ReframeBreakpoints = ScreenInsertResolver.ReframeBreakpointsFor(config, track.SourceIndex)
            };

            foreach ((double start, double end) in timeline.MapWindowToOutputAll(held.StartSec, held.EndSec, track.SourceIndex))
            {
                IReadOnlyList<InsertQuadFrame> keyframes = ScreenInsertResolver.BuildInsertKeyframes(
                    held, timeline, canonicalMedia, (start, end), MaxCensorKeyframes, 0, fit);
                if (keyframes.Count > 0)
                    regions.Add(new ResolvedCensorRegion(track.Id, track.Label, start, end, keyframes, fpsNum, fpsDen, padding, track.SourceIndex));
            }
        }

        var node = new JsonObject
        {
            ["enabled"] = true,
            ["applied"] = regions.Count > 0,
            ["style"] = config.CensorStyle.ToString(),
            ["regions"] = new JsonArray(regions.Select(r => (JsonNode)new JsonObject
            {
                ["regionId"] = r.RegionId,
                ["label"] = r.Label,
                ["outputStartSec"] = Math.Round(r.OutputStartSec, 3),
                ["outputEndSec"] = Math.Round(r.OutputEndSec, 3)
            }).ToArray()),
            ["unmatchedLabels"] = new JsonArray(labels
                .Where(l => !matchedLabels.Contains(l))
                .Select(l => (JsonNode)JsonValue.Create(l)!)
                .ToArray())
        };
        return (regions, node);
    }

    /// <summary>The track with its first and last positions repeated <paramref name="hold"/> seconds outward.</summary>
    internal static VideoInsertRegionTrack HoldTrackEnds(VideoInsertRegionTrack track, double hold)
    {
        if (hold <= 0 || track.Keyframes.Count == 0)
            return track;
        VideoInsertQuadKeyframe first = track.Keyframes[0], last = track.Keyframes[^1];
        double start = Math.Max(0, track.StartSec - hold);
        double end = track.EndSec + hold;
        var keyframes = new List<VideoInsertQuadKeyframe>(track.Keyframes.Count + 2);
        if (first.TimeSec > start)
            keyframes.Add(first with { TimeSec = start });
        keyframes.AddRange(track.Keyframes);
        keyframes.Add(last with { TimeSec = end });
        return track with { StartSec = start, EndSec = end, Keyframes = keyframes };
    }

    // =============================================================================================
    // Prompted region effects (initiative "prompted region effects", plan §5): "apply effect E to
    // object P", where P is a segmentation track from the analyze step and E is a closed enum.
    // Resolution fails CLOSED (a mask that is not the one the artifact recorded is never applied),
    // the mask is downloaded and hash-verified once per track, and rendering is a pure first-party
    // ffmpeg graph (RegionEffectFilterBuilder) — the prompt never reaches an argv.
    // =============================================================================================

    /// <summary>
    /// The HARD config refusals of <see cref="RunTimelineStepConfig.RegionEffects"/>, checked before
    /// any resolution work. Delegates to <see cref="RegionEffectRules.Validate"/> — the SAME rules the
    /// API's save path uses — so a stored config and a compiled one can never disagree about what is
    /// valid, and the refusal carries the shared validator's own specific message. Returns null when
    /// the config is usable. Internal so a unit test can pin the refusals without a compile context.
    /// </summary>
    internal static (string Code, string Message)? ValidateRegionEffects(RunTimelineStepConfig config)
    {
        IReadOnlyList<RegionEffectViolation> violations =
            RegionEffectRules.Validate(config.RegionEffects, config.Mode);
        if (violations.Count == 0)
            return null;

        return (violations[0].Code, string.Join(" ", violations.Select(v => v.Message)));
    }

    /// <summary>One segmentation mask downloaded and hash-verified, shared by every effect entry that targets its track.</summary>
    internal sealed record ResolvedRegionMask(
        string TrackId,
        string Prompt,
        int SourceIndex,
        string? ConformFilter,
        IReadOnlyList<RegionMaskWindow> Windows,
        string LocalPath,
        string StorageKey,
        string ContentHash,
        double Coverage,
        int EmptyFrames,
        int LongestGapFrames,
        // where the object was first and last found, and the clip's own shape, so the compile can
        // assess the mask (SegmentationMaskQualityPolicy) and report its gaps without re-reading the track.
        int? FirstNonEmptyFrame,
        int? LastNonEmptyFrame,
        int FrameCount,
        double Fps,
        // Issue 13: the object's short side on the output canvas (90th percentile of its boxes), which sizes
        // Blur and Pixelate so a near face is anonymised; null when the track carries no boxes.
        double? ObjectSizePx = null);

    /// <summary>
    /// The object's short side in OUTPUT pixels: the 90th percentile over the track's non-empty boxes of
    /// min(box width, box height) in source pixels, times the clip's canvas-fit scale (cover: the larger
    /// ratio, contain: the smaller, not fitted: 1). A reframe's zoom is not included, so a zoomed-in object
    /// can be larger than this. Null when the track has no usable boxes or the source size is unknown.
    /// </summary>
    internal static double? ObjectSizeOnCanvas(
        VideoSegmentationTrack track, VideoAnalysisMedia? source, VideoAnalysisMedia canvas, bool fitted, bool cover)
    {
        if (source is null || source.Width <= 0 || source.Height <= 0)
            return null;
        List<double> sides = (track.BoxKeyframes ?? [])
            .Where(b => b is not null && b.W > 0 && b.H > 0 && double.IsFinite(b.W) && double.IsFinite(b.H))
            .Select(b => Math.Min(b.W * source.Width, b.H * source.Height))
            .OrderBy(v => v)
            .ToList();
        if (sides.Count == 0)
            return null;
        double p90 = sides[Math.Min(sides.Count - 1, (int)Math.Ceiling(0.9 * sides.Count) - 1)];
        double sx = canvas.Width > 0 ? canvas.Width / (double)source.Width : 1;
        double sy = canvas.Height > 0 ? canvas.Height / (double)source.Height : 1;
        double scale = !fitted ? 1 : cover ? Math.Max(sx, sy) : Math.Min(sx, sy);
        return Math.Round(p90 * scale, 1);
    }

    /// <summary>
    /// How many tracks ONE effect entry may paint through (T-022/D-23). The analyze step stores at most
    /// <c>SegmentationTrackingService.MaxInstances</c> (16) per target, so a prompt cannot legitimately
    /// match more than this; a larger match set is refused before any mask is downloaded.
    /// </summary>
    internal const int MaxTracksPerEffect = 16;

    /// <summary>Total masks one compile may resolve, across every effect entry — refused before any download.</summary>
    internal const int MaxRegionMasks = 64;

    /// <summary>
    /// What <see cref="ResolveRegionEffectsAsync"/> produced: the render inputs, the EDL node, and — when
    /// it refused — the code, the message to fail the step with, and (where the message names the
    /// customer's own prompt or target) a prompt-free sentence for the LOG.
    /// </summary>
    /// <param name="RefusalCode">The stable failure code.</param>
    /// <param name="RefusalMessage">The customer-facing sentence: the step's <c>ErrorDetails</c>, and their own project surface. It may name the prompt, because the prompt is theirs.</param>
    /// <param name="RefusalLogMessage">
    /// The sentence written to the step LOG, or null to log <paramref name="RefusalMessage"/>. A prompt is
    /// the customer's own description of the private subject of their footage (security finding F-1), so
    /// a refusal that names one must pass a prompt-free sentence here; the track id is the correlation
    /// handle that survives in the log.
    /// </param>
    internal sealed record RegionEffectResolution(
        List<ResolvedRegionMask> Masks,
        List<ResolvedRegionEffect> Effects,
        JsonObject Node,
        string? RefusalCode = null,
        string? RefusalMessage = null,
        string? RefusalLogMessage = null);

    /// <summary>
    /// EVERY output stretch a segmentation track survives into, with the SOURCE stretch each one
    /// shows — the same intersection <see cref="OutputTimeline.MapWindowToOutputAll"/> computes, but
    /// keeping the source side too, because a mask has to be trimmed in ITS OWN time before it is
    /// shifted onto the output timeline.
    /// </summary>
    /// <param name="spanChain">
    /// The span's own mask geometry (<see cref="ReframePlan.MaskChainFor"/>) when it is reframed or padded inside
    /// the safe area; null (or a null answer) keeps the clip's static conform.
    /// </param>
    internal static IReadOnlyList<RegionMaskWindow> MapTrackWindows(
        OutputTimeline timeline, IReadOnlyList<ResolvedSpan> spans, VideoSegmentationTrack track,
        Func<ResolvedSpan, string?>? spanChain = null)
    {
        var windows = new List<RegionMaskWindow>();
        foreach (TimelinePlacement placement in timeline.Placements)
        {
            ResolvedSpan span = spans[placement.SpanIndex];
            if (span.SourceIndex != track.SourceIndex)
                continue;

            double start = Math.Max(track.StartSec, span.SnappedStart);
            double end = Math.Min(track.EndSec, span.SnappedEnd);
            if (end <= start)
                continue;

            string? chain = spanChain?.Invoke(span);
            windows.Add(new RegionMaskWindow(
                start,
                end,
                placement.OutputStartSec + (start - span.SnappedStart),
                placement.OutputStartSec + (end - span.SnappedStart),
                chain is null ? null : span.SnappedStart,
                chain));
        }

        return windows;
    }

    /// <summary>
    /// The refusal a censor compile gives when the analyze step's object tracking did not run cleanly. It names the
    /// recorded reason, and ends with that reason's own next step (<c>ObjectTrackingService.NextStepFor</c>): the Vision
    /// provider only when the reason is about it (or when none was recorded), and never "run it again" for a reason a
    /// new run cannot change (the track limit, a file whose length is wrong).
    /// </summary>
    internal static string CensorDegradedMessage(string? reason) =>
        "Censoring was requested, but object detection in the analyze step did not run cleanly" +
        (string.IsNullOrWhiteSpace(reason) ? string.Empty : $" ({reason})") +
        ". Refusing to produce a video that may show what it was meant to hide — " +
        Services.Video.Tracking.ObjectTrackingService.NextStepFor(reason);

    /// <summary>
    /// Fail-closed check for an analysis made before the display-rotation fix (or on another decode): its
    /// recorded source size (and so its masks and tracked quads) is the CODED size, while this compile
    /// decodes the autorotated frame. Null when every checked source agrees (or its decoded size is unknown,
    /// i.e. unchanged behaviour). The message is plain: no storage key, no path.
    /// </summary>
    internal static string? StaleGeometryMessage(
        VideoAnalysisArtifact artifact,
        IReadOnlyDictionary<int, (int Width, int Height)>? decodedSizes,
        int? onlySourceIndex = null,
        IReadOnlyDictionary<int, bool>? altersPixels = null,
        IReadOnlySet<int>? onlySources = null)
    {
        if (decodedSizes is null) return null;
        foreach (VideoAnalysisSourceInfo src in artifact.Sources ?? [])
        {
            if (onlySourceIndex is { } only && src.SourceIndex != only) continue;
            if (onlySources is not null && !onlySources.Contains(src.SourceIndex)) continue;
            if (src.Media is not { } media || !decodedSizes.TryGetValue(src.SourceIndex, out (int Width, int Height) d)) continue;
            if (media.Width != d.Width || media.Height != d.Height)
            {
                return $"The analysis recorded source {src.SourceIndex} as {media.Width}x{media.Height}, but this compile decodes it as " +
                       $"{d.Width}x{d.Height} (the clip is stored rotated). Its tracked regions and masks are in the wrong orientation, " +
                       "so the effect would land on the wrong pixels. Re-run the analyze step and compile again.";
            }

            // Same size is not enough: a 180 or mirrored source decodes flipped at an unchanged size, and an analysis
            // made before geometry was recorded holds masks in the stored (non-display) orientation.
            if (altersPixels is not null && altersPixels.TryGetValue(src.SourceIndex, out bool alters) && alters &&
                !string.Equals(src.DecodeGeometry, VideoAnalysisSourceInfo.UprightGeometry, StringComparison.Ordinal))
            {
                return $"The analysis of source {src.SourceIndex} predates upright tracking, and this clip is stored rotated or mirrored, " +
                       "so its tracked regions and masks may be flipped against the picture. The effect would land on the wrong pixels. " +
                       "Re-run the analyze step and compile again.";
            }
        }

        return null;
    }

    /// <summary>The sources that carry a feature track a censor label selects (the only ones a censor check needs to judge).</summary>
    internal static IReadOnlySet<int> CensorSourceIndexes(RunTimelineStepConfig config, VideoAnalysisArtifact artifact)
    {
        List<string> labels = (config.CensorLabels ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        bool all = labels.Contains("*");
        return (artifact.InsertRegions ?? [])
            .Where(t => t.Method == "feature" && t.Keyframes is { Count: > 0 } &&
                        (all || labels.Any(l => string.Equals(l, t.Label, StringComparison.OrdinalIgnoreCase))))
            .Select(t => t.SourceIndex)
            .ToHashSet();
    }

    /// <summary>
    /// Resolves <see cref="RunTimelineStepConfig.RegionEffects"/> against the analyze artifact and
    /// downloads + verifies each target's mask exactly once. A target that names a track id resolves
    /// to that track; a target that names a prompt resolves to every track the analyze step stored for
    /// it (one per instance — D-23). Fails closed — the returned refusal code is one of
    /// <c>EFFECT_TARGET_UNVERIFIED</c>, <c>EFFECT_TARGET_EMPTY</c> or <c>SEGMENTATION_MASK_UNVERIFIED</c>
    /// (a per-matched-track refusal) — rather than rendering an effect onto the wrong object or
    /// through a mask that is not the one the analyze step recorded. <c>EFFECT_TARGET_AMBIGUOUS</c> is
    /// no longer raised: several tracks sharing a prompt is the default case now, not an error.
    /// </summary>
    internal async Task<RegionEffectResolution> ResolveRegionEffectsAsync(
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        OutputTimeline timeline,
        IReadOnlyList<ResolvedSpan> spans,
        IMediaWorkspace workspace,
        VideoAnalysisMedia canonicalMedia,
        bool sourcesNormalizedToCanvas,
        bool coverFit,
        IReadOnlyDictionary<int, CropFocus>? cropFocus,
        CancellationToken ct,
        IReadOnlyDictionary<int, (int Width, int Height)>? decodedSizes = null,
        IReadOnlyDictionary<int, bool>? altersPixels = null,
        ReframePlan? reframePlan = null)
    {
        IReadOnlyList<VideoRegionEffect> entries = config.RegionEffects ?? [];
        var empty = new JsonObject { ["enabled"] = true, ["applied"] = false };
        IReadOnlyList<VideoSegmentationTrack> tracks = artifact.SegmentationTracks ?? [];
        IReadOnlyList<string> searchedPrompts = artifact.Provenance.SegmentationPrompts ?? [];
        string targets = string.Join(", ", entries.Select(e => $"\"{e.Target}\""));
        string tracked = tracks.Count == 0
            ? "nothing"
            : string.Join(", ", tracks.Select(t => $"\"{t.Prompt}\" ({t.Id})"));

        if (tracks.Count == 0)
        {
            return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_UNVERIFIED",
                $"Region effects were requested for {targets}, but the analyze step produced no segmentation tracks. " +
                $"Set the matching Track objects entry's Method to Segmentation in the analyze step and run it again.",
                // The log carries no customer text (F-1): the entry count only.
                $"Region effects were requested on {entries.Count} entries, but the analyze step produced no segmentation tracks.");
        }

        var masks = new List<ResolvedRegionMask>();
        var effects = new List<ResolvedRegionEffect>();
        var maskIndexByTrack = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int entryIndex = 0; entryIndex < entries.Count; entryIndex++)
        {
            VideoRegionEffect entry = entries[entryIndex];
            string target = (entry.Target ?? string.Empty).Trim();
            List<VideoSegmentationTrack> byId = tracks
                .Where(t => string.Equals(t.Id, target, StringComparison.OrdinalIgnoreCase))
                .ToList();
            // A target that names a track id resolves to exactly that track. A target that names a
            // prompt resolves to EVERY track the analyze step stored for it — one per instance the
            // prompt matched (T-021/D-23), in artifact order — because a blur/censor must hide every
            // instance, not the first the selector happened to pick. EFFECT_TARGET_AMBIGUOUS is no
            // longer raised anywhere (the classifier's entry is kept: its table is not a list of live
            // codes).
            List<VideoSegmentationTrack> matches = byId.Count > 0
                ? byId
                : tracks.Where(t => string.Equals(t.Prompt, target, StringComparison.OrdinalIgnoreCase)).ToList();

            // A target that matches nothing is a REFUSAL, never a partially applied plan — so
            // "unmatched" entries can only exist on a run that never renders. Censoring can leave a
            // label unmatched because publishing the picture is still the run's job; an effect is an
            // opt-in visual, and silently skipping it would ship a picture the author did not ask for.
            if (matches.Count == 0)
            {
                return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_UNVERIFIED",
                    $"Region effect target \"{target}\" matches no segmentation track. The analyze step tracked {tracked}. " +
                    $"Use a track id or the exact prompt the analyze step was given.",
                    // Track ids and counts are ours; the target and the prompts are the customer's (F-1).
                    $"Region effect entry #{entryIndex} matches no segmentation track. The analyze step produced " +
                    $"{tracks.Count} track(s) ({string.Join(", ", tracks.Select(t => t.Id))}).");
            }

            // The vendor's answer decides how many tracks one prompt matches, so the set is bounded
            // BEFORE a single mask is downloaded: a refusal here costs nothing.
            if (matches.Count > MaxTracksPerEffect || masks.Count + matches.Count > MaxRegionMasks)
            {
                return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_TOO_BROAD",
                    $"Region effect target \"{target}\" matches {matches.Count} segmentation tracks, and this compile " +
                    $"would resolve {masks.Count + matches.Count} masks in all, over its ceiling of {MaxTracksPerEffect} " +
                    "tracks per effect and " + $"{MaxRegionMasks} masks per compile. Name one track id instead of the prompt.",
                    // The target is the customer's prompt when it is named by prompt (F-1): ids only here.
                    $"Region effect entry #{entryIndex} matches {matches.Count} segmentation tracks " +
                    $"({string.Join(", ", matches.Select(m => m.Id))}), over the {MaxTracksPerEffect}-track ceiling.");
            }

            // Every matched track is acquired exactly as today — its own prompt check, windows,
            // conform, download and verification — and its own refusals stay its own: one empty or
            // untracked instance must not be hidden by another that is fine.
            var entryMaskIndexes = new List<int>();
            foreach (VideoSegmentationTrack track in matches)
            {
                if (!searchedPrompts.Any(p => string.Equals(p, track.Prompt, StringComparison.OrdinalIgnoreCase)))
                {
                    return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_UNVERIFIED",
                        $"Region effect target \"{target}\" resolved to track \"{track.Id}\", but the analyze step never looked for the prompt " +
                        $"\"{track.Prompt}\" (it looked for {(searchedPrompts.Count == 0 ? "nothing" : string.Join(", ", searchedPrompts.Select(p => $"\"{p}\"")))}). " +
                        $"Re-run the analyze step with that prompt as a Segmentation target.",
                        $"Region effect entry #{entryIndex} resolved to track {track.Id}, but the analyze step's " +
                        $"{searchedPrompts.Count} segmentation target(s) do not include the prompt that produced it.");
                }

                if (!maskIndexByTrack.TryGetValue(track.Id, out int maskIndex))
                {
                    // A reframed or safe-padded span fits its picture per span (zoompan, the safe-area pad,
                    // a panning cover crop); its mask takes the very same chain, or it would land beside
                    // the object (issue: a blur beside the face on a padded 16:9 -> 9:16 render).
                    int maskCanvasW = Math.Max(2, canonicalMedia.Width) - Math.Max(2, canonicalMedia.Width) % 2;
                    int maskCanvasH = Math.Max(2, canonicalMedia.Height) - Math.Max(2, canonicalMedia.Height) % 2;
                    int maskFpsNum = canonicalMedia.FpsNum > 0 ? canonicalMedia.FpsNum : 30;
                    int maskFpsDen = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsDen : 1;
                    CropFocus? trackFocus = cropFocus?.GetValueOrDefault(track.SourceIndex);
                    IReadOnlyList<RegionMaskWindow> windows = MapTrackWindows(timeline, spans, track,
                        reframePlan is null
                            ? null
                            : span => reframePlan.MaskChainFor(span, maskCanvasW, maskCanvasH, maskFpsNum, maskFpsDen,
                                sourcesNormalizedToCanvas, coverFit, trackFocus));
                    if (windows.Count == 0)
                    {
                        return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_UNVERIFIED",
                            $"Region effect target \"{target}\" resolved to track \"{track.Id}\", but none of that track's " +
                            $"{Math.Round(track.EndSec - track.StartSec, 3)} s of source survives into the cut. Nothing would be rendered.",
                            // The target is the customer's own prompt when it is named by prompt (F-1): the LOG
                            // sentence carries the entry index and the track id instead.
                            $"Region effect entry #{entryIndex} resolved to track {track.Id}, but none of that track's " +
                            $"{Math.Round(track.EndSec - track.StartSec, 3)} s of source survives into the cut. Nothing would be rendered.");
                    }

                    // The no-op the takeover shipped as applied: a mask empty on every frame. The mean coverage
                    // is 0 exactly when every frame is empty, and it is a required artifact member, so this also
                    // holds for an artifact whose Facts are absent. Refused BEFORE the download: a compile that
                    // cannot render must not pay for the bytes.
                    if (track.Coverage <= 0)
                    {
                        return new RegionEffectResolution([], [], empty, "EFFECT_TARGET_EMPTY",
                            $"Region effect target \"{target}\" resolved to track \"{track.Id}\", but its mask is empty on all " +
                            $"{track.FrameCount} frames: the analyze step never found \"{track.Prompt}\" on this clip, so the effect " +
                            "would do nothing. Re-run the analyze step with a prompt the model can find, or remove the effect.",
                            // The LOG names the track only: the prompt never reaches a log line (F-1).
                            $"Track {track.Id} has a mask empty on all {track.FrameCount} frames, so its effect would do nothing.");
                    }

                    VideoAnalysisMedia? trackMedia = (artifact.Sources ?? [])
                        .FirstOrDefault(s => s.SourceIndex == track.SourceIndex)?.Media;
                    string? conform = null;
                    if (sourcesNormalizedToCanvas && trackMedia is not null)
                    {
                        conform = BuildCanvasFitFilter(
                            trackMedia, canonicalMedia, coverFit, cropFocus?.GetValueOrDefault(track.SourceIndex));
                    }

                    if (StaleGeometryMessage(artifact, decodedSizes, track.SourceIndex, altersPixels) is { } stale)
                        return new RegionEffectResolution([], [], empty, "SEGMENTATION_MASK_UNVERIFIED", stale,
                            $"Track {track.Id} was analysed at a different frame size than the source decodes to.");

                    (ResolvedRegionMask? mask, string? refusal, string? refusalLog) = await AcquireRegionMaskAsync(
                        workspace, track, trackMedia ?? canonicalMedia, conform, windows, ct,
                        ObjectSizeOnCanvas(track, trackMedia, canonicalMedia, sourcesNormalizedToCanvas,
                            coverFit && trackFocus is not { Pad: true }));
                    if (mask is null)
                        return new RegionEffectResolution([], [], empty, "SEGMENTATION_MASK_UNVERIFIED", refusal, refusalLog);

                    maskIndex = masks.Count;
                    masks.Add(mask);
                    maskIndexByTrack[track.Id] = maskIndex;
                }

                entryMaskIndexes.Add(maskIndex);
            }

            entryMaskIndexes.Sort();
            effects.Add(new ResolvedRegionEffect(
                target, entryMaskIndexes.Distinct().ToList(), entry.Effect, entry.Invert,
                Math.Clamp(entry.Strength, RegionEffectRules.MinStrength, RegionEffectRules.MaxStrength),
                Math.Clamp(entry.FeatherPx, 0, RegionEffectRules.MaxFeatherPx),
                Math.Clamp(entry.Opacity, RegionEffectRules.MinOpacity, RegionEffectRules.MaxOpacity)));
        }

        // The quality assessment of every resolved mask, computed once: the EDL's coverage gaps and the
        // compile's own warnings both read it.
        SegmentationMaskAssessment[] assessments = [.. masks.Select(m => SegmentationMaskQualityPolicy.Assess(
            m.FrameCount, m.EmptyFrames, m.LongestGapFrames, m.Fps, m.FirstNonEmptyFrame, m.LastNonEmptyFrame))];

        var node = new JsonObject
        {
            ["enabled"] = true,
            ["applied"] = effects.Count > 0,
            ["entries"] = new JsonArray(effects.Select(e => (JsonNode)new JsonObject
            {
                ["target"] = e.Target,
                // Additive (D-23): the entry keeps target/trackId/prompt for the FIRST matched track,
                // and gains trackIds + maskContentHashes so a reader sees every instance the effect
                // covers. No key is renamed or removed.
                ["trackId"] = masks[e.MaskIndexes[0]].TrackId,
                ["prompt"] = masks[e.MaskIndexes[0]].Prompt,
                ["trackIds"] = new JsonArray(e.MaskIndexes.Select(i => (JsonNode)masks[i].TrackId).ToArray()),
                ["maskContentHashes"] = new JsonArray(e.MaskIndexes.Select(i => (JsonNode)masks[i].ContentHash).ToArray()),
                // D-23: every instance the effect covers, in artifact order — the single "trackId" above is
                // only the first, so a three-instance effect must not read as one.
                ["instances"] = new JsonArray(e.MaskIndexes.Select(i => (JsonNode)new JsonObject
                {
                    ["trackId"] = masks[i].TrackId,
                    ["maskContentHash"] = masks[i].ContentHash,
                    ["outputWindows"] = new JsonArray(masks[i].Windows.Select(w => (JsonNode)new JsonObject
                    {
                        ["outputStartSec"] = Math.Round(w.OutputStartSec, 3),
                        ["outputEndSec"] = Math.Round(w.OutputEndSec, 3)
                    }).ToArray())
                }).ToArray()),
                ["effect"] = e.Effect.ToString(),
                ["invert"] = e.Invert,
                ["strength"] = Math.Round(e.Strength, 3),
                ["featherPx"] = Math.Round(e.FeatherPx, 3),
                ["opacity"] = Math.Round(e.Opacity, 3),
                ["maskContentHash"] = masks[e.MaskIndexes[0]].ContentHash,
                ["outputWindows"] = new JsonArray(masks[e.MaskIndexes[0]].Windows.Select(w => (JsonNode)new JsonObject
                {
                    ["outputStartSec"] = Math.Round(w.OutputStartSec, 3),
                    ["outputEndSec"] = Math.Round(w.OutputEndSec, 3)
                }).ToArray())
            }).ToArray()),
            // Always empty: an unmatched target refuses the whole compile (see above), so a node
            // that exists at all describes a fully applied plan. Kept in the shape so a reader of
            // the EDL does not have to know that rule to parse it.
            ["unmatchedTargets"] = new JsonArray(),
            ["coverageGaps"] = new JsonArray(masks.Select((m, i) => (JsonNode)new JsonObject
            {
                ["trackId"] = m.TrackId,
                ["prompt"] = m.Prompt,
                ["coverage"] = Math.Round(m.Coverage, 4),
                ["emptyFrames"] = m.EmptyFrames,
                ["longestGapFrames"] = m.LongestGapFrames,
                // where the object was first and last found, and the gaps on either side, so a
                // reader of the EDL can see a head gap the way the analyze step measured it.
                ["firstNonEmptyFrame"] = m.FirstNonEmptyFrame is { } first ? JsonValue.Create(first) : null,
                ["lastNonEmptyFrame"] = m.LastNonEmptyFrame is { } last ? JsonValue.Create(last) : null,
                ["leadingGapFrames"] = assessments[i].LeadingGapFrames,
                ["trailingGapFrames"] = assessments[i].TrailingGapFrames,
                ["maskStorageKey"] = m.StorageKey,
                ["maskContentHash"] = m.ContentHash
            }).ToArray())
        };
        return new RegionEffectResolution(masks, effects, node);
    }

    /// <summary>Largest segmentation mask a remote session reads back to re-verify its hash.</summary>
    internal const int MaxRemoteMaskVerifyBytes = 512 * 1024 * 1024;

    /// <summary>
    /// Downloads one segmentation mask through the workspace and proves it is the mask the artifact
    /// recorded: SHA-256 over the bytes, the source's own frame size, and the artifact's frame count
    /// against the encoded stream. Any mismatch returns null plus the message to refuse with — the
    /// compile never renders through a suspect mask.
    /// </summary>
    /// <returns>
    /// The mask, or a refusal: the customer-facing sentence (which names the prompt, because the prompt is
    /// theirs and this is their own step error) AND a prompt-free sentence for the LOG — the prompt never
    /// reaches a log line (security finding F-1), and the track id plus the mask's storage key are the
    /// correlation handles that survive there.
    /// </returns>
    private async Task<(ResolvedRegionMask? Mask, string? Refusal, string? RefusalLog)> AcquireRegionMaskAsync(
        IMediaWorkspace workspace,
        VideoSegmentationTrack track,
        VideoAnalysisMedia sourceMedia,
        string? conformFilter,
        IReadOnlyList<RegionMaskWindow> windows,
        CancellationToken ct,
        double? objectSizePx = null)
    {
        // The id is analyzer-written ("g{n}"), but it is still artifact data on its way into a file
        // name, so nothing outside that family survives.
        string safeId = System.Text.RegularExpressions.Regex.Replace(track.Id ?? string.Empty, "[^A-Za-z0-9_-]", "_");
        string virtualPath = $"segmentation-{safeId}.mkv";
        string description = $"track \"{track.Id}\" (prompt \"{track.Prompt}\")";
        string logDescription = $"Track {track.Id} (mask {track.MaskStorageKey})";
        try
        {
            await workspace.StageAsync(track.MaskStorageKey, virtualPath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run timeline: staging segmentation mask {StorageKey} failed.", track.MaskStorageKey);
            return (null,
                $"The mask for {description} could not be downloaded from {track.MaskStorageKey}. Re-run the analyze step.",
                $"{logDescription} could not be downloaded from storage. Re-run the analyze step.");
        }

        string localPath = await workspace.MaterializeAsync(virtualPath, ct);
        string actualHash;
        if (workspace.IsRemoteSession)
        {
            // #1206: a remote session's MaterializeAsync returns the session-relative NAME, not a host file, so the
            // mask is read back through the seam (bounded) and hashed here. Over the cap is a refusal: fail closed.
            byte[] maskBytes;
            try
            {
                maskBytes = await workspace.ReadAsync(virtualPath, MaxRemoteMaskVerifyBytes, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline: reading segmentation mask {StorageKey} back from the session failed.", track.MaskStorageKey);
                return (null,
                    $"The mask for {description} could not be verified (it could not be read back, or is over {MaxRemoteMaskVerifyBytes} bytes). Re-run the analyze step.",
                    $"{logDescription} could not be verified (it could not be read back, or is over {MaxRemoteMaskVerifyBytes} bytes). Re-run the analyze step.");
            }

            actualHash = Convert.ToHexString(SHA256.HashData(maskBytes)).ToLowerInvariant();
        }
        else
        {
            await using FileStream stream = File.OpenRead(localPath);
            actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }

        if (!string.Equals(actualHash, track.MaskContentHash?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (null,
                $"The mask for {description} does not match the hash the analyze step recorded " +
                $"(expected {track.MaskContentHash}, got {actualHash}). Refusing to render through a mask that may belong to another clip.",
                $"{logDescription} does not match the hash the analyze step recorded " +
                $"(expected {track.MaskContentHash}, got {actualHash}). Refusing to render through a mask that may belong to another clip.");
        }

        MediaProbeResult probe = await _mediaProbe.ProbeAsync(workspace, virtualPath, ct);
        if (probe.Width != sourceMedia.Width || probe.Height != sourceMedia.Height)
        {
            return (null,
                $"The mask for {description} is {probe.Width}x{probe.Height}, but its source clip is " +
                $"{sourceMedia.Width}x{sourceMedia.Height}. A mask that is not at its source's own frame size cannot be conformed onto the picture.",
                $"{logDescription} is {probe.Width}x{probe.Height}, but its source clip is " +
                $"{sourceMedia.Width}x{sourceMedia.Height}. A mask that is not at its source's own frame size cannot be conformed onto the picture.");
        }

        double maskFps = probe.FpsDen > 0 ? probe.FpsNum / (double)probe.FpsDen : 0;
        if (track.Fps > 0 && maskFps > 0 && Math.Abs(maskFps - track.Fps) > 0.01)
        {
            return (null,
                $"The mask for {description} is {Math.Round(maskFps, 3)} fps, but the artifact recorded " +
                $"{Math.Round(track.Fps, 3)} fps. A resampled mask would drift off the object.",
                $"{logDescription} is {Math.Round(maskFps, 3)} fps, but the artifact recorded " +
                $"{Math.Round(track.Fps, 3)} fps. A resampled mask would drift off the object.");
        }

        if (track.FrameCount > 0 && maskFps > 0)
        {
            long actualFrames = (long)Math.Round(probe.DurationSec * maskFps);
            if (Math.Abs(actualFrames - track.FrameCount) > 1)
            {
                return (null,
                    $"The mask for {description} holds about {actualFrames} frames, but the artifact recorded " +
                    $"{track.FrameCount}. A mask of the wrong length would misalign the effect.",
                    $"{logDescription} holds about {actualFrames} frames, but the artifact recorded " +
                    $"{track.FrameCount}. A mask of the wrong length would misalign the effect.");
            }
        }

        return (new ResolvedRegionMask(
            track.Id, track.Prompt, track.SourceIndex, conformFilter, windows, localPath,
            track.MaskStorageKey, actualHash, track.Coverage,
            track.Facts?.EmptyFrames ?? 0, track.Facts?.LongestGapFrames ?? 0,
            track.Facts?.FirstNonEmptyFrame, track.Facts?.LastNonEmptyFrame, track.FrameCount, track.Fps, objectSizePx), null, null);
    }

    /// <summary>
    /// The whole region-effects picture stage: one program-length mask stream per track, one mask
    /// helper chain per effect entry (a track's mask is fanned out, since an ffmpeg pad is consumed
    /// once), then the effects chained onto the program body in entry order. An effect that targets
    /// more than one track paints through the UNION of those tracks' masks — pairwise
    /// <c>blend=all_mode=lighten</c> stages (the filter takes exactly two inputs) built once per
    /// effect, before its helper chain — so a "everything except the object" effect is applied once
    /// rather than once per instance. Pure and deterministic: the same plan always produces the same
    /// string, and a plan whose every effect targets one track keeps its byte-for-byte graph.
    /// </summary>
    internal static string BuildRegionEffectsFilter(
        IReadOnlyList<ResolvedRegionMask> masks,
        IReadOnlyList<ResolvedRegionEffect> effects,
        int maskInputBase,
        string inputLabel,
        string outputLabel,
        int width,
        int height,
        string fps,
        double totalDurationSec)
    {
        if (effects.Count == 0)
            throw new ArgumentException("At least one resolved effect is required.", nameof(effects));

        var stages = new List<string>();
        for (int i = 0; i < masks.Count; i++)
        {
            stages.Add(RegionEffectFilterBuilder.BuildMaskStream(
                maskInputBase + i, masks[i].ConformFilter, fps, totalDurationSec, width, height,
                masks[i].Windows, $"[rmk{i}]", slot: i));
        }

        // Which effect entries consume each track's mask, in entry order.
        var consumersByMask = new List<int>[masks.Count];
        for (int m = 0; m < masks.Count; m++)
        {
            consumersByMask[m] = Enumerable.Range(0, effects.Count)
                .Where(i => effects[i].MaskIndexes.Contains(m))
                .ToList();
        }

        // A track's mask is produced once and consumed once, so every consumer beyond the first needs
        // its own copy: the fan-out labels are [rmt{m}s{k}]. A mask with a single consumer is used
        // directly — which is what keeps a one-track effect's graph byte-identical.
        var copyLabelByMaskAndEffect = new Dictionary<(int Mask, int Effect), string>();
        for (int m = 0; m < masks.Count; m++)
        {
            List<int> consumers = consumersByMask[m];
            if (consumers.Count == 0)
                continue;

            if (consumers.Count == 1)
            {
                copyLabelByMaskAndEffect[(m, consumers[0])] = $"[rmk{m}]";
                continue;
            }

            string[] copies = consumers.Select((_, k) => $"[rmt{m}s{k}]").ToArray();
            stages.Add($"[rmk{m}]split={FfmpegArgvFormat.Number(consumers.Count)}{string.Concat(copies)}");
            for (int k = 0; k < consumers.Count; k++)
                copyLabelByMaskAndEffect[(m, consumers[k])] = copies[k];
        }

        var maskLabelByEffect = new string[effects.Count];

        // Single-track entries keep today's exact label scheme ([rmt{m}e{k}]), in mask order, so a
        // plan where every effect targets one track is byte-for-byte unchanged.
        for (int m = 0; m < masks.Count; m++)
        {
            List<int> consumers = consumersByMask[m];
            for (int k = 0; k < consumers.Count; k++)
            {
                int e = consumers[k];
                if (effects[e].MaskIndexes.Count != 1)
                    continue;

                string label = $"[rmt{m}e{k}]";
                stages.Add(RegionEffectFilterBuilder.BuildMaskHelperChain(
                    copyLabelByMaskAndEffect[(m, e)], label,
                    effects[e].Invert, effects[e].FeatherPx, effects[e].Opacity,
                    coverObject: RegionEffectFilterBuilder.Anonymises(effects[e].Effect)));
                maskLabelByEffect[e] = label;
            }
        }

        // An entry that targets several tracks paints through the union of their masks: one union per
        // entry (built once, reused by the one effect chain), fed into the same helper chain the
        // single-track path uses.
        //
        // ffmpeg's `blend` filter takes exactly TWO inputs — it has no `inputs` option (verified against
        // ffmpeg 8.0.1: "Option 'inputs' not found"), so a single N-input blend is an unparsable graph.
        // Fold the masks pairwise: two masks is one blend (byte-identical to the one-track era), and N
        // masks are N-1 blends against a fresh intermediate label, each consumed exactly once.
        for (int e = 0; e < effects.Count; e++)
        {
            if (effects[e].MaskIndexes.Count <= 1)
                continue;

            string input = copyLabelByMaskAndEffect[(effects[e].MaskIndexes[0], e)];
            for (int k = 1; k < effects[e].MaskIndexes.Count; k++)
            {
                string output = k == effects[e].MaskIndexes.Count - 1 ? $"[rmu{e}]" : $"[rmu{e}p{k}]";
                stages.Add($"{input}{copyLabelByMaskAndEffect[(effects[e].MaskIndexes[k], e)]}" +
                    $"blend=all_mode=lighten{output}");
                input = output;
            }

            string unionLabel = $"[rmu{e}]";
            string label = $"[rmu{e}m]";
            stages.Add(RegionEffectFilterBuilder.BuildMaskHelperChain(
                unionLabel, label, effects[e].Invert, effects[e].FeatherPx, effects[e].Opacity,
                coverObject: RegionEffectFilterBuilder.Anonymises(effects[e].Effect)));
            maskLabelByEffect[e] = label;
        }

        string current = inputLabel;
        for (int i = 0; i < effects.Count; i++)
        {
            string next = i == effects.Count - 1 ? outputLabel : $"[vfx{i + 1}]";
            // The largest object this effect paints over sizes it (one radius per effect).
            double? objectSize = effects[i].MaskIndexes.Select(m => masks[m].ObjectSizePx).Where(v => v is not null).Max();
            string stageCurrent = current;
            string stageNext = next;
            int stageIndex = i;
            string BuildStage(string from, string to) => RegionEffectFilterBuilder.BuildEffectChain(
                from, maskLabelByEffect[stageIndex], to, stageIndex, effects[stageIndex].Effect, width, height,
                effects[stageIndex].Strength, fps, totalDurationSec, objectSize);
            stages.Add(effects[i].Window is { } window
                ? window.Wrap(stageCurrent, stageNext, stageIndex, BuildStage)
                : BuildStage(stageCurrent, stageNext));
            current = next;
        }

        return string.Join(";", stages);
    }

    /// <summary>
    /// The dailies room's answer as the compile reads it: the shared filter (<see cref="ReelBolt.Shared.Editing.CutPlanning.TakeSelectionFilter"/>),
    /// under the name the compile's callers and tests reach.
    /// </summary>
    internal sealed class TakeSelectionFilter(IEnumerable<string> selectedTakeIds)
        : ReelBolt.Shared.Editing.CutPlanning.TakeSelectionFilter(selectedTakeIds);

    /// <summary>
    /// Wave C: resolves <see cref="RunTimelineStepConfig.TakeSelection"/> to a filter plus the
    /// node that records how it went. Soft on every failure: no filter, a <c>reason</c> on the node.
    /// </summary>
    private (TakeSelectionFilter? Filter, JsonObject Node) ResolveTakeSelectionFilter(StepExecutionContext context, ExtractInputRef takeSelectionRef)
    {
        var node = new JsonObject { ["configured"] = true, ["applied"] = false };
        (string? json, string? error) = ResolveDecisionJson(context, takeSelectionRef, "TakeSelection");
        if (json is null)
        {
            node["reason"] = error ?? "TakeSelection input could not be resolved.";
            return (null, node);
        }

        TakeSelectionOutput? selection;
        try
        {
            selection = DeserializeWithQuoteFallback<TakeSelectionOutput>(json, DecisionJsonOptions);
        }
        catch (JsonException ex)
        {
            node["reason"] = $"TakeSelection content is not valid JSON: {ex.Message}";
            return (null, node);
        }

        var filter = new TakeSelectionFilter((selection?.Selected ?? []).Select(s => s.TakeId ?? string.Empty));
        node["applied"] = true;
        node["selectedTakeIds"] = new JsonArray(filter.SelectedTakeIds.OrderBy(id => id, StringComparer.Ordinal).Select(id => (JsonNode)id).ToArray());
        _logger.LogInformation(
            "Run timeline step {StepOrder}: take selection resolved — {Count} selected take id(s).",
            context.Step.StepOrder, filter.SelectedTakeIds.Count);
        return (filter, node);
    }

    /// <summary>
    /// The compile's own framing of the mask gaps the analyze step measured (D-19), one
    /// <c>{ code, message }</c> per affected mask, built from the resolved masks with
    /// <see cref="SegmentationMaskQualityPolicy"/>. A clean mask contributes nothing, so a compile with no
    /// region effects (or a clean one) keeps its exact output shape. The prompt is the customer's own word
    /// for their own footage and this array is the customer's own step output — the same place the EDL
    /// already carries it.
    /// </summary>
    internal static IEnumerable<JsonObject> BuildRegionEffectWarnings(IReadOnlyList<ResolvedRegionMask> masks)
    {
        foreach (ResolvedRegionMask mask in masks)
        {
            SegmentationMaskAssessment assessment = SegmentationMaskQualityPolicy.Assess(
                mask.FrameCount, mask.EmptyFrames, mask.LongestGapFrames, mask.Fps,
                mask.FirstNonEmptyFrame, mask.LastNonEmptyFrame);

            if (assessment.Quality == SegmentationMaskQuality.Clean)
                continue;

            // An Empty mask cannot reach here — ResolveRegionEffectsAsync refuses it as EFFECT_TARGET_EMPTY
            // before any mask is downloaded — but the arm stays so this loop keeps answering correctly if
            // that refusal is ever relaxed, rather than describing a total gap as a partial one.
            if (assessment.Quality == SegmentationMaskQuality.Empty)
            {
                string emptyMessage = string.Create(CultureInfo.InvariantCulture,
                    $"The mask for \"{mask.Prompt}\" ({mask.TrackId}) is empty on all {mask.FrameCount} frames, ")
                    + "so an effect on it would do nothing. Re-run the analyze step with a prompt the model can find, or remove the effect.";
                yield return new JsonObject
                {
                    ["code"] = "segmentation_no_object",
                    ["message"] = emptyMessage
                };
                continue;
            }

            // A gap can be at the head, in the middle, or both: name where the effect is actually missing
            // rather than always claiming the head.
            string detail = mask.Fps > 0 && mask.FirstNonEmptyFrame is { } firstFrame
                && assessment.LeadingGapFrames > 0
                ? string.Create(CultureInfo.InvariantCulture,
                    $"; the first is frame {firstFrame} ({firstFrame / mask.Fps:0.##} s), so the effect is missing " +
                    $"from the first {assessment.LeadingGapFrames / mask.Fps:0.##} s")
                : string.Create(CultureInfo.InvariantCulture,
                    $"; the longest stretch with no object is {mask.LongestGapFrames} frames " +
                    $"({assessment.LongestGapSeconds:0.##} s), so the effect is missing there");
            string gapMessage = string.Create(CultureInfo.InvariantCulture,
                $"The mask for \"{mask.Prompt}\" ({mask.TrackId}) is empty on {mask.EmptyFrames} of {mask.FrameCount} frames{detail}.");

            yield return new JsonObject
            {
                ["code"] = "segmentation_gap",
                ["message"] = gapMessage
            };
        }
    }
}
