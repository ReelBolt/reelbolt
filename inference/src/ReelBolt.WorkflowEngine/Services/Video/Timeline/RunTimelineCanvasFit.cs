using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The program canvas and each source's fit into it, resolved exactly as the compile resolves them
/// (<see cref="SourceResolutionCanvas"/>, <see cref="SourceFitPlanner"/>, <see cref="CropFocusResolver"/>), so the run
/// timeline document starts on the compile's canvas and every clip is laid where the compile's fit put it.
/// </summary>
public static class RunTimelineCanvasFit
{
    public static AnchorCanvasFit? Build(
        VideoCompileStepConfig config,
        VideoAnalysisArtifact artifact,
        IReadOnlyList<AnchorResolvedSpan> spans,
        int? chosenResolution,
        IReadOnlyDictionary<int, string>? inputProfiles,
        out string? error)
    {
        error = null;
        List<(int SourceIndex, double Start, double End)> windows = [.. spans
            .Where(s => !AnchorResolvedSpanKinds.IsGenerated(s.Kind))
            .Select(s => (s.SourceIndex, s.SourceStartSec, s.SourceEndSec))];
        if (windows.Count == 0)
            return null;

        VideoAnalysisMedia canonical = VideoCompileStepExecutor.SelectCanonicalMedia(
            artifact, [.. windows.Select(w => w.SourceIndex).Distinct()], windows[0].SourceIndex);
        (int Width, int Height)? fixedCanvas = SourceResolutionCanvas.CanvasFor(
            config.OutputFormat, config.Mode == VideoCompileMode.Reencode ? chosenResolution : null, canonical);
        VideoAnalysisMedia canvas = fixedCanvas is { } fc ? canonical with { Width = fc.Width, Height = fc.Height } : canonical;

        SourceFitPlan plan = SourceFitPlanner.Plan(
            config, artifact, windows, idx => SourceMedia(artifact, idx), canvas, fixedCanvas is not null,
            FollowSubjectExpander.ReframedSources(config, artifact));
        if (plan.ErrorCode is not null)
        {
            error = plan.ErrorMessage;
            return null;
        }

        if (config.FollowSubject is { Count: > 0 })
        {
            FollowSubjectExpansion expansion = FollowSubjectExpander.Expand(
                config, artifact, idx => SourceMedia(artifact, idx), canvas,
                idx => fixedCanvas is not null && plan.FitOf(idx) != VideoOutputFit.Pad && plan.CropFocus.GetValueOrDefault(idx) is not { Pad: true });
            if (expansion.ErrorCode is not null)
            {
                error = expansion.ErrorMessage;
                return null;
            }
        }

        Dictionary<int, string>? requestedProfiles = inputProfiles is null && config.SourceInputProfiles is { Count: > 0 } named
            ? new Dictionary<int, string>(named)
            : null;
        Dictionary<int, AnchorSourceFit> sources = [];
        foreach (int idx in windows.Select(w => w.SourceIndex).Distinct())
        {
            if (inputProfiles is null && requestedProfiles?.GetValueOrDefault(idx) is { Length: > 0 } requested)
            {
                if (!ReelBolt.Shared.Editing.Color.CameraProfiles.IsKnown(requested))
                {
                    error = requested.Equals(SourceCameraProfile.Auto, StringComparison.OrdinalIgnoreCase)
                        ? $"The input colour profile of source {idx} is picked from the footage automatically; the run timeline cannot read it before the compile. Choose a named camera profile."
                        : $"The input colour profile '{requested}' of source {idx} is not a known camera profile.";
                    return null;
                }
            }

            VideoAnalysisMedia media = SourceMedia(artifact, idx);
            CropFocus focus = plan.CropFocus.GetValueOrDefault(idx, CropFocus.Centre);
            bool cover = fixedCanvas is not null && plan.CoverFit
                && plan.FitOf(idx) is VideoOutputFit.Crop or VideoOutputFit.Subject && !focus.Pad;
            CanvasFitRect rect = CanvasFitGeometry.For(
                media.Width, media.Height, canvas.Width, canvas.Height, cover, focus.X, focus.Y, focus.Pad);
            cover = cover && (rect.Width > canvas.Width + 1e-9 || rect.Height > canvas.Height + 1e-9);
            bool pads = !cover && (rect.OffsetX > 0.5 || rect.OffsetY > 0.5);
            sources[idx] = new AnchorSourceFit(
                media.Width, media.Height, canvas.Width, canvas.Height, cover, focus.X, focus.Y, pads,
                inputProfiles?.GetValueOrDefault(idx) ?? requestedProfiles?.GetValueOrDefault(idx));
        }

        return new AnchorCanvasFit(
            canvas.Width, canvas.Height, Math.Max(1, canonical.FpsNum), Math.Max(1, canonical.FpsDen),
            canonical.AudioSampleRateHz ?? 48000,
            config.CanvasFill == VideoCanvasFill.Blur ? "Blur" : "Black",
            config.MuteSourceAudio,
            sources);
    }

    private static VideoAnalysisMedia SourceMedia(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.Media ?? artifact.Media;
}
