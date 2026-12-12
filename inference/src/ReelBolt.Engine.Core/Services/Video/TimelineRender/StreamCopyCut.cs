using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.Shared.Editing;

namespace ReelBolt.WorkflowEngine.Services.Video.TimelineRender;

/// <summary>
/// A StreamCopy run whose film is one continuous cut of one source, delivered as that source's own packets: the span is cut with
/// <c>-c copy</c> and joined through the one-file concat, so nothing is decoded or re-encoded. Anything that needs a picture or sound
/// stage, a different size or rate, a watermark or a blanked window is not a copy and is rendered by the ordinary path.
/// </summary>
internal static class StreamCopyCut
{
    /// <summary>The clip the film is a plain cut of, or null when the film is anything else.</summary>
    internal static MediaClip? SingleSpan(
        EditTimeline document, TimelineRenderStepConfig config, ResolvedRenderTarget target, RenderPlan plan,
        IReadOnlyDictionary<AssetRef, LocalAsset> assets, TimelineRenderEnvironment env, string outputPath)
    {
        if (config.Range is not null || config.Loudness is not null || document.Settings.Program?.Fades is not null || document.Settings.Program?.Loudness is not null)
            return null;
        if (!string.IsNullOrEmpty(env.WatermarkAssetPath) || env.Clearance?.Windows.Count > 0 || env.Clearance?.Regions.Count > 0)
            return null;
        if (!target.VideoEnabled || target.Extension != ".mp4" || !outputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return null;
        if (plan.SkippedItems.Count > 0 || plan.Regions.Count != 1 || plan.Regions[0].Layers.Count != 1)
            return null;
        if (document.Buses is { Count: > 0 } || document.Tracks.Any(t => !PlainTrack(t)))
            return null;
        RenderLayer layer = plan.Regions[0].Layers[0];
        if (layer.Transition is not null || layer.GroupGrade is not null || layer.Item is not MediaClip clip || !Plain(clip))
            return null;
        if (!assets.TryGetValue(clip.AssetRef, out LocalAsset? asset) || !SameFrame(asset.Probe, target))
            return null;
        if (plan.AudioClips.Count > 1 || plan.AudioClips.Any(a => a.Clip.AssetRef != clip.AssetRef || !Plain(a.Clip) || a.FadeIn is not null || a.FadeOut is not null
                                     || a.StartFrame != plan.RangeStartFrame || a.EndFrame != plan.RangeEndFrame))
            return null;
        return clip;
    }

    /// <summary>The cut: the span's first picture stream and the one audio stream the plan plays, with no other stream, metadata or chapter, written to <paramref name="piecePath"/>.</summary>
    internal static List<string> CutArgs(MediaClip clip, double fps, string sourcePath, string piecePath, bool withAudio) =>
    [
        "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
        .. UserMediaInputFormats.InputOptions(),
        "-ss", FfmpegArgvFormat.Number(clip.SourceIn / fps),
        "-to", FfmpegArgvFormat.Number((clip.SourceIn + (clip.RecordOut - clip.RecordIn)) / fps),
        "-i", sourcePath,
        "-map", "0:v:0", .. (withAudio ? new[] { "-map", "0:a:0?" } : new[] { "-an" }),
        "-sn", "-dn", "-map_metadata:g", "-1", "-map_chapters", "-1",
        "-c", "copy",
        piecePath
    ];

    /// <summary>The one-file concat that writes the delivered film from the cut.</summary>
    internal static List<string> JoinArgs(string listPath, string outputPath) =>
    [
        "-nostdin", "-hide_banner", "-y", "-loglevel", "error",
        "-protocol_whitelist", "file,concat",
        "-f", "concat", "-safe", "0",
        "-i", listPath,
        "-c", "copy",
        outputPath
    ];

    private static bool SameFrame(MediaProbeResult probe, ResolvedRenderTarget target) =>
        probe.Width == target.Width && probe.Height == target.Height && probe.FpsDen > 0
        && Math.Abs(probe.FpsNum / (double)probe.FpsDen - target.Fps) < 0.01;

    private static bool PlainTrack(Track track) =>
        track.BusId is null && !track.Mute && !track.Solo && track.GainDb is null && track.Pan == 0 && track.Eq is null
        && track.Dynamics is null && track.Denoise is null && track.Leveler is null && track.Duck is null
        && track.MutedSpans is not { Count: > 0 };

    private static bool Plain(MediaClip clip) =>
        clip.Enabled && clip.PlaybackRate == 1.0 && !clip.Reverse && !clip.Hold && clip.GainDb is null && clip.Transform is null
        && clip.Crop is null && clip.FadeInFrames == 0 && clip.FadeOutFrames == 0 && clip.Grade is null && clip.Mask is null
        && clip.Keyer is null && clip.Effects is not { Count: > 0 } && !clip.Stabilize && clip.Reframe is null && clip.CornerPin is null
        && clip.RegionEffects is not { Count: > 0 } && clip.InputProfile is null && clip.SourceRotation is null && clip.BlendMode is null
        && clip.SpeedRamp is null && clip.Border is null && clip.Overlay is null && clip.FadeOutSec is null && clip.Whips is not { Count: > 0 }
        && clip.ChannelMap == "stereo";
}
