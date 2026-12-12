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
    /// The output video encode, shared by both re-encode paths: codec, quality, and the settings
    /// that make the file play everywhere rather than only in desktop players.
    ///
    /// <para>
    /// <b>4:2:0, standard range, always.</b> Without an explicit pixel format ffmpeg encodes
    /// whatever the filtergraph happens to end in. A plain compile ended in full-range
    /// <c>yuvj420p</c>, and once tracked inserts ran their compositing in planar RGB (to keep
    /// <c>blend</c> out of YUV) the encoder followed the graph to <c>yuvj444p</c> — H.264's
    /// "High 4:4:4 Predictive" profile, which phone hardware decoders do not implement: the
    /// project's own renders played in a desktop player and were refused by WhatsApp. Converting
    /// here is a real range conversion, not a relabel (measured: a wall pixel (170,180,182) in the
    /// full-range 4:4:4 render reads (169,177,182) after).
    /// </para>
    /// <para>
    /// <b><c>+faststart</c></b> moves the MP4 index to the front so a phone or messenger can start
    /// playing before the whole file arrives, and HEVC is tagged <c>hvc1</c>, the only tag Apple
    /// players (and WhatsApp) accept for H.265 in MP4 — ffmpeg's default <c>hev1</c> is refused.
    /// </para>
    /// </summary>
    internal static void AddOutputVideoArgs(
        List<string> args, string videoCodec, int crf, string preset, bool tagBt709 = false,
        TimelineRenderRateControl? rateControl = null, int? videoBitrateKbps = null)
    {
        args.Add("-c:v"); args.Add(videoCodec);
        if (rateControl == TimelineRenderRateControl.Average && videoBitrateKbps is { } avg)
        {
            args.Add("-b:v"); args.Add(FfmpegArgvFormat.Number(avg) + "k");
            args.Add("-maxrate"); args.Add(FfmpegArgvFormat.Number(avg * 3L / 2) + "k");
            args.Add("-bufsize"); args.Add(FfmpegArgvFormat.Number(avg * 2L) + "k");
        }
        else
        {
            args.Add("-crf"); args.Add(FfmpegArgvFormat.Number(crf));
            if (rateControl == TimelineRenderRateControl.Capped && videoBitrateKbps is { } cap)
            {
                args.Add("-maxrate"); args.Add(FfmpegArgvFormat.Number(cap) + "k");
                args.Add("-bufsize"); args.Add(FfmpegArgvFormat.Number(cap * 2L) + "k");
            }
        }
        args.Add("-preset"); args.Add(preset);
        args.Add("-pix_fmt"); args.Add("yuv420p");
        args.Add("-color_range"); args.Add("tv");
        if (tagBt709)
            args.AddRange(HdrToneMap.Bt709OutputTags);
        if (string.Equals(videoCodec, "libx265", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("-tag:v"); args.Add("hvc1");
        }

        args.Add("-movflags"); args.Add("+faststart");
    }

    /// <summary>
    /// The single-source select path's fit into a fixed platform canvas: scale to COVER and
    /// centre-crop (<paramref name="cover"/>, OutputFit=Crop), or scale to fit and centre on black
    /// (OutputFit=Pad). The same arithmetic <see cref="SourceCanvasFit.For"/> mirrors for geometry
    /// and the segmented path's per-span normalization uses. Null when the source already is the
    /// canvas size — nothing to do.
    /// </summary>
    internal static string? BuildCanvasFitFilter(VideoAnalysisMedia source, VideoAnalysisMedia canvas, bool cover, CropFocus? focus = null)
    {
        int cw = Math.Max(2, canvas.Width) - Math.Max(2, canvas.Width) % 2;
        int ch = Math.Max(2, canvas.Height) - Math.Max(2, canvas.Height) % 2;
        if (source.Width == cw && source.Height == ch)
            return null;

        return cover && focus is not { Pad: true }
            ? $"scale={cw}:{ch}:force_original_aspect_ratio=increase,{CoverCropFilter(cw, ch, focus)},setsar=1"
            : $"scale={cw}:{ch}:force_original_aspect_ratio=decrease,pad={cw}:{ch}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1";
    }

    /// <summary>
    /// The single-source picture cut. Variable-frame-rate sources: renumbering the kept frames at a
    /// constant rate shortens the picture by every missing frame and gives a span with no frame nothing.
    /// Normalizing to the probed rate FIRST (start_time=0 anchors the first frame, tpad holds the last
    /// one) makes every span hold its frames; trim bounds the hold so a long source is not padded past
    /// the last span (two frames of slop, so the bound never decides which frames the select keeps). A
    /// constant-rate source passes through fps untouched (byte-identical output, measured). A null
    /// <paramref name="normalizeRate"/> (no usable probed rate) keeps the plain select. Pure.
    /// </summary>
    internal static string BuildSelectCutFilter(IReadOnlyList<ResolvedSpan> spans, string? normalizeRate)
    {
        string head = normalizeRate is null || spans.Count == 0
            ? ""
            : VfrNormalize.Head(normalizeRate, spans.Max(sp => sp.SnappedEnd));
        return head + $"select='{BetweenTermsOf(spans)}',setpts=N/FRAME_RATE/TB";
    }

    internal static string BetweenTermsOf(IReadOnlyList<ResolvedSpan> spans) => string.Join("+", spans.Select(s =>
        $"gte(t,{FfmpegArgvFormat.Number(s.SnappedStart)})*lt(t,{FfmpegArgvFormat.Number(s.SnappedEnd)})"));

    internal static string SegmentLengthSuffix(ResolvedSpan span, int fpsNum = 0, int fpsDen = 1)
    {
        if (span.EndFrame <= span.StartFrame)
            return string.Empty;
        // Dynamics speed ramp: the window is retimed (video only; the span is muted) and put back on the canvas rate.
        string retime = span.Speed == 1.0
            ? ""
            : $",setpts=PTS/{FfmpegArgvFormat.Number(span.Speed)}" + (fpsNum > 0 && fpsDen > 0 ? $",fps={fpsNum}/{fpsDen}" : "");
        string length = FfmpegArgvFormat.Number(span.OutputDurationSec);
        // Dynamics flash: one program frame filled white or black; n counts this span's own frames from 0.
        string flashes = span.Flashes is not { Count: > 0 } fl
            ? ""
            : string.Concat(fl.Select(f =>
                ",drawbox=x=0:y=0:w=iw:h=ih:color=" + (f.Color == "black" ? "black" : "white") +
                ":t=fill:enable='eq(n," + f.Frame.ToString(CultureInfo.InvariantCulture) + ")'"));
        return $"{retime},tpad=stop_mode=clone:stop_duration={length},trim=end={length}{flashes}{WhipFilters(span, fpsNum, fpsDen)}";
    }

    /// <summary>
    /// The duration-neutral whip around a cut (<see cref="ResolvedSpan.WhipOutFrames"/> last frames, <see cref="ResolvedSpan.WhipInFrames"/> first
    /// frames): a horizontal blur and a slide that grows toward the cut on the outgoing side and eases off after it. The cut stays one cut,
    /// no overlap shifts a later frame, so beat sync keeps every cut on its beat. Whole frames only; n counts the span's own frames from 0.
    /// </summary>
    internal static string WhipFilters(ResolvedSpan span, int fpsNum, int fpsDen)
    {
        if (span.WhipWord is null || (span.WhipOutFrames <= 0 && span.WhipInFrames <= 0) || fpsNum <= 0 || fpsDen <= 0)
            return string.Empty;

        string Blur = $"gblur=sigma={FfmpegArgvFormat.Number(WhipBlurSigma)}:sigmaV=0:steps=2";
        double direction = string.Equals(span.WhipWord, "WhipRight", StringComparison.Ordinal) ? -1.0 : 1.0;
        string Hpos(double position) => FfmpegArgvFormat.Number(Math.Round(((position % 1.0) + 1.0) % 1.0, 5));
        var parts = new List<string>();
        if (span.WhipOutFrames > 0)
        {
            int total = (int)Math.Round(span.OutputDurationSec * fpsNum / fpsDen);
            int from = Math.Max(0, total - span.WhipOutFrames);
            double step = direction * 0.5 / span.WhipOutFrames;
            string gate = $"enable='gte(n,{from})'";
            parts.Add($",scroll=horizontal={FfmpegArgvFormat.Number(Math.Round(step, 5))}:hpos={Hpos(step)}:{gate},{Blur}:{gate}");
        }

        if (span.WhipInFrames > 0)
        {
            double step = direction * 0.5 / span.WhipInFrames;
            string gate = $"enable='lt(n,{span.WhipInFrames})'";
            parts.Add($",scroll=horizontal={FfmpegArgvFormat.Number(Math.Round(step, 5))}:hpos={Hpos(-step * span.WhipInFrames)}:{gate},{Blur}:{gate}");
        }

        return string.Concat(parts);
    }


    /// <summary>
    /// A cutaway's two filter lines: the clip's own branch and the overlay that shows it over the window. Cutaway-clip-start-1: the clip's
    /// frame 0 is placed on the window's start (the plain branch leaves the clip at its own t=0, so the overlay showed clip frame t at
    /// program time t and handed the picture back to the base at the clip's own length); a frame-snapped window opens and closes exactly
    /// on its frames (written half a frame early). eof_action=pass reverts to the base if the clip is shorter than the window.
    /// </summary>
    internal static (string Branch, string Overlay) BuildCutawayStage(
        string baseLabel, string sourceLabel, string outLabel, int inputIndex, ResolvedGeneratedClip cutaway,
        int canvasWidth, int canvasHeight, int fpsNum, int fpsDen)
    {
        double halfFrameSec = cutaway.FrameSnapped ? 0.5 * fpsDen / fpsNum : 0;
        string start = FfmpegArgvFormat.Number(cutaway.OutputStartSec - halfFrameSec);
        string end = FfmpegArgvFormat.Number(cutaway.OutputEndSec - halfFrameSec);
        return (
            // QA-DYN-43: the clip's frame 0 sits on the window's first FRAME (a whole frame count, not planned seconds), stamped a quarter frame
            // early in microsecond ticks. Stamped exactly on the frame, the clip's first frame landed a tick after the base frame's own stamp (the
            // concat truncates the base's stamps to microseconds), the overlay had no clip frame yet and passed one frame of the anchor: a
            // one-frame flash in front of the cutaway. A quarter frame is clear of that and nearer to its own base frame than to the one before.
            BuildGeneratedClipVideoBranch(inputIndex, sourceLabel, canvasWidth, canvasHeight, fpsNum, fpsDen, 0,
                cutaway.FrameSnapped ? (long)Math.Round(cutaway.OutputStartSec * fpsNum / fpsDen) : 0),
            $"{baseLabel}{sourceLabel}overlay=x=0:y=0:eof_action=pass:shortest=0:enable='between(t,{start},{end})'{outLabel}");
    }

    /// <summary>
    /// Builds a generated clip's video branch, normalized onto the canonical canvas (<paramref name="canvasWidth"/>
    /// x <paramref name="canvasHeight"/>, <paramref name="canvasFpsNum"/>/<paramref name="canvasFpsDen"/>,
    /// <c>yuv420p</c>) so it is concat-compatible with the program body's own spans and so a cutaway
    /// covers the frame exactly. Always fully normalized, even on a single-source compile where the
    /// per-span branches skip normalization: the generated clip's own encoded rate and dimensions
    /// are the generator's, not the source's.
    /// </summary>
    private static string BuildGeneratedClipVideoBranch(
        int inputIndex, string outputLabel, int canvasWidth, int canvasHeight, int canvasFpsNum, int canvasFpsDen, double startShiftSec = 0, long startShiftFrames = 0) =>
        $"[{inputIndex}:v]scale={canvasWidth}:{canvasHeight}:force_original_aspect_ratio=decrease," +
        $"pad={canvasWidth}:{canvasHeight}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1," +
        $"fps={canvasFpsNum}/{canvasFpsDen},format=yuv420p," +
        (startShiftFrames > 0
            // Microsecond ticks, a quarter frame early (see BuildCutawayStage): the base's stamps are truncated to microseconds by the concat, so
            // a stamp exactly on the frame can land a hair after the base's own and the overlay would pass one frame of the anchor.
            ? $"settb=AVTB,setpts=PTS-STARTPTS+{((long)Math.Round((startShiftFrames - 0.25) * canvasFpsDen / canvasFpsNum * 1_000_000.0)).ToString(CultureInfo.InvariantCulture)}"
            : "setpts=PTS-STARTPTS" + (startShiftSec > 0 ? $"+{FfmpegArgvFormat.Number(startShiftSec)}/TB" : "")) + outputLabel;

    // ---------------------------------------------------------------------
    // Validation / sanitization helpers
    // ---------------------------------------------------------------------

    internal static string SanitizeOutputFileName(string? raw)
    {
        string candidate = string.IsNullOrWhiteSpace(raw) ? "edited" : raw!;
        string cleaned = Regex.Replace(candidate, "[^A-Za-z0-9._-]", "_").Trim('.', '_', '-');
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = "edited";

        if (cleaned.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            return cleaned;

        string withoutExt = Path.GetFileNameWithoutExtension(cleaned);
        if (string.IsNullOrWhiteSpace(withoutExt))
            withoutExt = "edited";

        return withoutExt + ".mp4";
    }

    /// <summary>
    /// The compile's C1 <c>warnings</c> — plain-language problems a customer must see even though
    /// the render completed. Each is <c>{ code, message }</c>; the caller emits the array only when
    /// it is non-empty. Also builds the <c>length</c> node when a target length was asked for.
    /// Pure, so every code is unit-testable without an encode.
    /// </summary>
    internal static List<JsonObject> BuildCompileWarnings(
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        JsonObject? voiceoverNode,
        bool musicApplied,
        int sfxAppliedCount,
        bool soundPlaced,
        bool programHasAudio,
        double finalOutputSec,
        out JsonObject? lengthNode,
        double beatSyncTrimmedSec = 0,
        double keptSentencesOverrunSec = 0)
    {
        var warnings = new List<JsonObject>();
        static JsonObject Warning(string code, string message) => new() { ["code"] = code, ["message"] = message };

        // Narration: declared lines that are not in the render. More than half missing is its own
        // code — that is a different video from the one the customer asked for, and the review
        // loop fails it (ReviewLoopStepExecutor.ApplyNarrationMostlyDroppedCap).
        if (voiceoverNode is not null &&
            voiceoverNode["lineCount"] is JsonValue declaredNode && declaredNode.TryGetValue(out int declared) && declared > 0 &&
            voiceoverNode["appliedLineCount"] is JsonValue appliedNode && appliedNode.TryGetValue(out int applied) &&
            applied < declared)
        {
            int missing = declared - applied;
            warnings.Add(missing * 2 > declared
                ? Warning("narration_mostly_dropped",
                    $"Only {applied} of {declared} narration lines made it into the video, so most of the narration is missing. " +
                    "Run the workflow again; if it keeps happening, check the voice settings or shorten the script.")
                : Warning("narration_dropped",
                    $"{missing} of {declared} narration lines could not be placed in the video and will not be heard."));
        }

        // Defensive: every encode path now synthesizes a silent base for narration and effects, so
        // placed sound without a program audio track should be impossible.
        if (soundPlaced && !programHasAudio)
        {
            warnings.Add(Warning("no_program_audio",
                "Narration, music or sound effects were added, but the finished video has no sound track."));
        }

        if (config.EnableMusic && !musicApplied && config.MusicTrackProjectFileId is null &&
            (artifact.MusicCandidates is null || artifact.MusicCandidates.Count == 0))
        {
            warnings.Add(Warning("music_no_tracks",
                "Background music is turned on, but this project has no music to choose from. " +
                "Upload a music track (an audio file) to the project's files and run the workflow again."));
        }

        if (config.EnableSfx && sfxAppliedCount == 0 &&
            (artifact.SfxCandidates is null || artifact.SfxCandidates.Count == 0))
        {
            warnings.Add(Warning("sfx_no_clips",
                "Sound effects are turned on, but this project has no sound effects to choose from. " +
                "Upload short sound-effect audio files to the project's files and run the workflow again."));
        }

        lengthNode = null;
        if (config.TargetDurationSec > 0)
        {
            double target = config.TargetDurationSec;
            bool met = Math.Abs(finalOutputSec - target) <= target * TargetLengthTolerance;
            lengthNode = new JsonObject
            {
                ["targetSec"] = config.TargetDurationSec,
                ["actualSec"] = Math.Round(finalOutputSec, 3),
                ["met"] = met
            };
            if (!met)
            {
                string actualText = finalOutputSec.ToString("0.#", CultureInfo.InvariantCulture);
                // Cutting to the beat only ever removes time from the cut it was given (the editor's, or
                // the target-length fit's). When that removal alone is what put the video out of range,
                // say so: blaming the footage sent customers looking for clips they did not need.
                double lostToBeat = finalOutputSec < target ? Math.Max(0, beatSyncTrimmedSec) : 0;
                string lostText = lostToBeat.ToString("0.#", CultureInfo.InvariantCulture);
                if (lostToBeat >= 0.05 && finalOutputSec + lostToBeat >= target * (1 - TargetLengthTolerance))
                {
                    JsonObject beatWarning = Warning("beat_sync_trimmed",
                        $"You asked for a {config.TargetDurationSec}-second video, but it came out {actualText} seconds long — " +
                        $"cutting to the beat removed {lostText} seconds to put every cut on the music. " +
                        "Ask for a slightly longer video, or turn off cutting to the beat.");
                    beatWarning["trimmedSec"] = Math.Round(lostToBeat, 3);
                    warnings.Add(beatWarning);
                }
                else if (finalOutputSec > target && keptSentencesOverrunSec >= 0.05 && keptSentencesOverrunSec * 2 >= finalOutputSec - target)
                {
                    // Over the target because the cut keeps whole sentences and every clip chosen for the edit: say so in plain words,
                    // with the numbers, instead of the generic "target length missed". The web shows this text and translates the title.
                    JsonObject kept = Warning("film_longer_than_asked",
                        $"You asked for a {config.TargetDurationSec}-second video, but it came out {actualText} seconds long. " +
                        "The video keeps whole sentences and every clip chosen for the edit, so it couldn't be shorter without breaking a sentence or dropping a clip.");
                    kept["actualSec"] = Math.Round(finalOutputSec, 1);
                    kept["targetSec"] = config.TargetDurationSec;
                    warnings.Add(kept);
                }
                else
                {
                    warnings.Add(Warning("target_length_missed",
                        finalOutputSec < target
                            ? $"You asked for a {config.TargetDurationSec}-second video, but it came out {actualText} seconds long — " +
                              "there was not enough usable footage" +
                              (lostToBeat >= 0.05 ? $", and cutting to the beat removed another {lostText} seconds" : "") +
                              ". Add more clips to make a longer video."
                            : $"You asked for a {config.TargetDurationSec}-second video, but it came out {actualText} seconds long."));
                }
            }
        }

        return warnings;
    }

    /// <summary>Whether <paramref name="configured"/> is the config's default output name (or blank), i.e. the author named nothing.</summary>
    internal static bool IsDefaultOutputFileName(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ||
        string.Equals(configured.Trim(), "edited.mp4", StringComparison.OrdinalIgnoreCase);

    /// <summary>Longest registered file name this builds, extension included.</summary>
    internal const int MaxRunFileNameLength = 120;

    /// <summary>
    /// "<c>{Workflow name} - run {n}.mp4</c>" (plus " (revision {k})" for a review-loop re-compile),
    /// the name a compiled video is registered under when the author kept the default output name —
    /// every run used to land in the project as another "edited.mp4". Best-effort: the workflow
    /// name comes from the execution's loaded definition or one database read, the run number from
    /// counting this workflow's executions started up to this one; null (keep "edited.mp4") when
    /// no name can be found. Never throws.
    /// </summary>
    private async Task<string?> ResolveRunFileNameAsync(StepExecutionContext context, CancellationToken ct) =>
        await ResolveRunFileNameAsync(_scopeFactory, context.Execution, context.IterationCount, _logger, ct);

    /// <summary>
    /// The same name for a caller that holds a scope factory: the context is resolved and queried inside one live scope, and the scope is disposed only
    /// after the query returns. Best-effort and never throws; a failure keeps the workflow-name-only name.
    /// </summary>
    internal static async Task<string?> ResolveRunFileNameAsync(IServiceScopeFactory scopeFactory, WorkflowExecution execution, int iterationCount, ILogger logger, CancellationToken ct)
    {
        try
        {
            using IServiceScope? scope = scopeFactory.CreateScope();
            WorkflowEngineDbContext? db = scope?.ServiceProvider.GetService<WorkflowEngineDbContext>();
            return await ResolveRunFileNameAsync(db, execution, iterationCount, logger, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Could not open a scope for the output file name.");
            return BuildRunFileName(execution.WorkflowDefinition?.Name, null, iterationCount);
        }
    }

    /// <summary>
    /// The same name, for a caller that already holds a live context (the snapshot names a run-timeline render's film as this run's compile would).
    /// Best-effort and never throws.
    /// </summary>
    internal static async Task<string?> ResolveRunFileNameAsync(WorkflowEngineDbContext? db, WorkflowExecution execution, int iterationCount, ILogger logger, CancellationToken ct)
    {
        string? workflowName = execution.WorkflowDefinition?.Name;
        int? runNumber = null;
        try
        {
            if (db is not null)
            {
                Guid definitionId = execution.WorkflowDefinitionId;
                if (string.IsNullOrWhiteSpace(workflowName))
                {
                    workflowName = await db.WorkflowDefinitions
                        .Where(d => d.Id == definitionId)
                        .Select(d => d.Name)
                        .FirstOrDefaultAsync(ct);
                }

                DateTime? startedAt = execution.StartedAt;
                Guid executionId = execution.Id;
                runNumber = await db.WorkflowExecutions
                    .Where(e => e.WorkflowDefinitionId == definitionId &&
                                (e.Id == executionId || (startedAt != null && e.StartedAt != null && e.StartedAt < startedAt)))
                    .CountAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Could not look up the workflow name / run number for the output file name.");
        }

        return BuildRunFileName(workflowName, runNumber is > 0 ? runNumber : null, iterationCount);
    }

    /// <summary>
    /// Pure half of <see cref="ResolveRunFileNameAsync"/>. ASCII letters, digits, spaces and
    /// <c>( ) - _ . ,</c> only — the name travels into object-store metadata, which must be ASCII,
    /// and must never carry a path separator — whitespace collapsed, capped at
    /// <see cref="MaxRunFileNameLength"/>. Null when nothing usable is left of the name.
    /// </summary>
    internal static string? BuildRunFileName(string? workflowName, int? runNumber, int iterationCount)
    {
        if (string.IsNullOrWhiteSpace(workflowName))
            return null;

        string decomposed = workflowName.Normalize(NormalizationForm.FormD);
        var cleaned = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue; // "é" -> "e"
            cleaned.Append(c < 128 && (char.IsLetterOrDigit(c) || c is ' ' or '(' or ')' or '-' or '_' or '.' or ',') ? c : ' ');
        }

        string name = Regex.Replace(cleaned.ToString(), @"\s+", " ").Trim(' ', '.', '-', '_', ',');
        if (name.Length == 0)
            return null;

        string suffix = (runNumber is { } n ? $" - run {n}" : string.Empty) +
                        (iterationCount > 0 ? $" (revision {iterationCount + 1})" : string.Empty) +
                        ".mp4";
        int room = MaxRunFileNameLength - suffix.Length;
        if (name.Length > room)
            name = name[..room].TrimEnd(' ', '.', '-', '_', ',');

        return name + suffix;
    }

    private static string? EvaluateExpect(RunTimelineExpectation? expect, double totalOutputSeconds, double retainedRatio)
    {
        if (expect is null)
            return null;

        if (expect.MinOutputSeconds.HasValue && totalOutputSeconds < expect.MinOutputSeconds.Value)
            return $"expect.minOutputSeconds={expect.MinOutputSeconds.Value:F2} but the resolved edit is {totalOutputSeconds:F2}s.";

        if (expect.MaxOutputSeconds.HasValue && totalOutputSeconds > expect.MaxOutputSeconds.Value)
            return $"expect.maxOutputSeconds={expect.MaxOutputSeconds.Value:F2} but the resolved edit is {totalOutputSeconds:F2}s.";

        if (expect.MinRetainedRatio.HasValue && retainedRatio < expect.MinRetainedRatio.Value)
        {
            return $"expect.minRetainedRatio={expect.MinRetainedRatio.Value:F2} but the edit retains only " +
                   $"{retainedRatio:F2} of the source — refusing an edit that discards nearly everything.";
        }

        if (expect.MaxRetainedRatio.HasValue && retainedRatio > expect.MaxRetainedRatio.Value)
            return $"expect.maxRetainedRatio={expect.MaxRetainedRatio.Value:F2} but the edit retains {retainedRatio:F2} of the source.";

        return null;
    }

    /// <summary>
    /// Builds the <c>transitions</c> output node (see docs/video-editing.md "Cut transitions").
    /// Only ever called when <see cref="RunTimelineStepConfig.TransitionPolicy"/> is not
    /// <see cref="VideoTransitionPolicy.Off"/>. <c>downgradedCount</c> is a heuristic over
    /// <see cref="SeamPlan.Rule"/>: a seam that ENDED UP <see cref="SeamTreatment.AudioOnly"/> but
    /// whose matched rule was NOT one that naturally produces <see cref="SeamTreatment.AudioOnly"/>
    /// on its own (R1/R7, or the whole-plan policy/cap forcing) must have gotten there via the
    /// planner's own neighbour-sum/density-cap downgrade path.
    /// </summary>
    /// <summary>
    /// Under <see cref="VideoTransitionPolicy.Editor"/>, each resolved span's editor choice — the
    /// transition named on the kept span it starts with (its first <c>OriginKeepFromIds</c>), so a
    /// span merged from two adjacent keeps carries only the first, the second having no seam left.
    /// Unknown preset words are collected for the report and leave their seam to the rules.
    /// </summary>
    internal static IReadOnlyList<EditorTransitionCatalog.Choice?> BuildEditorTransitionChoices(
        VideoEditDecisionOutput decision, IReadOnlyList<ResolvedSpan> spans, List<string> unknown)
    {
        var byFromId = new Dictionary<string, VideoEditKeepSpan>(StringComparer.Ordinal);
        foreach (VideoEditKeepSpan keep in decision.Keep)
            byFromId.TryAdd(keep.FromId, keep);

        var choices = new List<EditorTransitionCatalog.Choice?>(spans.Count);
        foreach (ResolvedSpan span in spans)
        {
            string? fromId = span.OriginKeepFromIds is { Count: > 0 } ids ? ids[0] : null;
            if (fromId is null || !byFromId.TryGetValue(fromId, out VideoEditKeepSpan? keep))
            {
                choices.Add(null);
                continue;
            }

            EditorTransitionCatalog.Choice? choice = EditorTransitionCatalog.Resolve(keep.Transition, keep.TransitionSpeed, out bool isUnknown);
            if (isUnknown && !unknown.Contains(keep.Transition))
                unknown.Add(keep.Transition);
            choices.Add(choice);
        }

        return choices;
    }

    private static JsonObject BuildTransitionsNode(
        RunTimelineStepConfig config, IReadOnlyList<SeamPlan> seamPlans, bool xfadeAvailable, bool segmentCountOverCap,
        IReadOnlyList<string>? unknownEditorTransitions = null)
    {
        var treatments = new JsonObject();
        foreach (SeamTreatment t in Enum.GetValues<SeamTreatment>())
            treatments[t.ToString()] = seamPlans.Count(p => p.Treatment == t);

        int appliedCount = seamPlans.Count(p => p.OverlapSec > 0);
        double overlapSec = Math.Round(seamPlans.Sum(p => p.OverlapSec), 3);
        int downgradedCount = seamPlans.Count(p =>
            p.Treatment == SeamTreatment.AudioOnly &&
            !p.Rule.StartsWith("R1", StringComparison.Ordinal) &&
            !p.Rule.StartsWith("R7", StringComparison.Ordinal) &&
            !p.Rule.StartsWith("policy:", StringComparison.Ordinal) &&
            !p.Rule.StartsWith("capped:", StringComparison.Ordinal) &&
            !p.Rule.StartsWith("off:", StringComparison.Ordinal));

        int audioOnlyCount = seamPlans.Count(p => p.Treatment == SeamTreatment.AudioOnly);
        bool audioRampSkipped = audioOnlyCount > TransitionFilterBuilder.MaxAudioRampTerms;

        return new JsonObject
        {
            ["policy"] = config.TransitionPolicy.ToString(),
            ["xfadeAvailable"] = xfadeAvailable,
            ["appliedCount"] = appliedCount,
            ["overlapSec"] = overlapSec,
            ["downgradedCount"] = downgradedCount,
            ["audioRampSkipped"] = audioRampSkipped,
            ["treatments"] = treatments,
            ["reason"] = segmentCountOverCap ? "segment_count_over_cap" : null,
            ["editor"] = config.TransitionPolicy != VideoTransitionPolicy.Editor ? null : new JsonObject
            {
                ["chosenCount"] = seamPlans.Count(p => p.Rule.StartsWith(SeamTransitionPlanner.RuleEditorPrefix, StringComparison.Ordinal)),
                ["seams"] = new JsonArray(seamPlans
                    .Where(p => p.Rule.StartsWith(SeamTransitionPlanner.RuleEditorPrefix, StringComparison.Ordinal))
                    .Select(p => (JsonNode)new JsonObject
                    {
                        ["seam"] = p.SeamIndex,
                        ["choice"] = p.Rule[SeamTransitionPlanner.RuleEditorPrefix.Length..],
                        ["treatment"] = p.Treatment.ToString(),
                        ["transition"] = p.XfadeTransition,
                        ["durationSec"] = Math.Round(p.OverlapSec, 3)
                    }).ToArray()),
                ["unknownPresets"] = new JsonArray((unknownEditorTransitions ?? []).Select(u => (JsonNode)u).ToArray())
            }
        };
    }

    /// <summary>Builds the <c>programFade</c> output node. Only ever called when <see cref="ProgramEnvelopeFilterBuilder.IsEnabled"/> is true.</summary>
    private static JsonObject BuildProgramFadeNode(ProgramFadeResolved fade) => new()
    {
        ["videoInSec"] = Math.Round(fade.VideoInSec, 3),
        ["videoOutSec"] = Math.Round(fade.VideoOutSec, 3),
        ["audioInSec"] = Math.Round(fade.AudioInSec, 3),
        ["audioOutSec"] = Math.Round(fade.AudioOutSec, 3),
        ["color"] = fade.Color
    };

    private static string BuildResolvedInputDescriptor(
        RunTimelineStepConfig config, VideoEditDecisionOutput decision,
        IReadOnlyList<(int SourceIndex, SourceCameraProfile.Choice Choice)>? appliedInputProfiles = null)
    {
        var descriptor = new JsonObject
        {
            ["analysisStepOrder"] = config.AnalysisStepOrder,
            ["analysisStepResultId"] = config.AnalysisStepResultId?.ToString(),
            ["decisionFrom"] = config.Decision.From.ToString(),
            ["keepSpanCount"] = decision.Keep.Count
        };
        // log-footage-color the recipe of each applied camera profile, only when one applied (see the VideoAnalyze twin).
        if (appliedInputProfiles is { Count: > 0 })
            descriptor["inputProfileRecipes"] = new JsonArray(appliedInputProfiles.OrderBy(a => a.SourceIndex).Select(a => (JsonNode)JsonValue.Create(
                $"{a.SourceIndex}:{CameraProfileStage.RecipeToken(a.Choice.ProfileId)}")!).ToArray());
        return descriptor.ToJsonString(EnvelopeJsonOptions);
    }

    // ---------------------------------------------------------------------
    // Trial output policy (B8b)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Resolves the run's trial output policy (B8b) from its plan entitlements: the tallest output
    /// height this run may produce, and whether the ReelBolt watermark must be composited into it.
    ///
    /// <para>
    /// The organization id is read from <c>WorkflowExecution.OrganizationId</c>, and
    /// <see cref="Guid.Empty"/> is treated as "no organization" — the SAME sentinel
    /// <c>WorkflowExecutorService.EnsurePlanAllowsStepAsync</c> uses to skip its own plan gate for
    /// single-tenant/self-host runs and for minimal test providers. A run with no organization
    /// therefore has no output policy at all, which is exactly the pre-B8b behaviour.
    /// </para>
    ///
    /// <para>
    /// <b>Never throws and never fails the compile.</b> A missing scope (a bare
    /// <c>Mock&lt;IServiceScopeFactory&gt;</c>, which every pre-existing fixture in this suite
    /// supplies), an absent entitlement service, or a throwing one all degrade to null — no policy,
    /// no filter change, no provenance node.
    /// </para>
    /// </summary>
    /// <summary>Largest operator watermark raster copied into a remote session.</summary>
    internal const int MaxSessionWatermarkBytes = 16 * 1024 * 1024;

    /// <summary>
    /// #1206: the policy's watermark is an ENGINE-HOST file. A local session's ffmpeg reads it in place (unchanged,
    /// byte-identical argv). A remote session's host has none of the engine's files, so the host bytes are written
    /// into the session and the argv names the session file instead — the trial mark is never silently dropped.
    /// </summary>
    internal static async Task<ResolvedOutputPolicy?> StageWatermarkForSessionAsync(
        ResolvedOutputPolicy? policy, IMediaWorkspace workspace, CancellationToken ct)
    {
        if (policy is null || !policy.ApplyWatermark || policy.WatermarkAssetPath is null || !workspace.IsRemoteSession)
            return policy;

        string hostPath = policy.WatermarkAssetPath;
        long length = new FileInfo(hostPath).Length;
        if (length > MaxSessionWatermarkBytes)
            throw new InvalidOperationException(
                $"The configured watermark raster is {length} bytes, over the {MaxSessionWatermarkBytes}-byte limit for a remote session.");

        // The extension is kept (ffmpeg picks the image demuxer by it) but reduced to a safe token.
        string extension = System.Text.RegularExpressions.Regex.Replace(
            Path.GetExtension(hostPath).ToLowerInvariant(), "[^.a-z0-9]", string.Empty);
        string virtualPath = "policy-watermark" + extension;
        await workspace.WriteBytesAsync(virtualPath, await File.ReadAllBytesAsync(hostPath, ct), ct);
        return policy with { WatermarkAssetPath = await workspace.MaterializeAsync(virtualPath, ct) };
    }

    private async Task<ResolvedOutputPolicy?> ResolveOutputPolicyAsync(StepExecutionContext context, CancellationToken ct)
    {
        try
        {
            Guid organizationId = context.Execution.OrganizationId;
            if (organizationId == Guid.Empty)
            {
                return null;
            }

            IServiceScope? scope = _scopeFactory.CreateScope();
            if (scope is null)
            {
                return null;
            }

            OrganizationEntitlementSet set;
            using (scope)
            {
                IOrganizationEntitlements? entitlements = scope.ServiceProvider.GetService<IOrganizationEntitlements>();
                if (entitlements is null)
                {
                    return null;
                }

                set = await entitlements.GetAsync(organizationId, ct);
            }

            // The watermark needs a RASTER the overlay filter can read. None ships with this
            // repository (brand/ is SVG-only), so an entitled mark with no configured — or not
            // actually present — asset is recorded and logged as SKIPPED, never faked with a
            // generated placeholder and never an encode failure. The height cap is unaffected.
            bool applyWatermark = false;
            string? assetPath = null;
            string? skippedReason = null;
            if (set.Watermark)
            {
                string configured = _options.WatermarkAssetPath;
                if (string.IsNullOrWhiteSpace(configured))
                {
                    skippedReason = ResolvedOutputPolicy.AssetNotConfiguredReason;
                }
                else if (!File.Exists(configured))
                {
                    skippedReason = ResolvedOutputPolicy.AssetMissingReason;
                }
                else
                {
                    applyWatermark = true;
                    assetPath = configured;
                }
            }

            if (skippedReason is not null && Interlocked.CompareExchange(ref _watermarkSkipLogged, 1, 0) == 0)
            {
                _logger.LogWarning(
                    "Run timeline step {StepOrder}: plan {Tier} entitles a ReelBolt watermark but it was skipped " +
                    "({Reason}); configure VideoEditing:WatermarkAssetPath with a raster mark to embed it",
                    context.Step.StepOrder, set.Tier, skippedReason);
            }

            return new ResolvedOutputPolicy(
                MaxHeight: RunStyleOverrides.OutputCap(set, context.Execution),
                Tier: set.Tier,
                WatermarkEntitled: set.Watermark,
                ApplyWatermark: applyWatermark,
                WatermarkAssetPath: assetPath,
                WatermarkSkippedReason: skippedReason);
        }
        catch (Exception ex)
        {
            // Deliberately broad, cancellation included: resolving a plan must never be able to fail
            // a compile. Cancellation is still honoured by the very next awaited call in
            // ExecuteAsync, which takes the same token.
            _logger.LogWarning(
                ex, "Run timeline step {StepOrder}: the output policy could not be resolved; compiling without it",
                context.Step.StepOrder);
            return null;
        }
    }
}
