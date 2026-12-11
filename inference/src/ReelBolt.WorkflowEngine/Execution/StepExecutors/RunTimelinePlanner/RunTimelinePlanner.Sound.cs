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
    // ---------------------------------------------------------------------
    // Color grading (see docs/video-editing.md "Color grading")
    // ---------------------------------------------------------------------

    /// <summary>
    /// Resolves the step's <see cref="RunTimelineStepConfig.ColorGradePlan"/> to a concrete,
    /// first-party ffmpeg filter chain (or null when no grade applies) plus the EDL/output
    /// <c>colorGrade</c> report node. Purely soft-failure — every degrade path returns a null
    /// chain with a machine-readable <c>reason</c>, never a failed compile. The plan contributes
    /// only WORDS (validated against <see cref="ColorGradeFilterBuilder"/>'s allowlists — an
    /// unknown <c>Look</c> is dropped as <c>unknown_look_word</c> rather than guessed at;
    /// unknown strength/tone words normalize per the builder's documented rules); every number
    /// in the chain comes from the builder's own tables.
    /// </summary>
    private async Task<(string? FilterChain, JsonObject ColorGradeNode, ColorGradePlanOutput? Plan)> ResolveColorGradeAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        CancellationToken ct)
    {
        var node = new JsonObject { ["enabled"] = true, ["applied"] = false };

        if (config.ColorGradePlan is null)
        {
            node["reason"] = "no_plan_configured";
            return (null, node, null);
        }

        (string? planJson, string? planError) = ResolveDecisionJson(context, config.ColorGradePlan, "ColorGradePlan");
        if (planJson is null)
        {
            _logger.LogInformation(
                "Run timeline step {StepOrder}: ColorGradePlan unresolved: {Error}", context.Step.StepOrder, planError);
            node["reason"] = "plan_unresolved";
            return (null, node, null);
        }

        ColorGradePlanOutput? plan = null;
        try
        {
            plan = DeserializeWithQuoteFallback<ColorGradePlanOutput>(planJson, DecisionJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogInformation(
                ex, "Run timeline step {StepOrder}: ColorGradePlan is not valid JSON.", context.Step.StepOrder);
        }

        if (plan is null)
        {
            node["reason"] = "plan_invalid_json";
            return (null, node, null);
        }

        string look = plan.Look ?? string.Empty;
        node["look"] = look;

        if (string.IsNullOrWhiteSpace(look) || !ColorGradeFilterBuilder.AllowedLooks.Contains(look))
        {
            // Never guess a substitute for an unrecognized look — the words-only contract's
            // value is that every applied number traces to a recognized word.
            node["reason"] = "unknown_look_word";
            return (null, node, null);
        }

        // Normalized words are reported (not the raw ones) so the EDL states exactly what the
        // deterministic resolution actually used.
        string strength = ColorGradeFilterBuilder.NormalizeStrength(plan.Strength);
        string shadowTone = ColorGradeFilterBuilder.NormalizeShadowTone(plan.ShadowTone);
        string highlightTone = ColorGradeFilterBuilder.NormalizeHighlightTone(plan.HighlightTone);
        node["strength"] = strength;
        node["shadowTone"] = shadowTone;
        node["highlightTone"] = highlightTone;

        if (look == "None")
        {
            // The plan's own first-class "no grade" decision — reported distinctly from every
            // failure reason, since nothing degraded: the colorist chose this.
            node["reason"] = "look_none";
            return (null, node, plan);
        }

        if (!await IsColorGradeFiltersAvailableAsync(ct))
        {
            node["reason"] = "grade_filters_unavailable";
            return (null, node, null);
        }

        string? chain = ColorGradeFilterBuilder.BuildFilterChain(look, strength, shadowTone, highlightTone);
        if (chain is null)
        {
            // Defensive only: every recognized non-None look currently produces a non-empty
            // chain, but a future table edit must degrade here rather than emit a dangling label.
            node["reason"] = "empty_filter_chain";
            return (null, node, null);
        }

        node["applied"] = true;
        node["filterChain"] = chain;
        node["reason"] = null;
        return (chain, node, plan);
    }

    // ---------------------------------------------------------------------
    // Background music (see docs/video-editing.md "Background music"): plan resolution — soft-
    // failure only, exactly like Phase 3's graphics resolution above. A missing/bad music plan, an
    // unoffered track id, a non-audio project file, a download/probe failure, or an unavailable
    // amix build all degrade to "no music applied", never to a failed compile — the cut is the
    // primary deliverable.
    // ---------------------------------------------------------------------

    private static JsonObject DroppedMusicNode(string reason, string? trackId) => new()
    {
        ["reason"] = reason,
        ["trackId"] = trackId ?? ""
    };

    private async Task<(ResolvedMusic? Music, JsonObject MusicNode)> ResolveMusicAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        IReadOnlyList<ResolvedSpan> resolvedSpans,
        OutputTimeline timeline,
        IMediaWorkspace workspace,
        bool hasDialogueAudio,
        IReadOnlyList<(double Start, double End)>? voiceoverWindows = null,
        CancellationToken ct = default,
        bool hasAmbienceAudio = false,
        GeneratedClipsPlan? generatedClips = null)
    {
        var music = new JsonObject { ["enabled"] = true, ["applied"] = false, ["unavailable"] = false };
        List<JsonObject> dropped = new();

        // The compiled OUTPUT timeline's own total length — Cut-transitions addition: this used to
        // be the frame-quantized sum of span durations directly (resolvedSpans.Sum(...)), which is
        // still exactly what OutputTimeline.TotalSec computes when every seam is a HardCut (0
        // overlap) — see OutputTimeline.Build. With real crossfade overlaps this is now shorter
        // than that raw sum by the total overlap, which is exactly what a fade-out/duck window
        // placed against "the edit's own length" must use, or it would land inside the crossfade.
        // A generated cold open / end card is concatenated around the body, so the bed spans the
        // FINAL program (run ec066f71: a 6.9 s bed under a 25.3 s film left the rest silent).
        double coldOpenSec = generatedClips?.ColdOpens.Sum(c => c.DurationSec) ?? 0;
        double endCardSec = generatedClips?.EndCards.Sum(c => c.DurationSec) ?? 0;
        double outputTimelineSeconds = timeline.TotalSec + coldOpenSec + endCardSec;

        JsonObject Finish()
        {
            music["dropped"] = ToJsonArray(dropped);
            return music;
        }

        // ---- 1. Resolve which track (if any), and from where ----
        string? trackIdFromPlan = null;
        Guid? projectFileId = null;
        string source = "none";
        string? intensityWord = null, duckingWord = null, fitWord = null;

        if (config.MusicPlan is not null)
        {
            (string? planJson, string? planError) = ResolveDecisionJson(context, config.MusicPlan, "MusicPlan");
            if (planJson is null)
            {
                _logger.LogInformation(
                    "Run timeline step {StepOrder}: MusicPlan unresolved: {Error}", context.Step.StepOrder, planError);
                dropped.Add(DroppedMusicNode("plan_unresolved", null));
            }
            else
            {
                MusicPlanOutput? plan = null;
                try
                {
                    plan = DeserializeWithQuoteFallback<MusicPlanOutput>(planJson, DecisionJsonOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogInformation(
                        ex, "Run timeline step {StepOrder}: MusicPlan is not valid JSON.", context.Step.StepOrder);
                    dropped.Add(DroppedMusicNode("plan_invalid_json", null));
                }

                if (plan is not null && !string.IsNullOrWhiteSpace(plan.TrackId))
                {
                    HashSet<string> offeredMusicIds = new(artifact.OfferedMusicIds ?? [], StringComparer.Ordinal);
                    VideoAnalysisMusicCandidate? candidate =
                        artifact.MusicCandidates?.FirstOrDefault(m => m.Id == plan.TrackId);

                    if (!offeredMusicIds.Contains(plan.TrackId) || candidate is null)
                    {
                        dropped.Add(DroppedMusicNode("unknown_track_id", plan.TrackId));
                    }
                    else
                    {
                        trackIdFromPlan = plan.TrackId;
                        projectFileId = candidate.ProjectFileId;
                        source = "plan";
                        intensityWord = plan.Intensity;
                        duckingWord = plan.Ducking;
                        fitWord = plan.Fit;
                    }
                }
            }
        }

        if (projectFileId is null && config.MusicTrackProjectFileId.HasValue)
        {
            projectFileId = config.MusicTrackProjectFileId.Value;
            source = "config";
        }

        if (projectFileId is null)
        {
            music["source"] = "none";
            return (null, Finish());
        }

        // ---- 2. Validate project scope + audio mime (allowlist — a video/text file must never
        // reach the "-i" input added below) ----
        IReadOnlyList<ProjectWorkspaceFile> files =
            await _workspace.ListFilesAsync(context.Execution.ProjectId, ct);
        ProjectWorkspaceFile? file = files.FirstOrDefault(f => f.Id == projectFileId.Value);
        if (file is null)
        {
            dropped.Add(DroppedMusicNode("track_not_in_project", trackIdFromPlan));
            music["source"] = "none";
            return (null, Finish());
        }

        if (!file.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            dropped.Add(DroppedMusicNode("track_not_audio", trackIdFromPlan));
            music["source"] = "none";
            return (null, Finish());
        }

        // ---- 3. Download + probe. A corrupt/unreadable track would otherwise fail the ENTIRE
        // ffmpeg invocation as an extra -i input, so it must be caught here, not in the encoder. ----
        string ext = UserMediaInputFormats.SafeExtension(file.StorageKey, ".mp3");
        string musicVirtualPath = $"music{ext}";
        string localPath;
        MediaProbeResult probe;
        try
        {
            await workspace.StageAsync(file.StorageKey, musicVirtualPath, ct);
            localPath = await workspace.MaterializeAsync(musicVirtualPath, ct);
            probe = await _mediaProbe.ProbeAsync(workspace, musicVirtualPath, ct);
            if (probe.DurationSec <= 0 || probe.AudioCodec is null)
                throw new InvalidOperationException("Music track has no audio stream or zero duration.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex, "Run timeline step {StepOrder}: music track download/probe failed; dropping music.", context.Step.StepOrder);
            dropped.Add(DroppedMusicNode("track_download_or_probe_failed", trackIdFromPlan));
            music["source"] = "none";
            return (null, Finish());
        }

        // ---- 4. amix normalize-option probe (cached, process-lifetime — mirrors IsDrawtextAvailableAsync) ----
        if (!await IsAmixNormalizeAvailableAsync(ct))
        {
            music["unavailable"] = true;
            music["reason"] = "The ffmpeg build in this container's amix filter does not expose a normalize option.";
            music["source"] = "none";
            return (null, Finish());
        }

        // ---- 5. Resolve enum words -> concrete dB levels/booleans, entirely server-side ----
        string intensity = intensityWord is "Quiet" or "Balanced" or "Feature" ? intensityWord : "Balanced";
        string ducking = duckingWord is "Off" or "Light" or "Normal" or "Heavy" ? duckingWord : "Normal";
        string fit = fitWord is "LoopToFit" or "PlayOnce" ? fitWord : config.MusicFitPolicy.ToString();

        bool configDuckingOff = config.MusicDucking == MusicDuckingMode.Off || ducking == "Off";

        // Bug group C.2: when the final output has no dialogue audio at all (single-source
        // audio-less, or multi-source where NOT ONE referenced clip has audio — see
        // hasDialogueAudio, threaded in from the caller's sourceHasAudio/anySourceHasAudio
        // flags), there is nothing to duck against. Fold that into the same duckingOff switch
        // that already collapses lift-window planning to a flat, undocked bed level, rather than
        // planning ducking windows from dialogue silence/segments that will not exist in the
        // output.
        //
        // Narration is the exception: with no dialogue but voiceover lines, the narration windows
        // ARE the speech to duck under. Holding a constant bed there left music at one level the
        // whole way through — too loud under the voice or too quiet between lines.
        bool narrationOnly = !hasDialogueAudio && voiceoverWindows is { Count: > 0 };
        bool duckingOff = configDuckingOff || (!hasDialogueAudio && !narrationOnly);

        int intensityDb = intensity switch
        {
            "Quiet" => config.MusicBedQuietDb,
            "Feature" => config.MusicBedFeatureDb,
            _ => config.MusicBedBalancedDb
        };

        // A bed level is a balance against speech. With no dialogue and no narration in the
        // output (silent footage, or MuteSourceAudio) the music IS the soundtrack, and holding it
        // at the -20 dB "Balanced" bed made a music-only reel nearly inaudible (customer finding
        // 2026-10-04). It plays at the track's own level, 1 dB under it, through a peak limiter
        // (ResolvedMusic.Limit): a mastered track already decodes over full scale.
        // Generated-plate ambience (GeneratedClipAudio=Keep) is sound too: the music is a bed beside it, at the
        // documented intensity gain, not the sole soundtrack at -1 dB through the limiter.
        bool soleSoundtrack = !hasDialogueAudio && !hasAmbienceAudio && (voiceoverWindows is null || voiceoverWindows.Count == 0);

        // Narration over music with no dialogue: between lines the music carries the program, so
        // the bed (the LIFTED level) sits NarrationGapLiftDb above the intensity's speech-balance
        // level, and ducks by the ducking word under every line — Balanced/Normal plays the gaps
        // at -8 dB and the narration over -19 dB, against the constant -20 it held before.
        bool narrationDucked = narrationOnly && !duckingOff;

        // MusicGainDb, when set, is the bed's absolute level: no -6 dB clamp, no sole-soundtrack level
        // (or limiter), no narration-gap lift (MusicGainPolicy). Unset resolves exactly as before.
        MusicBedLevel bedLevel = MusicGainPolicy.Resolve(
            config.MusicGainDb, intensityDb, soleSoundtrack, SoleSoundtrackMusicDb, narrationDucked, NarrationGapLiftDb);
        double bedDb = bedLevel.BedDb;

        int duckAttenDb = duckingOff
            ? 0
            : Math.Clamp(ducking switch
            {
                "Light" => config.MusicDuckLightDb,
                "Heavy" => config.MusicDuckHeavyDb,
                _ => config.MusicDuckNormalDb
            }, -30, 0);

        double bedGainLinear = Math.Round(Math.Pow(10, bedDb / 20.0), 5);
        double duckGainLinear = Math.Round(Math.Pow(10, (bedDb + duckAttenDb) / 20.0), 5);

        // ---- 6. Lift windows: Off collapses to an empty list (a constant ducked bed — see
        // MusicMixFilterBuilder.BuildVolumeExpression). Voiceover windows are passed as
        // additionalNoLiftWindows to prevent music lifts into voiceover sections. ----
        MusicLiftPlan liftPlan = duckingOff
            ? new MusicLiftPlan([], "none", 0, 0)
            : narrationDucked
            // No dialogue to analyse: the whole program lifts except under the narration windows.
            ? MusicMixPlanner.PlanLiftWindows(
                [], [],
                (start, end, sourceIndex) => timeline.MapWindowToOutput(start, end, sourceIndex),
                timeline.TotalSec, // body only: the windows are shifted onto the program afterwards
                rampSec: Math.Max(0, config.MusicDuckRampMs) / 1000.0,
                minWindowSec: Math.Max(0, config.MinMusicLiftWindowMs) / 1000.0,
                mergeSec: Math.Max(0, config.MusicLiftMergeMs) / 1000.0,
                maxWindows: Math.Max(0, config.MaxMusicLiftWindows),
                additionalNoLiftWindows: voiceoverWindows)
            : MusicMixPlanner.PlanLiftWindows(
                artifact.SilenceSpans, artifact.Segments,
                (start, end, sourceIndex) => timeline.MapWindowToOutput(start, end, sourceIndex),
                timeline.TotalSec, // body only: the windows are shifted onto the program afterwards
                rampSec: Math.Max(0, config.MusicDuckRampMs) / 1000.0,
                minWindowSec: Math.Max(0, config.MinMusicLiftWindowMs) / 1000.0,
                mergeSec: Math.Max(0, config.MusicLiftMergeMs) / 1000.0,
                maxWindows: Math.Max(0, config.MaxMusicLiftWindows),
                additionalNoLiftWindows: voiceoverWindows);

        // ---- 7. Fit / fade / loop (see docs/video-editing.md "Background music") ----
        bool loopToFit = fit != "PlayOnce";
        double playEndSec;
        bool loopInput;
        if (loopToFit)
        {
            playEndSec = outputTimelineSeconds;
            loopInput = probe.DurationSec < outputTimelineSeconds;
        }
        else
        {
            playEndSec = outputTimelineSeconds > 0 ? Math.Min(probe.DurationSec, outputTimelineSeconds) : probe.DurationSec;
            loopInput = false;
        }

        double fadeInSec = Math.Max(0, config.MusicFadeInMs) / 1000.0;
        double fadeOutSec = Math.Max(0, config.MusicFadeOutMs) / 1000.0;
        if (playEndSec > 0 && fadeInSec + fadeOutSec > playEndSec)
        {
            double collapsed = playEndSec / 3.0;
            fadeInSec = collapsed;
            fadeOutSec = collapsed;
        }

        int loops = loopInput && probe.DurationSec > 0
            ? (int)Math.Ceiling(playEndSec / probe.DurationSec)
            : 1;

        var resolved = new ResolvedMusic(
            TrackId: trackIdFromPlan ?? "",
            ProjectFileId: projectFileId.Value,
            TrackName: VideoAnalyzeStepExecutor.SanitizeUserName(file.OriginalFileName, projectFileId.Value.ToString("N")),
            LocalPath: localPath,
            TrackDurationSec: probe.DurationSec,
            OutputDurationSec: outputTimelineSeconds,
            PlayEndSec: playEndSec,
            LoopInput: loopInput,
            BedGainLinear: bedGainLinear,
            DuckGainLinear: duckGainLinear,
            RampSec: Math.Max(0, config.MusicDuckRampMs) / 1000.0,
            FadeInSec: fadeInSec,
            FadeOutSec: fadeOutSec,
            LiftWindows: coldOpenSec + endCardSec > 0
                ? MusicMixPlanner.ShiftForGeneratedClips(
                    liftPlan.Windows, coldOpenSec, timeline.TotalSec, endCardSec,
                    coldOpenQuiet: generatedClips!.ColdOpens.All(c => !c.HasAudio),
                    endCardQuiet: generatedClips.EndCards.All(c => !c.HasAudio))
                : liftPlan.Windows,
            Limit: bedLevel.Limit,
            SkipZeroFades: bedLevel.Source == "absolute");

        // Bug group C.2: a headroom number describes dialogue that isn't there when the output has
        // no dialogue audio — report {"applicable": false} with the actual reason instead of
        // computing one against Phase 1 loudness data from audio that got dropped.
        JsonObject headroom = hasDialogueAudio
            ? BuildDialogueHeadroom(artifact, resolvedSpans, bedDb, duckAttenDb, duckingOff)
            : new JsonObject { ["applicable"] = false, ["reason"] = "no_dialogue_audio_in_output" };

        music["applied"] = true;
        music["source"] = source;
        music["trackId"] = trackIdFromPlan ?? "";
        music["trackName"] = VideoAnalyzeStepExecutor.SanitizeUserName(file.OriginalFileName, projectFileId.Value.ToString("N"));
        music["intensity"] = intensity;
        music["ducking"] = duckingOff ? "Off" : ducking;
        music["fit"] = loopToFit ? "LoopToFit" : "PlayOnce";
        // Whole dB stay integers in the report (the intensity bed always was); an absolute gain may be fractional.
        music["bedDbfs"] = bedLevel.Source == "absolute" ? JsonValue.Create(bedDb) : JsonValue.Create((int)bedDb);
        music["bedBasis"] = bedLevel.Basis;
        music["gain"] = MusicGainPolicy.ToNode(bedLevel);
        music["duckedDbfs"] = bedLevel.Source == "absolute" ? JsonValue.Create(bedDb + duckAttenDb) : JsonValue.Create((int)bedDb + duckAttenDb);
        music["trackDurationSec"] = Math.Round(probe.DurationSec, 2);
        music["outputDurationSec"] = Math.Round(outputTimelineSeconds, 2);
        music["loops"] = loops;
        music["playEndSec"] = Math.Round(playEndSec, 2);
        music["fadeInSec"] = Math.Round(fadeInSec, 2);
        music["fadeOutSec"] = Math.Round(fadeOutSec, 2);
        music["duckBasis"] = narrationDucked ? "narration"
            : !hasDialogueAudio ? "no_dialogue_audio" : (duckingOff ? "none" : liftPlan.Basis);
        music["liftWindows"] = liftPlan.Windows.Count;
        music["liftCoveragePct"] = liftPlan.LiftCoveragePct;
        music["speechCoveragePct"] = liftPlan.SpeechCoveragePct;
        music["dialogueHeadroom"] = headroom;

        return (resolved, Finish());
    }

    // ---------------------------------------------------------------------
    // Sound effects (see docs/video-editing.md "Sound effects"): plan resolution — soft-failure
    // only, exactly like graphics/music/inserts/grade above. A missing/bad SFX plan degrades to
    // "no SFX applied"; a single bad cue (unoffered clip/anchor id, cut-away anchor, bad file)
    // drops THAT cue and keeps the rest — the cut is always the primary deliverable.
    // ---------------------------------------------------------------------

    private static JsonObject DroppedSfxNode(string reason, string? sfxId, string? anchorId = null) => new()
    {
        ["reason"] = reason,
        ["sfxId"] = sfxId ?? "",
        ["anchorId"] = anchorId ?? ""
    };

    private async Task<(List<ResolvedSfxCue> Cues, JsonObject SfxNode)> ResolveSfxAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        OutputTimeline timeline,
        IMediaWorkspace workspace,
        bool hasBaseAudio,
        CancellationToken ct,
        IReadOnlyList<ResolvedScreenInsert>? inserts = null)
    {
        var sfx = new JsonObject { ["enabled"] = true, ["applied"] = false, ["unavailable"] = false };
        List<JsonObject> dropped = new();
        var cueNodes = new JsonArray();
        List<ResolvedSfxCue> resolved = [];

        (List<ResolvedSfxCue>, JsonObject) Finish()
        {
            sfx["appliedCueCount"] = resolved.Count;
            sfx["applied"] = resolved.Count > 0;
            sfx["cues"] = cueNodes;
            sfx["dropped"] = ToJsonArray(dropped);
            return (resolved, sfx);
        }

        // ---- 1. Resolve + parse the plan. Unlike music, there is no deterministic
        // config-supplied fallback to fall through to — no plan simply means no SFX. ----
        if (config.SfxPlan is null)
        {
            sfx["reason"] = "no_plan_configured";
            return Finish();
        }

        (string? planJson, string? planError) = ResolveDecisionJson(context, config.SfxPlan, "SfxPlan");
        if (planJson is null)
        {
            _logger.LogInformation(
                "Run timeline step {StepOrder}: SfxPlan unresolved: {Error}", context.Step.StepOrder, planError);
            sfx["reason"] = "plan_unresolved";
            return Finish();
        }

        SfxPlanOutput? plan = null;
        try
        {
            plan = DeserializeWithQuoteFallback<SfxPlanOutput>(planJson, DecisionJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogInformation(
                ex, "Run timeline step {StepOrder}: SfxPlan is not valid JSON.", context.Step.StepOrder);
        }

        if (plan is null)
        {
            sfx["reason"] = "plan_invalid_json";
            return Finish();
        }

        // An empty cue list is a fully VALID plan (the sound designer judged no effect is
        // needed) — reported distinctly from every failure reason, mirroring the color grade
        // path's own first-class look_none decision.
        if (plan.Cues.Count == 0)
        {
            sfx["reason"] = "empty_plan";
            return Finish();
        }

        // ---- 2. A cue is layered over the base audio mix, so it needs one to exist. SFX-only
        // audio (synthesizing a track for an otherwise-audio-less output) is deliberately not
        // built — see docs/video-editing.md "Sound effects". ----
        if (!hasBaseAudio)
        {
            sfx["reason"] = "no_base_audio";
            foreach (SfxCue cue in plan.Cues)
                dropped.Add(DroppedSfxNode("no_base_audio", cue.SfxId, cue.AnchorId));
            return Finish();
        }

        // ---- 3. amix normalize-option probe — the same hard requirement (and the same cached
        // probe) music has: without normalize=0, amix would quietly reduce the dialogue level. ----
        if (!await IsAmixNormalizeAvailableAsync(ct))
        {
            sfx["unavailable"] = true;
            sfx["reason"] = "The ffmpeg build in this container's amix filter does not expose a normalize option.";
            return Finish();
        }

        // ---- 4. Per-cue resolution. Every id check is against the OFFERED sets, not merely
        // "exists in the artifact" — the same stricter-than-exists discipline Keep spans get. ----
        HashSet<string> offeredSfxIds = new(artifact.OfferedSfxIds ?? [], StringComparer.Ordinal);
        HashSet<string> offeredAnchorIds = new(artifact.OfferedIds ?? [], StringComparer.Ordinal);
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes = BuildIdTimeIndex(artifact);
        // e{n} anchors on events inside a composition — their own offered list, mapped by RenderEventAnchors.
        HashSet<string> offeredEventIds = new(artifact.OfferedEventIds ?? [], StringComparer.Ordinal);

        IReadOnlyList<ProjectWorkspaceFile>? files = null;
        // One local file per DISTINCT clip — several cues may replay the same clip, which must
        // not cost several downloads (each still becomes its own ffmpeg input below, since each
        // cue's branch has its own trim/gain/delay).
        Dictionary<Guid, (string LocalPath, MediaProbeResult Probe)> clipCache = new();

        double maxCueSeconds = Math.Max(0.25, config.MaxSfxCueSeconds);
        double leadSec = Math.Max(0, config.SfxLeadMs) / 1000.0;
        double lagSec = Math.Max(0, config.SfxLagMs) / 1000.0;
        double fadeOutSec = Math.Max(0, config.SfxFadeOutMs) / 1000.0;
        int maxCues = Math.Max(0, config.MaxSfxCues);

        foreach (SfxCue cue in plan.Cues)
        {
            if (resolved.Count >= maxCues)
            {
                dropped.Add(DroppedSfxNode("max_cues_exceeded", cue.SfxId, cue.AnchorId));
                continue;
            }

            VideoAnalysisSfxCandidate? candidate = artifact.SfxCandidates?.FirstOrDefault(c => c.Id == cue.SfxId);
            if (string.IsNullOrWhiteSpace(cue.SfxId) || !offeredSfxIds.Contains(cue.SfxId) || candidate is null)
            {
                dropped.Add(DroppedSfxNode("unknown_sfx_id", cue.SfxId, cue.AnchorId));
                continue;
            }

            double? mappedStart;
            if (!string.IsNullOrWhiteSpace(cue.AnchorId) && offeredEventIds.Contains(cue.AnchorId) &&
                ReelBolt.WorkflowEngine.Services.Video.Events.VideoEventOffers.Find(artifact, cue.AnchorId) is { } renderEvent)
            {
                (mappedStart, string? eventDropReason) = RenderEventAnchors.ResolveOutputSec(renderEvent, timeline, inserts ?? []);
                if (mappedStart is null)
                {
                    dropped.Add(DroppedSfxNode(eventDropReason ?? "anchor_cut_away", cue.SfxId, cue.AnchorId));
                    continue;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(cue.AnchorId) || !offeredAnchorIds.Contains(cue.AnchorId) ||
                    !idTimes.TryGetValue(cue.AnchorId, out (double Start, double End, int SourceIndex) anchor))
                {
                    dropped.Add(DroppedSfxNode("unknown_anchor_id", cue.SfxId, cue.AnchorId));
                    continue;
                }

                // A cue tied to a shot (not to a detected moment) on footage with speech would sit on the voice:
                // dropped, never moved. A cue anchored to an e{n} event is the other branch and is kept.
                double sourceLength = artifact.Shots.Where(sh => sh.SourceIndex == anchor.SourceIndex).Select(sh => sh.EndSec).DefaultIfEmpty(0).Max();
                if (ReelBolt.WorkflowEngine.Services.Video.Events.SfxSpeechGuard.ShouldDrop(artifact, anchor.SourceIndex, anchor.Start, sourceLength))
                {
                    dropped.Add(DroppedSfxNode("sfx_over_speech", cue.SfxId, cue.AnchorId));
                    continue;
                }

                // The anchor's START moment, mapped through the cut to the output timeline — the
                // same MapToOutputSec machinery graphics overlays and music lift windows already
                // trust. Null means the moment was cut away by the edit decision: the cue is
                // dropped, never relocated to some other moment the model did not choose.
                mappedStart = timeline.MapToOutputSec(anchor.Start, anchor.SourceIndex);
                if (mappedStart is null)
                {
                    dropped.Add(DroppedSfxNode("anchor_cut_away", cue.SfxId, cue.AnchorId));
                    continue;
                }
            }

            // Timing/Volume words normalize exactly like music's Intensity/Ducking words —
            // unknown words fall back to the neutral value rather than dropping the cue. The
            // Lead/Lag shift is applied ON THE OUTPUT TIMELINE (after mapping), so a shifted cue
            // can never land inside a cut region the anchor's own moment survived.
            string timing = cue.Timing is "OnCut" or "Lead" or "Lag" ? cue.Timing : "OnCut";
            string volume = cue.Volume is "Subtle" or "Normal" or "Strong" ? cue.Volume : "Normal";

            double outputStart = timing switch
            {
                "Lead" => mappedStart.Value - leadSec,
                "Lag" => mappedStart.Value + lagSec,
                _ => mappedStart.Value
            };
            outputStart = Math.Clamp(outputStart, 0, Math.Max(0, timeline.TotalSec));

            // ---- Clip file: project-scope + audio-mime allowlist + download + probe, exactly
            // the ResolveMusicAsync discipline (a corrupt clip would otherwise fail the ENTIRE
            // ffmpeg invocation as an extra -i input). ----
            Guid clipKey = candidate.LibraryItemId ?? candidate.ProjectFileId;
            if (!clipCache.TryGetValue(clipKey, out (string LocalPath, MediaProbeResult Probe) clip))
            {
                string clipStorageKey;
                byte[]? libraryClipBytes = null;
                if (candidate.LibraryItemId is Guid libraryItemId)
                {
                    // Built-in library sound: the TRUSTED server-side lookup. The key comes from the table row (enabled,
                    // under the platform prefix), never from the plan, the agent or the request.
                    (byte[] Bytes, string Extension)? libraryClip = await ReadSfxLibraryBytesAsync(libraryItemId, ct);
                    if (libraryClip is not { } libraryBytes)
                    {
                        dropped.Add(DroppedSfxNode("sfx_library_item_unavailable", cue.SfxId, cue.AnchorId));
                        continue;
                    }

                    libraryClipBytes = libraryBytes.Bytes;
                    clipStorageKey = $"{SfxLibraryKeys.Prefix}{libraryItemId:N}{libraryBytes.Extension}";
                }
                else
                {
                    files ??= await _workspace.ListFilesAsync(context.Execution.ProjectId, ct);
                    ProjectWorkspaceFile? file = files.FirstOrDefault(f => f.Id == candidate.ProjectFileId);
                    if (file is null)
                    {
                        dropped.Add(DroppedSfxNode("sfx_not_in_project", cue.SfxId, cue.AnchorId));
                        continue;
                    }

                    if (!file.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                    {
                        dropped.Add(DroppedSfxNode("sfx_not_audio", cue.SfxId, cue.AnchorId));
                        continue;
                    }

                    clipStorageKey = file.StorageKey;
                }

                string ext = UserMediaInputFormats.SafeExtension(clipStorageKey, ".wav");
                string sfxVirtualPath = $"sfx-{candidate.Id}{ext}";
                try
                {
                    if (libraryClipBytes is not null)
                        await workspace.WriteBytesAsync(sfxVirtualPath, libraryClipBytes, ct);
                    else
                        await workspace.StageAsync(clipStorageKey, sfxVirtualPath, ct);
                    string localPath = await workspace.MaterializeAsync(sfxVirtualPath, ct);
                    MediaProbeResult probe = await _mediaProbe.ProbeAsync(workspace, sfxVirtualPath, ct);
                    if (probe.DurationSec <= 0 || probe.AudioCodec is null)
                        throw new InvalidOperationException("SFX clip has no audio stream or zero duration.");
                    clip = (localPath, probe);
                    clipCache[clipKey] = clip;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex, "Run timeline step {StepOrder}: SFX clip download/probe failed; dropping cue {SfxId}.",
                        context.Step.StepOrder, cue.SfxId);
                    dropped.Add(DroppedSfxNode("sfx_download_or_probe_failed", cue.SfxId, cue.AnchorId));
                    continue;
                }
            }

            // Play window: the clip's own length, capped by MaxSfxCueSeconds (a long file
            // misused as a cue must never become a de-facto bed) and by the remaining output.
            double playDuration = Math.Min(clip.Probe.DurationSec, maxCueSeconds);
            playDuration = Math.Min(playDuration, Math.Max(0, timeline.TotalSec - outputStart));
            if (playDuration < 0.05)
            {
                dropped.Add(DroppedSfxNode("cue_window_empty", cue.SfxId, cue.AnchorId));
                continue;
            }

            int gainDb = Math.Clamp(volume switch
            {
                "Subtle" => config.SfxSubtleDb,
                "Strong" => config.SfxStrongDb,
                _ => config.SfxNormalDb
            }, -40, 0);
            double gainLinear = Math.Round(Math.Pow(10, gainDb / 20.0), 5);
            double cueFadeOut = Math.Min(fadeOutSec, playDuration / 2.0);

            resolved.Add(new ResolvedSfxCue(
                SfxId: cue.SfxId,
                AnchorId: cue.AnchorId,
                ProjectFileId: candidate.ProjectFileId,
                ClipName: VideoAnalyzeStepExecutor.SanitizeUserName(candidate.FileName, cue.SfxId),
                LocalPath: clip.LocalPath,
                OutputStartSec: outputStart,
                PlayDurationSec: playDuration,
                GainLinear: gainLinear,
                FadeOutSec: cueFadeOut,
                Timing: timing));

            cueNodes.Add(new JsonObject
            {
                ["sfxId"] = cue.SfxId,
                ["anchorId"] = cue.AnchorId,
                ["clipName"] = VideoAnalyzeStepExecutor.SanitizeUserName(candidate.FileName, cue.SfxId),
                ["timing"] = timing,
                ["volume"] = volume,
                ["gainDb"] = gainDb,
                ["outputStartSec"] = Math.Round(outputStart, 3),
                ["playDurationSec"] = Math.Round(playDuration, 3)
            });
        }

        return Finish();
    }

    /// <summary>The bytes of the enabled built-in library sound with this id through the engine's read-only lookup, or null (unknown, disabled, unreadable, no lookup).</summary>
    private async Task<(byte[] Bytes, string Extension)?> ReadSfxLibraryBytesAsync(Guid id, CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            ISfxLibraryLookup? lookup = scope.ServiceProvider.GetService<ISfxLibraryLookup>();
            SfxLibraryEntry? entry = lookup is null ? null : await lookup.FindEnabledAsync(id, ct);
            byte[]? bytes = entry is null ? null : await lookup!.ReadBytesAsync(id, ct);
            return bytes is null ? null : (bytes, Path.GetExtension(entry!.StorageKey));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Run timeline: the built-in sound library lookup failed; the cue is dropped.");
            return null;
        }
    }
}
