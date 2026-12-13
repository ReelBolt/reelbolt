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
    /// <summary>
    /// Measures, for every kept shot that carries a caption, the caption's bottom band and the
    /// mirrored top band on one canvas-fitted frame (<see cref="CaptionPlacementProbe"/>) and marks
    /// the cues over a shot whose bottom is busy with its own text as <c>AtTop</c>. Soft-failure:
    /// a frame that cannot be measured leaves its cues where they were.
    /// </summary>
    private async Task<(List<ResolvedCaptionCue> Cues, int Moved, int Hidden)> PlaceCaptionsAwayFromTextAsync(
        IMediaWorkspace workspace,
        List<ResolvedCaptionCue> cues, OutputTimeline timeline, IReadOnlyList<ResolvedSpan> spans,
        IReadOnlyDictionary<int, string> localPathBySource, VideoAnalysisArtifact artifact, VideoAnalysisMedia canvas,
        bool sourcesFitToCanvas, bool coverFit, IReadOnlyDictionary<int, CropFocus> cropFocus,
        RunTimelineStepConfig config, CancellationToken ct)
    {
        CaptionLayout layout = CaptionLayout.Resolve(canvas.Width, canvas.Height, config.CaptionStyle, config.CaptionFontSizePct, config.CaptionPosition);
        if (layout.Position != CaptionPosition.Bottom)
            return (cues, 0, 0);
        var (bottomBand, topBand) = CaptionPlacementProbe.Bands(layout);
        TimeSpan probeTimeout = TimeSpan.FromSeconds(30);

        var upByPlacement = new Dictionary<int, bool>();
        var hiddenPlacements = new HashSet<int>();
        foreach (TimelinePlacement placement in timeline.Placements)
        {
            if (!cues.Any(c => c.OutputStartSec < placement.OutputEndSec && c.OutputEndSec > placement.OutputStartSec))
                continue;
            if (placement.SpanIndex < 0 || placement.SpanIndex >= spans.Count)
                continue;
            ResolvedSpan span = spans[placement.SpanIndex];
            if (!localPathBySource.TryGetValue(span.SourceIndex, out string? path))
                continue;

            double length = placement.OutputEndSec - placement.OutputStartSec;
            string? fit = sourcesFitToCanvas
                ? BuildCanvasFitFilter(GetSourceMedia(artifact, span.SourceIndex), canvas, coverFit, cropFocus.GetValueOrDefault(span.SourceIndex))
                : null;
            // A designed composition (a Remotion render) animates its own type in and out, so one
            // frame can miss it: measure three and keep each band's busiest reading. Footage keeps
            // the single middle frame it always had.
            bool composition = artifact.Sources?.FirstOrDefault(si => si.SourceIndex == span.SourceIndex)?.IsComposition == true;
            double[] fractions = composition ? [0.25, 0.5, 0.75] : [0.5];
            try
            {
                double? bottom = null, top = null;
                foreach (double fraction in fractions)
                {
                    double atSec = span.SnappedStart + length * fraction;
                    VideoToolResult b = await workspace.RunFfmpegAsync(
                        CaptionPlacementProbe.BandArgs(path, atSec, fit, bottomBand.Top, bottomBand.Height), probeTimeout, ct);
                    VideoToolResult t = await workspace.RunFfmpegAsync(
                        CaptionPlacementProbe.BandArgs(path, atSec, fit, topBand.Top, topBand.Height), probeTimeout, ct);
                    if (b.Succeeded && t.Succeeded &&
                        CaptionPlacementProbe.ParseDensity(b.StdErr) is double bd &&
                        CaptionPlacementProbe.ParseDensity(t.StdErr) is double td)
                    {
                        bottom = Math.Max(bottom ?? 0, bd);
                        top = Math.Max(top ?? 0, td);
                    }
                }

                if (bottom is double bottomDensity && top is double topDensity)
                {
                    if (composition && CaptionPlacementProbe.BothBusy(bottomDensity, topDensity))
                        hiddenPlacements.Add(placement.SpanIndex);
                    else
                        upByPlacement[placement.SpanIndex] = CaptionPlacementProbe.ShouldMoveUp(bottomDensity, topDensity);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Measuring the caption band of span {Span} failed; its captions stay at the bottom.", placement.SpanIndex);
            }
        }

        int moved = 0, hidden = 0;
        var placed = new List<ResolvedCaptionCue>(cues.Count);
        foreach (ResolvedCaptionCue c in cues)
        {
            TimelinePlacement? under = timeline.Placements.FirstOrDefault(p => c.OutputStartSec >= p.OutputStartSec - 1e-6 && c.OutputStartSec < p.OutputEndSec);
            if (under is not null && hiddenPlacements.Contains(under.SpanIndex))
            {
                hidden++;
                continue;
            }

            bool up = under is not null && upByPlacement.TryGetValue(under.SpanIndex, out bool u) && u;
            if (up)
                moved++;
            placed.Add(up ? c with { AtTop = true } : c);
        }

        return (placed, moved, hidden);
    }

    /// <summary>The SRT and VTT text of one compile's transcript cues.</summary>
    internal sealed record SubtitleFileSet(string Srt, string Vtt, int CueCount);

    /// <summary>
    /// Cuts the caption lines for <see cref="CaptionSource.Transcript"/> from the analysis artifact: one line per
    /// transcript segment that survived the cut, timed on the OUTPUT timeline, with the translation (when the config
    /// names a translation step) swapped in for the text. Soft about the translation: an unreadable or missing one
    /// leaves the original words and says so in the returned info node.
    /// </summary>
    private static (List<CaptionSourceLine> Lines, JsonObject Info) ResolveTranscriptCaptionSources(
        StepExecutionContext context, RunTimelineStepConfig config, VideoAnalysisArtifact artifact, OutputTimeline timeline)
    {
        var info = new JsonObject { ["segmentCount"] = artifact.Segments.Count };

        IReadOnlyDictionary<string, string>? translations = null;
        if (config.CaptionTranslationStepOrder is int translationStep)
        {
            StepOutputHistoryEntry? entry = context.StepOutputHistory?.LastOrDefault(h => h.StepOrder == translationStep);
            if (entry is null || string.IsNullOrEmpty(entry.Output))
            {
                info["translation"] = "step_output_not_found";
            }
            else
            {
                HashSet<string> known = new(artifact.Segments.Select(sg => sg.Id), StringComparer.Ordinal);
                (translations, string? error) = CaptionTranslations.Parse(entry.Output, known);
                info["translation"] = error ?? "applied";
            }
        }

        TranscriptCaptionLinesResult result = TranscriptCaptionLines.Build(
            artifact.Segments, artifact.Words,
            sg => timeline.MapWindowToPortions(sg.StartSec, sg.EndSec, sg.SourceIndex),
            translations,
            text => CaptionTextSanitizer.Sanitize(text, TranscriptCaptionLines.MaxLineChars));

        info["cutAwayCount"] = result.CutAwayCount;
        if (translations is not null)
        {
            info["translatedCount"] = result.TranslatedCount;
            info["untranslatedCount"] = result.UntranslatedCount;
        }

        return (result.Lines.ToList(), info);
    }

    /// <summary>SRT and VTT from the transcript lines, always cut in the plain subtitle style whatever is burned (a word-per-cue Punch file is no subtitle file).</summary>
    private static SubtitleFileSet? BuildSubtitleFiles(RunTimelineStepConfig config, List<CaptionSourceLine> lines, JsonObject node)
    {
        CaptionCueBuildResult cues = CaptionCueBuilder.Build(CaptionStyle.Subtitle, lines, Math.Max(config.CaptionMaxCharsPerCue, SubtitleCueFit.MaxCharsPerLine), 5000);
        IReadOnlyList<ResolvedCaptionCue> fitted = SubtitleCueFit.Apply(cues.Cues);
        if (fitted.Count == 0)
            return null;

        node["subtitleFiles"] = new JsonObject { ["cueCount"] = fitted.Count, ["formats"] = new JsonArray("srt", "vtt") };
        return new SubtitleFileSet(SubtitleFiles.Srt(fitted), SubtitleFiles.Vtt(fitted), fitted.Count);
    }

    // ---- Burned captions (see docs/voiceover.md "Captions"): purely soft-failure. ----

    private async Task<(List<ResolvedCaptionCue> Cues, JsonObject Node, string? BlockedMessage, SubtitleFileSet? Files)> ResolveCaptionsAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        List<CaptionSourceLine> captionSources,
        JsonObject? voiceoverNode,
        IMediaWorkspace workspace,
        CancellationToken ct,
        JsonObject? transcriptInfo = null)
    {
        var node = new JsonObject
        {
            ["enabled"] = true,
            ["applied"] = false,
            ["style"] = config.CaptionStyle.ToString(),
            ["cueCount"] = 0
        };

        bool fromTranscript = config.CaptionSource == CaptionSource.Transcript;
        if (fromTranscript)
        {
            // Only present for the transcript source, so the default node keeps its exact shape.
            node["source"] = "Transcript";
            if (transcriptInfo is not null)
                node["transcript"] = transcriptInfo;
        }
        else if (!config.EnableVoiceover || voiceoverNode is null)
        {
            node["reason"] = "voiceover_not_enabled";
            return ([], node, null, null);
        }

        if (captionSources.Count == 0)
        {
            node["reason"] = fromTranscript ? "no_transcript_lines" : "no_applied_voiceover_lines";
            return ([], node, null, null);
        }

        // Content moderation: every caption source text is screened ONCE, before the
        // availability probes run and before any scratch text file or filter argv is built.
        // Review and Unavailable proceed; only a Block fails the compile.
        string? blocked = await ScreenGeneratedTextChunksAsync(
            context,
            string.Join("\n", captionSources.Select(l => l.Text).Where(t => !string.IsNullOrWhiteSpace(t))),
            "Run timeline captions");
        if (blocked is not null)
        {
            node["blocked"] = true;
            node["reason"] = "content_blocked";
            return ([], node, blocked, null);
        }

        // Subtitle files (SRT + VTT) for the transcript source: cut from the same lines, whichever renderer
        // burns them, so they are produced even when this host cannot draw the captions.
        SubtitleFileSet? subtitleFiles = fromTranscript ? BuildSubtitleFiles(config, captionSources, node) : null;

        // Renderer: libass (the ass filter) whenever this ffmpeg build has it; drawtext only as a
        // degrade, recorded so a plainer caption is never a silent surprise.
        bool useLibass = await IsAssAvailableAsync(ct);
        if (!useLibass && !await IsDrawtextAvailableAsync(ct))
        {
            node["reason"] = "drawtext_unavailable";
            node["degradeReason"] = "libass_unavailable";
            return ([], node, null, subtitleFiles);
        }

        node["renderer"] = useLibass ? "libass" : "drawtext";
        if (!useLibass)
            node["degradeReason"] = "libass_unavailable";

        CaptionRenderSettings settings = ResolveCaptionRenderSettings(config, workspace);
        node["font"] = settings.Face.Family;
        if (settings.FontFallbackReason is not null)
            node["fontFallback"] = settings.FontFallbackReason;
        node["position"] = CaptionLayout.Resolve(1920, 1080, config.CaptionStyle, config.CaptionFontSizePct, config.CaptionPosition).Position.ToString();

        node["fontSize"] = CaptionLayout.IsAutoSize(config.CaptionFontSizePct) ? "auto" : "explicit";
        if (settings.ColorFallbacks.Count > 0)
            node["colorFallbacks"] = new JsonArray(settings.ColorFallbacks.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());

        // The producer's text is already sanitized; this second pass is defense in depth. libass
        // gets the caption allowlist (punctuation narration needs — commas, apostrophes — kept,
        // since the text only ever reaches an ASS file and is escaped there too); drawtext keeps
        // the overlay allowlist it has always had.
        List<CaptionSourceLine> sanitized = captionSources
            .Select(l => l with
            {
                Text = useLibass ? CaptionTextSanitizer.Sanitize(l.Text, 400) : OverlayTextSanitizer.Sanitize(l.Text, 400)
            })
            .ToList();

        CaptionCueBuildResult built = CaptionCueBuilder.Build(
            config.CaptionStyle, sanitized, config.CaptionMaxCharsPerCue, config.MaxCaptionCues);

        var droppedArray = new JsonArray();
        foreach ((string lineId, string reason) in built.Dropped)
            droppedArray.Add(new JsonObject { ["lineId"] = lineId, ["reason"] = reason });
        node["dropped"] = droppedArray;
        if (built.Truncated)
            node["truncated"] = true;

        // Reading-comfort timing for the plain subtitle styles (the word-timed Karaoke and Punch keep theirs).
        if (fromTranscript && config.CaptionStyle is CaptionStyle.Subtitle or CaptionStyle.Bold)
        {
            built = built with { Cues = SubtitleCueFit.Apply(built.Cues) };
        }

        if (built.Cues.Count == 0)
        {
            node["reason"] = built.Dropped.Count > 0 && built.Dropped.All(d => d.Reason == CaptionCueBuilder.NoWordAlignmentReason)
                ? "no_word_alignment"
                : "no_cues";
            return ([], node, null, subtitleFiles);
        }

        // Text never enters the filter string. libass: the whole script is written at encode time
        // (BuildCaptionsFilter), once the canvas size it is laid out for is known. drawtext: each
        // cue's text (and Karaoke prefix) goes to its own scratch file, referenced through
        // textfile=.
        if (!useLibass)
        {
            foreach (ResolvedCaptionCue cue in built.Cues)
            {
                await WriteWorkspaceTextAsync(
                    workspace, CaptionFilterBuilder.SlotFileName(CaptionFilterBuilder.MainTextSlot(cue.CueIndex)), cue.Text, ct);
                if (!string.IsNullOrEmpty(cue.HighlightPrefix))
                {
                    await WriteWorkspaceTextAsync(
                        workspace,
                        CaptionFilterBuilder.SlotFileName(CaptionFilterBuilder.HighlightSlot(cue.CueIndex)),
                        cue.HighlightPrefix,
                        ct);
                }
            }
        }

        var cueArray = new JsonArray();
        foreach (ResolvedCaptionCue cue in built.Cues)
        {
            cueArray.Add(new JsonObject
            {
                ["lineId"] = cue.LineId,
                ["outputStartSec"] = cue.OutputStartSec,
                ["outputEndSec"] = cue.OutputEndSec,
                ["chars"] = cue.Text.Length
            });
        }

        node["applied"] = true;
        node["cueCount"] = built.Cues.Count;
        node["lineCount"] = sanitized.Count - built.Dropped.Count(d => d.Reason != CaptionCueBuilder.MaxCuesExceededReason);
        node["cues"] = cueArray;
        return (built.Cues.ToList(), node, null, subtitleFiles);
    }

    /// <summary>The caption settings resolved from config once: validated colours (an unknown colour falls back to the style default and is reported), and the bundled font actually present.</summary>
    private sealed record CaptionRenderSettings(
        string FontColor,
        string BoxColor,
        string HighlightColor,
        CaptionFontFace Face,
        string? FontFallbackReason,
        IReadOnlyList<string> ColorFallbacks);

    private CaptionRenderSettings ResolveCaptionRenderSettings(RunTimelineStepConfig config, IMediaWorkspace workspace)
    {
        List<string> fallbacks = [];
        string Pick(string? value, string fallback, string field, bool allowNone)
        {
            if (allowNone && string.Equals(value, "none", StringComparison.OrdinalIgnoreCase))
                return "none";
            if (CaptionColor.TryParse(value, out _))
                return value!.Trim();
            fallbacks.Add(field);
            return fallback;
        }

        string font = Pick(config.CaptionFontColor, "white", "captionFontColor", allowNone: false);
        string box = Pick(config.CaptionBoxColor, "black@0.6", "captionBoxColor", allowNone: true);
        string highlight = Pick(config.CaptionHighlightColor, "yellow", "captionHighlightColor", allowNone: false);
        (CaptionFontFace face, string? fontFallback) = CaptionFontCatalog.Resolve(config.CaptionFont, config.CaptionStyle, workspace.IsRemoteSession ? null : _options.CaptionFontsDir);
        return new CaptionRenderSettings(font, box, highlight, face, fontFallback, fallbacks);
    }

    // ---- Pickups (see docs/voiceover.md "Pickups"): purely soft-failure, exactly like the
    // narration lines above. A pickup line names the transcript segment it repairs through its
    // `anchorId` ("t{n}"); the segment's SOURCE window is resolved from the analysis artifact —
    // never from a number the model wrote — mapped through the cut, and the pickup plays from the
    // mapped start while the source dialogue is muted for exactly that window. ----

    private async Task<(List<ResolvedVoiceoverLine> Lines, List<(double Start, double End)> MuteWindows, JsonObject Node)> ResolvePickupsAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        OutputTimeline timeline,
        IMediaWorkspace workspace,
        CancellationToken ct)
    {
        var node = new JsonObject { ["enabled"] = true, ["applied"] = false, ["appliedLineCount"] = 0 };
        List<ResolvedVoiceoverLine> resolved = [];
        List<(double Start, double End)> muteWindows = [];
        var dropped = new JsonArray();
        var lineNodes = new JsonArray();

        if (!config.PickupVoiceoverStepOrder.HasValue)
        {
            node["reason"] = "pickup_step_not_configured";
            node["dropped"] = dropped;
            return (resolved, muteWindows, node);
        }

        StepOutputHistoryEntry? entry = context.StepOutputHistory?.FirstOrDefault(h => h.StepOrder == config.PickupVoiceoverStepOrder.Value);
        if (entry is null || string.IsNullOrEmpty(entry.Output))
        {
            node["reason"] = "pickup_step_not_found";
            node["dropped"] = dropped;
            return (resolved, muteWindows, node);
        }

        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(entry.Output, DecisionJsonOptions);
        }
        catch (JsonException)
        {
            node["reason"] = "pickup_output_invalid_json";
            node["dropped"] = dropped;
            return (resolved, muteWindows, node);
        }

        if (!root.TryGetProperty("view", out JsonElement view) || !view.TryGetProperty("lines", out JsonElement lines) ||
            lines.ValueKind != JsonValueKind.Array)
        {
            node["reason"] = "pickup_lines_not_found";
            node["dropped"] = dropped;
            return (resolved, muteWindows, node);
        }

        int declared = 0;
        foreach (JsonElement line in lines.EnumerateArray())
        {
            string? lineId = line.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(lineId))
                continue;
            declared++;

            string? anchorId = line.TryGetProperty("anchorId", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
            double durationSec = line.TryGetProperty("durationSec", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDouble() : 0;
            string? storageKey = line.TryGetProperty("storageKey", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : null;

            if (durationSec <= 0 || string.IsNullOrWhiteSpace(storageKey))
            {
                dropped.Add(new JsonObject { ["lineId"] = lineId, ["reason"] = "line_unusable" });
                continue;
            }

            // Only a transcript segment can be repaired: a pickup replaces the words of a take, and
            // only a `t{n}` has words. A shot or gap id is refused, never guessed at.
            VideoAnalysisSegment? segment = string.IsNullOrEmpty(anchorId)
                ? null
                : artifact.Segments.FirstOrDefault(sg => string.Equals(sg.Id, anchorId, StringComparison.Ordinal));
            if (segment is null)
            {
                dropped.Add(new JsonObject { ["lineId"] = lineId, ["reason"] = "anchor_not_a_transcript_segment", ["anchorId"] = anchorId });
                continue;
            }

            // The segment's OWN source clip: a pickup repairing a take in clip 3 lands in clip 3's
            // part of the program, never wherever source 0 happens to be at that second.
            (double Start, double End)? window = timeline.MapWindowToOutput(segment.StartSec, segment.EndSec, segment.SourceIndex);
            if (window is null)
            {
                dropped.Add(new JsonObject { ["lineId"] = lineId, ["reason"] = "segment_cut_away", ["anchorId"] = anchorId });
                continue;
            }

            try
            {
                string ext = UserMediaInputFormats.SafeExtension(storageKey, ".wav");
                string pickupVirtualPath = $"pickup-{lineId}{ext}";
                await workspace.StageAsync(storageKey, pickupVirtualPath, ct);
                string localPath = await workspace.MaterializeAsync(pickupVirtualPath, ct);
                MediaProbeResult probe = await _mediaProbe.ProbeAsync(workspace, pickupVirtualPath, ct);
                if (probe.DurationSec <= 0 || probe.AudioCodec is null)
                    throw new InvalidOperationException("Pickup line has no audio stream or zero duration.");

                resolved.Add(new ResolvedVoiceoverLine(
                    LineId: $"pickup:{lineId}",
                    ProjectFileId: Guid.Empty,
                    FileName: storageKey,
                    LocalPath: localPath,
                    OutputStartSec: window.Value.Start,
                    PlayDurationSec: durationSec,
                    GainLinear: 1.0,
                    RemoteVoiceId: (line.TryGetProperty("voiceId", out JsonElement pickupVoice) && pickupVoice.ValueKind == JsonValueKind.String ? pickupVoice.GetString() : null) ?? StepRecordedVoice(root),
                    ProjectVoiceId: line.TryGetProperty("voiceId", out JsonElement ownVoice) && ownVoice.ValueKind == JsonValueKind.String && ownVoice.GetString() != StepRecordedVoice(root)
                        ? null : StepRecordedProjectVoice(root),
                    VoiceProject: line.TryGetProperty("voiceProject", out JsonElement pickupProject) && pickupProject.ValueKind == JsonValueKind.String ? pickupProject.GetString() : null));
                muteWindows.Add(window.Value);
                lineNodes.Add(new JsonObject
                {
                    ["lineId"] = lineId,
                    ["anchorId"] = anchorId,
                    ["outputStartSec"] = Math.Round(window.Value.Start, 3),
                    ["outputEndSec"] = Math.Round(window.Value.End, 3),
                    ["playDurationSec"] = Math.Round(durationSec, 3),
                    // A pickup longer than the take it replaces runs over the next words; reported,
                    // never silently trimmed — the reviewer reads it exactly like a narration overflow.
                    ["overflowSec"] = Math.Round(Math.Max(0, durationSec - (window.Value.End - window.Value.Start)), 3)
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Run timeline step {StepOrder}: pickup line {LineId} could not be resolved.", context.Step.StepOrder, lineId);
                dropped.Add(new JsonObject { ["lineId"] = lineId, ["reason"] = "line_download_or_probe_failed" });
            }
        }

        node["lineCount"] = declared;
        node["appliedLineCount"] = resolved.Count;
        node["applied"] = resolved.Count > 0;
        node["lines"] = lineNodes;
        node["dropped"] = dropped;
        if (declared > 0 && resolved.Count == 0)
            node["reason"] = "all_pickups_unavailable";
        // Lipsync is not available in this wave (see docs/voiceover.md "Pickups and dubs"): the
        // picture under a pickup or a dub is the original take, mouth and all. Stated on the node
        // so a reviewer never has to infer it.
        node["lipsync"] = new JsonObject { ["applied"] = false, ["reason"] = "lipsync_not_available" };
        return (resolved, muteWindows, node);
    }
}
