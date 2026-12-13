using System.Text.Json;
using System.Text.Json.Nodes;
using ReelBolt.Shared.Editing;
using ReelBolt.Shared.Workflows;
using ReelBolt.Shared.Workflows.RunTimeline;
using ReelBolt.WorkflowEngine.Execution.StepExecutors;
using ReelBolt.WorkflowEngine.Services.Video;

namespace ReelBolt.WorkflowEngine.Services.Video.Timeline;

/// <summary>
/// The program canvas and each source's fit into it, resolved exactly as the compile resolves them
/// (<see cref="SourceResolutionCanvas"/>, <see cref="SourceFitPlanner"/>, <see cref="CropFocusResolver"/>), so the run
/// timeline document starts on the compile's canvas and every clip is laid where the compile's fit put it. A generated clip an alternation
/// cuts to is left out of the canvas choice and always cover-fit, as the compile normalises it.
/// </summary>
public static class RunTimelineCanvasFit
{
    /// <summary>The planning step output member holding the canvas fit the step folded its run timeline with.</summary>
    public const string Member = "canvasFit";

    private static readonly JsonSerializerOptions KeptJson = new(JsonSerializerDefaults.Web);

    /// <summary>Writes the fit into <paramref name="output"/> so every later fold of the run starts on the same canvas.</summary>
    public static void Write(JsonObject output, AnchorCanvasFit fit) =>
        output[Member] = JsonSerializer.SerializeToNode(fit, KeptJson);

    /// <summary>The kept canvas fit of a planning step output, or null when it has none or it is unreadable; a non-positive size or rate is refused whole.</summary>
    public static AnchorCanvasFit? Read(string? outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson)) return null;
        try
        {
            if (JsonNode.Parse(outputJson) is not JsonObject o || o[Member] is not JsonObject node) return null;
            AnchorCanvasFit? fit = node.Deserialize<AnchorCanvasFit>(KeptJson);
            return fit is { Width: > 0, Height: > 0, FpsNum: > 0, FpsDen: > 0, SampleRateHz: > 0, Sources: not null } && !string.IsNullOrWhiteSpace(fit.Fill)
                && fit.Sources.Values.All(s => s is { SourceWidth: > 0, SourceHeight: > 0, CanvasWidth: > 0, CanvasHeight: > 0 })
                ? fit : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AnchorCanvasFit? Build(
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        IReadOnlyList<AnchorResolvedSpan> spans,
        int? chosenResolution,
        IReadOnlyDictionary<int, string>? inputProfiles,
        out string? errorCode,
        out string? error)
    {
        errorCode = null;
        error = null;
        List<(int SourceIndex, double Start, double End)> windows = [.. spans
            .Where(s => !AnchorResolvedSpanKinds.IsGenerated(s.Kind) && s.Purpose != AnchorResolvedSpanKinds.AlternationPurpose)
            .Select(s => (s.SourceIndex, s.SourceStartSec, s.SourceEndSec))];
        IReadOnlyList<int> alternationSources = [.. spans
            .Where(s => s.Purpose == AnchorResolvedSpanKinds.AlternationPurpose)
            .Select(s => s.SourceIndex)
            .Distinct()];
        if (windows.Count == 0)
            return null;

        VideoAnalysisMedia canonical = RunTimelinePlanner.SelectCanonicalMedia(
            artifact, [.. windows.Select(w => w.SourceIndex).Distinct()], windows[0].SourceIndex);
        (int Width, int Height)? fixedCanvas = SourceResolutionCanvas.CanvasFor(
            config.OutputFormat, config.Mode == RunTimelineMode.Reencode ? chosenResolution : null, canonical);
        VideoAnalysisMedia canvas = fixedCanvas is { } fc ? canonical with { Width = fc.Width, Height = fc.Height } : canonical;

        SourceFitPlan plan = SourceFitPlanner.Plan(
            config, artifact, windows, idx => SourceMedia(artifact, idx), canvas, fixedCanvas is not null,
            FollowSubjectExpander.ReframedSources(config, artifact));
        if (plan.ErrorCode is not null)
        {
            errorCode = plan.ErrorCode;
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
                errorCode = expansion.ErrorCode;
                error = expansion.ErrorMessage;
                return null;
            }
        }

        Dictionary<int, AnchorSourceFit> sources = [];
        foreach (int idx in windows.Select(w => w.SourceIndex).Distinct())
        {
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
                inputProfiles?.GetValueOrDefault(idx));
        }

        foreach (int idx in alternationSources)
        {
            VideoAnalysisMedia media = SourceMedia(artifact, idx);
            CanvasFitRect rect = CanvasFitGeometry.For(media.Width, media.Height, canvas.Width, canvas.Height, true, CropFocus.Centre.X, CropFocus.Centre.Y, false);
            bool cover = rect.Width > canvas.Width + 1e-9 || rect.Height > canvas.Height + 1e-9;
            sources[idx] = new AnchorSourceFit(
                media.Width, media.Height, canvas.Width, canvas.Height, cover, CropFocus.Centre.X, CropFocus.Centre.Y, !cover && (rect.OffsetX > 0.5 || rect.OffsetY > 0.5));
        }

        return new AnchorCanvasFit(
            canvas.Width, canvas.Height, Math.Max(1, canonical.FpsNum), Math.Max(1, canonical.FpsDen),
            canonical.AudioSampleRateHz ?? 48000,
            config.CanvasFill == VideoCanvasFill.Blur ? "Blur" : "Black",
            config.MuteSourceAudio,
            sources);
    }

    /// <summary>The fit with the sound of each of <paramref name="mutedSources"/> dropped, as the compile drops a muted generated plate's own sound.</summary>
    public static AnchorCanvasFit? WithMutedSources(AnchorCanvasFit? fit, IReadOnlySet<int> mutedSources) =>
        fit is null || mutedSources.Count == 0
            ? fit
            : fit with { Sources = fit.Sources.ToDictionary(s => s.Key, s => mutedSources.Contains(s.Key) ? s.Value with { MuteAudio = true } : s.Value) };

    private static VideoAnalysisMedia SourceMedia(VideoAnalysisArtifact artifact, int sourceIndex) =>
        artifact.Sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex)?.Media ?? artifact.Media;
}
