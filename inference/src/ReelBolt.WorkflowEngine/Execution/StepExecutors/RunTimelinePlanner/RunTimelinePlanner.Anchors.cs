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
    /// <summary>True when the length fit named at least one span as over the overrun cap (<c>over_cap_*</c>): the film is long because it keeps whole sentences.</summary>
    internal static bool FitNamedAnOverCap(JsonObject? lengthFit) =>
        lengthFit?["atUnits"]?["spans"] is JsonArray spans &&
        spans.Any(x => x?["reason"] is JsonValue r && r.TryGetValue(out string? reason) && reason is not null && reason.StartsWith("over_cap_", StringComparison.Ordinal));

    /// <summary>The shadow's anchors: the artifact, plus the program spans of the caption lines and the voice lines the compile placed.</summary>
    private static FootageAnchors? BuildShadowAnchors(
        VideoAnalysisArtifact artifact, IReadOnlyList<ResolvedCaptionCue> captions, IReadOnlyList<ResolvedVoiceoverLine> voice,
        IReadOnlyList<ResolvedCensorRegion>? censors = null, IReadOnlyList<ResolvedOverlay>? overlays = null,
        RunTimelineStepConfig? graphicsConfig = null, int canvasWidth = 0, int canvasHeight = 0,
        IReadOnlyList<AnchorMediaOverlay>? mediaOverlays = null, AnchorProgramPlan? programPlan = null, AnchorVoiceMix? voiceMix = null,
        IReadOnlyList<AnchorResolvedSpan>? keptSpans = null, AnchorSoundMix? soundMix = null, AnchorCaptionLook? captionLook = null,
        IReadOnlyList<AnchorInsert>? inserts = null, IReadOnlyList<AnchorReframe>? reframes = null,
        IReadOnlyList<AnchorRegionEffect>? regionEffects = null, Guid? analysisStepResultId = null,
        AnchorCanvasFit? canvasFit = null, IReadOnlyList<AnchorWindow>? silenceMuteWindows = null, ResolvedMusic? music = null,
        IReadOnlyList<GraphicAssetPlacement>? graphicAssets = null)
    {
        FootageAnchors? anchors = FootageAnchors.TryCreate(artifact, captions
            .GroupBy(c => c.LineId)
            .ToDictionary(g => g.Key, g => (g.Min(c => c.OutputStartSec), g.Max(c => c.OutputEndSec))));
        if (anchors is null) return null;
        if (music is not null && anchors.Asset(music.AnchorId)?.DurationSec is null)
            anchors.AddAsset(music.AnchorId, new AnchorAsset(new ReelBolt.Shared.Editing.AssetRef(AssetRefKind.ProjectFile, music.ProjectFileId), music.TrackDurationSec));
        foreach (ResolvedVoiceoverLine line in voice)
        {
            string id = AudioTranslator.VoiceId(line.LineId);
            anchors.AddSpan(id, new AnchorSpan(AnchorDomain.Program, line.OutputStartSec, line.OutputStartSec + line.PlayDurationSec));
            if (line.ProjectFileId != Guid.Empty)
                anchors.AddAsset(id, new AnchorAsset(new ReelBolt.Shared.Editing.AssetRef(AssetRefKind.ProjectFile, line.ProjectFileId), line.PlayDurationSec));
        }

        // Each censor window is a program-time anchor, so the fold withholds exactly the stretches the compile obscured.
        foreach ((string windowId, CensorWindow window) in CensorTranslator.Windows(censors))
            anchors.AddSpan(windowId, new AnchorSpan(AnchorDomain.Program, window.StartSec, window.EndSec));

        // A film made from the run timeline shows each graphic over the stretch the compile gave it (its duration word and hold), not the
        // analysis placement's own range. Only the timeline-edition compile passes the overlays.
        foreach ((string placementId, double start, double end) in GraphicsTranslator.ProgramWindows(overlays))
            anchors.AddSpan(placementId, new AnchorSpan(AnchorDomain.Program, start, end));

        foreach (ResolvedCaptionCue cue in captions)
            anchors.AddSpan(CaptionsTranslator.CueAnchorId(cue), new AnchorSpan(AnchorDomain.Program, cue.OutputStartSec, cue.OutputEndSec));

        // ...and drawn the way the compile drew it (its text, colours, box, band and fade), from the compile's own resolved values.
        if (graphicsConfig is not null)
        {
            foreach ((string placementId, AnchorTitleLook look) in GraphicsTranslator.TitleLooks(overlays, graphicsConfig, canvasWidth, canvasHeight))
                anchors.AddTitleLook(placementId, look);
        }

        foreach (GraphicAssetPlacement graphic in graphicAssets ?? [])
            anchors.AddGraphicAsset(graphic);

        // Each picture or video the compile placed over the film: its window, its content file and how it was placed.
        foreach (AnchorMediaOverlay overlay in mediaOverlays ?? [])
            anchors.AddMediaOverlay(overlay);

        if (programPlan is not null) anchors.SetProgramPlan(programPlan);
        if (voiceMix is not null) anchors.SetVoiceMix(voiceMix);
        if (keptSpans is not null) anchors.SetResolvedSpans(keptSpans);
        if (soundMix is not null) anchors.SetSoundMix(soundMix);
        if (captionLook is not null) anchors.SetCaptionLook(captionLook);
        foreach (AnchorInsert insert in inserts ?? []) anchors.AddInsert(insert);
        if (reframes is not null) anchors.SetReframes(reframes);
        if (regionEffects is not null) anchors.SetRegionEffects(regionEffects, analysisStepResultId);
        if (canvasFit is not null) anchors.SetCanvasFit(canvasFit);
        if (silenceMuteWindows is { Count: > 0 }) anchors.SetSilenceMutes(silenceMuteWindows);
        return anchors;
    }

    /// <summary>
    /// The screen inserts a timeline-edition compile composited, in the form the run timeline keeps them: the program window, the content file
    /// the compile resolved, each tracked frame's corners in output pixels, the matte, the reflections, a static surface grid and the sound the
    /// content carries, plus the dip treatment applied to video content.
    /// </summary>
    internal async Task<IReadOnlyList<GraphicAssetPlacement>> RegisterGraphicAssetsAsync(
        Guid projectId, IReadOnlyList<ResolvedOverlay> overlays, RunTimelineStepConfig config, int canvasWidth, int canvasHeight, CancellationToken ct)
    {
        List<GraphicAssetPlacement> registered = [];
        IReadOnlyList<ProjectWorkspaceFile>? files = null;
        string projectPrefix = $"projects/{projectId:D}/";
        foreach (ResolvedOverlay overlay in overlays)
        {
            string? key = overlay.RenderedAssetStorageKey;
            if (!overlay.IsAssetOverlay || string.IsNullOrEmpty(key) || overlay.PlacementId.Length == 0
                || !key.StartsWith(projectPrefix, StringComparison.Ordinal) || key.Contains("..", StringComparison.Ordinal)
                || canvasWidth <= 0 || canvasHeight <= 0 || registered.Any(r => r.Id == overlay.PlacementId))
                continue;
            files ??= await _workspace.ListFilesAsync(projectId, ct) ?? [];
            ProjectWorkspaceFile? file = files.FirstOrDefault(f => string.Equals(f.StorageKey, key, StringComparison.Ordinal));
            if (file is null)
            {
                if (await ProjectQuarantineState.IsKeyQuarantinedFailClosedAsync(_scopeFactory, projectId, key, ct)) continue;
                file = await _workspace.RegisterStoredObjectAsync(
                    projectId, key, Path.GetFileName(key), GraphicAssetMime(key), 0, SummaryStatus.Done, FileIndexingStatus.NotIndexed, ct, category: "outputFiles");
            }
            registered.Add(GraphicPlacement(overlay, file.Id, config, canvasWidth, canvasHeight));
        }

        return registered;
    }

    private static GraphicAssetPlacement GraphicPlacement(ResolvedOverlay overlay, Guid fileId, RunTimelineStepConfig config, int canvasWidth, int canvasHeight)
    {
        (int x, int y, int width, int height) = OverlayAssetFilterBuilder.ComputeBox(overlay, canvasWidth, canvasHeight, config.OverlayBoxHeightPct, config.OverlayBoxWidthPct);
        return new GraphicAssetPlacement(overlay.PlacementId, fileId, new ReelBolt.Shared.Editing.OverlayBox(
            x / (double)canvasWidth, y / (double)canvasHeight, width / (double)canvasWidth, height / (double)canvasHeight));
    }

    private static string GraphicAssetMime(string storageKey) => Path.GetExtension(storageKey).ToLowerInvariant() switch
    {
        ".mov" => "video/quicktime",
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "video/webm"
    };

    internal static IReadOnlyList<AnchorInsert>? KeptInserts(
        RunTimelineStepConfig config, IReadOnlyList<ResolvedScreenInsert> inserts, JsonObject? insertsNode, int canvasWidth, int canvasHeight) =>
        config.ShadowOnly ? BuildKeptInserts(config, inserts, insertsNode, canvasWidth, canvasHeight) : null;

    internal static IReadOnlyList<AnchorInsert> BuildKeptInserts(
        RunTimelineStepConfig config,
        IReadOnlyList<ResolvedScreenInsert> inserts,
        JsonObject? insertsNode,
        int canvasWidth,
        int canvasHeight)
    {
        Dictionary<string, Guid> contentFiles = new(StringComparer.Ordinal);
        if (insertsNode?["appliedInserts"] is JsonArray applied)
        {
            foreach (JsonNode? node in applied)
            {
                if (node is not JsonObject item || item["regionId"]?.GetValue<string>() is not { Length: > 0 } regionId) continue;
                string? file = item["contentFileId"]?.GetValue<string>() ?? item["contentProjectFileId"]?.GetValue<string>();
                if (Guid.TryParse(file, out Guid fileId)) contentFiles[regionId] = fileId;
            }
        }

        bool insertAudioAvailable = insertsNode?["audio"]?["unavailable"]?.GetValue<bool>() != true;
        IReadOnlyList<string> keptIds = InsertPlateGuardPlanner.KeptIds(inserts);
        List<AnchorInsert> kept = [];
        for (int index = 0; index < inserts.Count; index++)
        {
            ResolvedScreenInsert insert = inserts[index];
            string? fill = InsertPlateGuardPlanner.DocumentColour(insert.GuardFillColor);
            Guid contentFileId = fill is null ? contentFiles.GetValueOrDefault(insert.RegionId) : Guid.Empty;
            if (fill is null && contentFileId == Guid.Empty) continue;
            (AnchorInsertMesh? mesh, _) = KeptMesh(insert.Mesh, canvasWidth, canvasHeight);
            ReelBolt.Shared.Editing.ChromaKeyer? matte = InsertSurfaceCarry.MatteOf(insert.Matte);
            ReelBolt.Shared.Editing.InsertReflections? reflections = InsertSurfaceCarry.ReflectionsOf(insert.TransferReflections);
            double windowSec = Math.Max(0, insert.OutputEndSec - insert.OutputStartSec);
            double playSec = config.MixInsertAudio && insertAudioAvailable && insert.ContentAudioLocalPath is not null
                ? Math.Min(insert.ContentAudioDurationSec, windowSec)
                : 0;
            if (playSec < InsertAudioMinPlaySec) playSec = 0;
            AnchorInsertFit? contentFit = insert.ContentFit is { } fit
                ? new AnchorInsertFit(FitWord(fit.Word), fit.TargetWidth, fit.TargetHeight, insert.ContentOverscan)
                : insert.ContentOverscan > 0
                    ? new AnchorInsertFit("stretch", 0, 0, insert.ContentOverscan)
                    : null;

            kept.Add(new AnchorInsert(
                keptIds[index], insert.OutputStartSec, insert.OutputEndSec, contentFileId,
                [.. insert.Keyframes.Select(k => new AnchorInsertCorner(k.FrameIndex, k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3))],
                matte?.Color, matte?.Similarity ?? 0, matte?.Blend ?? 0, matte?.PlateDominance,
                reflections?.Strength ?? 0, reflections?.Blur ?? 0,
                mesh,
                playSec,
                playSec > 0 ? config.InsertAudioGainDb : 0,
                playSec > 0 ? Math.Min(InsertAudioDeclicSec, playSec / 2.0) : 0,
                contentFit,
                contentFileId != Guid.Empty && insert.ContentIsVideo && config.InsertContentDips != InsertContentDipMode.Keep
                    ? config.InsertContentDips.ToString()
                    : null,
                fill));
        }

        return kept;
    }

    private static string FitWord(InsertContentFit word) => word switch
    {
        InsertContentFit.Contain => "contain",
        InsertContentFit.Cover => "cover",
        _ => "stretch"
    };

    /// <summary>
    /// The insert's surface grid as the timeline keeps it (control points in canvas fractions, row-major), and whether the grid moves between
    /// tracked frames. A moving grid is kept frame by frame so the timeline lays the compile's own mesh on every tracked frame.
    /// </summary>
    private static (AnchorInsertMesh? Mesh, bool Moving) KeptMesh(InsertMeshPlan? plan, int canvasWidth, int canvasHeight)
    {
        ReelBolt.Shared.Editing.InsertSurface? surface = InsertSurfaceCarry.SurfaceOf(plan, canvasWidth, canvasHeight);
        if (surface is null) return (null, false);
        AnchorInsertMesh mesh = new(surface.Columns, surface.Rows, surface.Points!,
            surface.Frames is { Count: > 0 } frames
                ? [.. frames.Select(f => new AnchorInsertMeshFrame(f.Frame, f.Points))]
                : null);
        return (mesh, surface.Frames is not null);
    }

    /// <summary>The horizontal Gaussian blur sigma of every compile whip (the whip is blurred sideways only).</summary>
    internal const double WhipBlurSigma = 14;

    /// <summary>The compile's resolved spans as the timeline keeps them: one footage stretch each, in play order, with its frame-snapped source range and where it starts in the program.</summary>
    internal static IReadOnlyList<AnchorResolvedSpan> BuildResolvedSpans(
        IReadOnlyList<ResolvedSpan> resolvedSpans, OutputTimeline timeline, Func<ResolvedSpan, double?>? safePadScale = null,
        IEnumerable<VideoEditKeepSpan>? keeps = null)
    {
        Dictionary<string, string> reasons = (keeps ?? [])
            .Where(k => !string.IsNullOrWhiteSpace(k.Reason))
            .GroupBy(k => k.FromId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Reason, StringComparer.Ordinal);
        return
        [.. resolvedSpans.Select((s, i) => new AnchorResolvedSpan(
            RunTimelineResolvedSpans.IdOf(i), AnchorResolvedSpanKinds.Footage, s.SourceIndex, s.SnappedStart, s.SnappedEnd,
            i < timeline.Placements.Count ? timeline.Placements[i].OutputStartSec : 0, s.Speed, s.OriginKeepFromIds ?? [],
            Flashes: s.Flashes is { Count: > 0 } flashes
                ? [.. flashes.Select(f => new AnchorSpanFlash(f.Frame, f.Color == "black" ? AnchorSpanFlash.Black : AnchorSpanFlash.White))]
                : null,
            SafePadScale: safePadScale?.Invoke(s),
            Whips: CarriedWhips(s),
            Reason: s.OriginKeepFromIds is { Count: > 0 } origins && reasons.TryGetValue(origins[0], out string? reason) ? reason : null))];
    }

    /// <summary>
    /// The compile's resolved spans with the generated clips it placed, each carried at its finished-film window: a seam bridge spliced into
    /// the cut becomes a span of its own kind in place of its synthetic footage, the cold opens lead the film, every cutaway covers its body
    /// window moved by the cold opens, and the end cards follow the body. A cold open or end card keeps its own sound unless the mode is
    /// <c>Mute</c>; a cutaway or seam bridge is picture only. A clip whose stored object cannot be named as a project file is carried
    /// without a file, so the run timeline reports it unplaced rather than dropping it unseen.
    /// </summary>
    private async Task<IReadOnlyList<AnchorResolvedSpan>> WithGeneratedClipsAsync(
        Guid projectId, IReadOnlyList<AnchorResolvedSpan> footage, GeneratedClipsPlan plan, SeamBridgeSplice bridges, double bodySec,
        GeneratedAudioMode audioMode, CancellationToken ct)
    {
        RunTimelineGeneratedClips registry = new(_workspace, _mediaProbe, _scopeFactory);
        double coldOpenSec = plan.ColdOpens.Sum(c => c.DurationSec);
        List<AnchorResolvedSpan> spans = [];
        foreach (AnchorResolvedSpan span in footage)
        {
            ResolvedSeamBridge? bridge = bridges.Bridges.FirstOrDefault(b => b.SourceIndex == span.SourceIndex);
            if (bridge is null)
            {
                spans.Add(span);
                continue;
            }

            Guid bridgeFile = await registry.RegisterAsync(projectId, bridge.StorageKey, ct);
            double start = span.OutputStartSec + coldOpenSec;
            double length = (span.SourceEndSec - span.SourceStartSec) / Math.Max(1e-9, span.Speed);
            spans.Add(span with
            {
                Kind = AnchorResolvedSpanKinds.SeamBridge,
                OriginIds = [bridge.ClipId],
                FileId = bridgeFile,
                OutputStartSec = start,
                OutputEndSec = start + length,
                Audio = false,
                Purpose = AnchorResolvedSpanKinds.SeamBridge,
                AnchorId = bridge.AnchorId,
                Flashes = null,
                SafePadScale = null,
                Whips = null
            });
        }

        int ordinal = 0;
        async Task AddAsync(ResolvedGeneratedClip clip, string kind, double start, double end, bool audio)
        {
            ordinal++;
            if (end <= start) return;
            Guid file = clip.StorageKey is { Length: > 0 } key ? await registry.RegisterAsync(projectId, key, ct) : Guid.Empty;
            spans.Add(new AnchorResolvedSpan(
                "gc" + ordinal, kind, 0, 0, clip.DurationSec, start, 1, [clip.ClipId], file, end, audio, kind, clip.AnchorId));
        }

        bool ownSound = audioMode != GeneratedAudioMode.Mute;
        double at = 0;
        foreach (ResolvedGeneratedClip clip in plan.ColdOpens)
        {
            await AddAsync(clip, AnchorResolvedSpanKinds.ColdOpen, at, at + clip.DurationSec, ownSound && clip.HasAudio);
            at += clip.DurationSec;
        }

        foreach (ResolvedGeneratedClip clip in plan.Cutaways)
            await AddAsync(clip, AnchorResolvedSpanKinds.Cutaway, clip.OutputStartSec + coldOpenSec, clip.OutputEndSec + coldOpenSec, false);

        at = coldOpenSec + bodySec;
        foreach (ResolvedGeneratedClip clip in plan.EndCards)
        {
            await AddAsync(clip, AnchorResolvedSpanKinds.EndCard, at, at + clip.DurationSec, ownSound && clip.HasAudio);
            at += clip.DurationSec;
        }

        return spans;
    }

    /// <summary>
    /// The compile's whip on a resolved span as the timeline keeps it: the outgoing frames start a step past the cut and slide to half a
    /// canvas width, the incoming frames start half a width away and slide to a step before it, both with the compile's sideways blur.
    /// </summary>
    internal static IReadOnlyList<AnchorSpanWhip>? CarriedWhips(ResolvedSpan span)
    {
        if (span.WhipWord is null || (span.WhipOutFrames <= 0 && span.WhipInFrames <= 0)) return null;
        double direction = string.Equals(span.WhipWord, "WhipRight", StringComparison.Ordinal) ? -1.0 : 1.0;
        List<AnchorSpanWhip> whips = [];
        if (span.WhipOutFrames > 0)
        {
            double step = direction * 0.5 / span.WhipOutFrames;
            whips.Add(new AnchorSpanWhip(AnchorSpanWhip.SideOut, span.WhipOutFrames, step, direction * 0.5, WhipBlurSigma, AnchorSpanWhip.EasingLinear));
        }

        if (span.WhipInFrames > 0)
        {
            double step = direction * 0.5 / span.WhipInFrames;
            whips.Add(new AnchorSpanWhip(AnchorSpanWhip.SideIn, span.WhipInFrames, -direction * 0.5, -step, WhipBlurSigma, AnchorSpanWhip.EasingLinear));
        }

        return whips;
    }

    /// <summary>True when the single-pass encoder writes no sound ramp at all: more than <see cref="TransitionFilterBuilder.MaxAudioRampTerms"/> audio-only seams and no segmented encode (which ramps every span by itself).</summary>
    internal static bool AudioRampSkipped(bool segmentedEncode, IReadOnlyList<SeamPlan> seamPlans) =>
        !segmentedEncode && seamPlans.Count(p => p.Treatment == SeamTreatment.AudioOnly) > TransitionFilterBuilder.MaxAudioRampTerms;

    /// <summary>
    /// The sound layout a plan-only compile states for the film it does not encode: the segmented encoder converts every span to stereo, the
    /// single-pass encoder keeps the source layout (a sound ramp or a picture fade never changes it), and any music bed, sound effects,
    /// spoken lines or mixed overlay sound make it stereo on either path.
    /// </summary>
    private static string DeliveredAudioLayout(
        bool segmentedEncode, IEnumerable<int?> sourceChannels, ResolvedMusic? music, IReadOnlyCollection<ResolvedSfxCue> sfx,
        IReadOnlyCollection<ResolvedVoiceoverLine> voice, IReadOnlyList<ResolvedMediaOverlayEntry> overlays) =>
        ReelBolt.Shared.Editing.ProgramAudioLayout.Delivered(
            sourceChannels, segmentedEncode || music is not null || sfx.Count > 0 || voice.Count > 0 || HasMixedMediaOverlayAudio(overlays));

    /// <summary>
    /// What a timeline-edition compile resolved for the whole program, in the words and seconds the timeline lays out: the music level the
    /// compile was given, the start and end fades after its own collapse rule, and each seam that is not a plain cut (matched to the kept span
    /// it leads into by resolved span id, the same way the shadow seams are). Null when it resolved none of them.
    /// </summary>
    internal static AnchorProgramPlan? BuildProgramPlan(
        RunTimelineStepConfig config, ResolvedMusic? music, ProgramFadeResolved? programFade, IReadOnlyList<SeamPlan> seamPlans,
        IReadOnlyList<ResolvedSpan> resolvedSpans, string? audioLayout = null, bool audioRampSkipped = false)
    {
        string? keptLayout = audioLayout is null or ReelBolt.Shared.Editing.ProgramAudioLayout.Stereo ? null : audioLayout;
        double? gain = music is not null && config.MusicGainDb is { } g ? g : null;
        AnchorProgramFade? fade = programFade is null ? null
            : new AnchorProgramFade(programFade.VideoInSec, programFade.VideoOutSec, programFade.AudioInSec, programFade.AudioOutSec, programFade.Color);
        List<AnchorSeam> seams = [];
        foreach (SeamPlan plan in seamPlans)
        {
            if (plan.Treatment == SeamTreatment.HardCut) continue;
            // The single-pass encoder writes no sound ramp at all above the cap (it reports audioRampSkipped): those cuts stay plain audio cuts.
            if (audioRampSkipped && plan.Treatment == SeamTreatment.AudioOnly) continue;
            string? span = plan.SeamIndex + 1 < resolvedSpans.Count ? RunTimelineResolvedSpans.IdOf(plan.SeamIndex + 1) : null;
            string treatment = plan.Treatment switch
            {
                SeamTreatment.AudioOnly => "audioOnly",
                SeamTreatment.DipCut => "dipCut",
                _ => "blend"
            };
            seams.Add(new AnchorSeam(span ?? "seam" + plan.SeamIndex, treatment, plan.DurationSec, plan.OverlapSec, plan.XfadeTransition));
        }

        // A compile that had seams keeps a plan even when it laid none of them (every ramp skipped): the plan's absence means "written before it existed".
        bool hadSeams = seamPlans.Any(p => p.Treatment != SeamTreatment.HardCut);
        return gain is null && fade is null && seams.Count == 0 && !hadSeams && keptLayout is null ? null : new AnchorProgramPlan(gain, fade, seams, keptLayout);
    }

    /// <summary>
    /// What a person can do about a shadow that was not written whole. A dropped spoken line is the engine's own gap (its recording did not
    /// reach the film), never the customer's edit, and is reported apart from every other drop; a transition is changed by picking another one
    /// (or none); anything else the customer can fix is removed or changed.
    /// </summary>
    internal static string ShadowFailureMessage(ShadowTimelineOutcome? shadow)
    {
        if (shadow is { Dropped.Count: > 0 })
        {
            List<TimelineActionDrop> narration = [.. shadow.Dropped.Where(d => d.Reason == TimelineDropReason.VoiceLineUnregistered)];
            List<TimelineActionDrop> other = [.. shadow.Dropped.Where(d => d.Reason != TimelineDropReason.VoiceLineUnregistered)];

            string narrationGap = narration.Count == 0
                ? ""
                : $"{narration.Count} narration line{(narration.Count == 1 ? "" : "s")} of this edit could not be placed. This is a gap on our side: nothing you changed needs fixing, and the film will be made from {(narration.Count == 1 ? "this line" : "these lines")} when it is closed.";
            if (other.Count == 0) return narrationGap;

            string reasons = string.Join(", ", other.Select(d => DropReasonWords(d.Reason)).Distinct());
            string advice = other.All(d => d.Reason == TimelineDropReason.TransitionUnplaceable)
                ? "Pick another transition, or no transition, and run it again."
                : "Remove or change that part and run it again.";
            string parts = $"{other.Count} part(s) of this edit ({reasons}) cannot be placed on the film. {advice}";
            return narrationGap.Length == 0 ? parts : parts + " " + narrationGap;
        }

        return "The run timeline could not be written, and the film is rendered from it. Try the run again.";
    }

    /// <summary>True when the only things a shadow could not place are spoken lines whose recording did not reach the film: the engine's own gap, never the customer's edit.</summary>
    internal static bool IsOurSpokenLineGap(ShadowTimelineOutcome shadow) =>
        shadow.Dropped.Count > 0 && shadow.Dropped.All(d => d.Reason == TimelineDropReason.VoiceLineUnregistered);

    private static string DropReasonWords(TimelineDropReason reason) => reason switch
    {
        TimelineDropReason.PartMissing => "something the edit names that is not in this run",
        TimelineDropReason.SettingRejected => "a setting the film cannot take as written",
        TimelineDropReason.TransitionUnplaceable => "a transition that does not fit between its two clips",
        TimelineDropReason.FadeMissing => "a fade at the start or end of the video that the run does not hold",
        TimelineDropReason.AnchorCutAway => "something placed on footage that was cut away",
        TimelineDropReason.VoiceLineUnregistered => "a narration line with no audio file",
        TimelineDropReason.Overlap => "overlapping items",
        _ => "an item that could not be placed",
    };

    /// <summary>The failure code of a shadow that must fail: a drop is the render's own gap (refunded, not retried); a missing or refused write is transient.</summary>
    internal static string ShadowFailureCode(ShadowTimelineOutcome? shadow) => shadow is { Dropped.Count: > 0 }
        ? (IsOurSpokenLineGap(shadow) ? "NARRATION_LINE_NOT_PLACED" : "RENDER_PART_UNPLACEABLE")
        : "RENDER_NOT_WRITTEN";

    /// <summary>On the new engine the film renders from the shadow, so one that was not written whole (refused, absent, or with any action dropped) fails the step; otherwise it stays advisory.</summary>
    internal static bool ShadowMustFail(IEnumerable<WorkflowStep> allSteps, ShadowTimelineOutcome? shadow) =>
        ReelBolt.Shared.Workflows.ChangeRequests.StepChangeCapabilities.RunsOnNewEngine(allSteps) && (shadow is null || shadow.Refusals.Count > 0 || shadow.Dropped.Count > 0);

    /// <summary>
    /// Writes the advisory shadow timeline of this compile. Resolves the run-timeline writer from a fresh scope; when none is
    /// registered, or anything fails, it logs and returns: the compile result is never affected.
    /// </summary>
    private async Task<ShadowTimelineOutcome?> WriteShadowTimelineAsync(StepExecutionContext context, Func<ShadowTimelineInputs> buildInputs)
    {
        try
        {
            // Built inside the try: a malformed artifact (a duplicate or empty shot id) must never fail the compile.
            ShadowTimelineInputs inputs = buildInputs();
            using IServiceScope scope = _scopeFactory.CreateScope();
            IRunTimelineWriter? timelineWriter = scope.ServiceProvider.GetService<IRunTimelineWriter>();
            if (timelineWriter is null)
            {
                _logger.LogDebug("Run timeline step {StepOrder}: shadowTimeline is on but no run timeline writer is registered", context.Step.StepOrder);
                return null;
            }

            IReadOnlyList<ShadowFamily> families = context.AllSteps.Any(RenderPlanStep.IsCutOnly)
                ? ShadowTimelineFamilies.Except("cut", "generated")
                : ShadowTimelineFamilies.All;
            return await new ShadowTimelineWriter(timelineWriter, _logger, new TimelineFold(new TimelinePrimitives(), inputs.Anchors ?? new NoTimelineAnchors()), inputs.Anchors).WriteAsync(
                new ShadowTimelineTarget(context.Execution.Id, context.Execution.ProjectId, context.Step.Id, context.StepResultId),
                inputs, context.CancellationToken, families);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Run timeline step {StepOrder}: the shadow timeline could not be written; the compile is unaffected", context.Step.StepOrder);
            return null;
        }
    }

    /// <summary>
    /// A compile that censors writes, into its OWN output: how many regions it resolved, the windows it censored (widened outward to whole frames),
    /// and the picture placements it produced with their SHA-256 and frame rate. A render of a run timeline blanks those windows and renders only a
    /// head that plays exactly those placements (<see cref="RunTimelineCensorGuard"/>). Any other compile adds nothing.
    /// </summary>
    internal static void AddCensorMembers(
        JsonObject outputSummary, RunTimelineStepConfig config, IReadOnlyList<ResolvedCensorRegion> censors, OutputTimeline timeline,
        IReadOnlyList<ResolvedSpan> spans, VideoAnalysisMedia canonicalMedia, IReadOnlyList<VideoAnalysisSourceInfo>? sources = null)
    {
        if (config.CensorLabels?.Any(l => !string.IsNullOrWhiteSpace(l)) != true)
            return;
        outputSummary[RunTimelineCensorGuard.RegionsMember] = censors.Count;
        outputSummary[RunTimelineCensorGuard.WindowsMember] = RunTimelineCensorGuard.WindowsNode(CensorTranslator.Windows([.. censors]).Select(w => w.Window));
        CensorPlacement[] placements =
        [
            .. timeline.Placements.Select(pl => new CensorPlacement(
                spans[pl.SpanIndex].SourceIndex, spans[pl.SpanIndex].SnappedStart, spans[pl.SpanIndex].SnappedEnd,
                pl.OutputStartSec, pl.OutputEndSec, spans[pl.SpanIndex].Speed, SourceAsset(sources, spans[pl.SpanIndex].SourceIndex)))
        ];
        outputSummary[RunTimelineCensorGuard.PlacementsMember] = RunTimelineCensorGuard.PlacementsNode(placements);
        outputSummary[RunTimelineCensorGuard.PlacementsShaMember] = RunTimelineCensorGuard.PlacementsSha(placements);
        outputSummary[RunTimelineCensorGuard.FpsMember] = canonicalMedia.FpsDen > 0 ? canonicalMedia.FpsNum / (double)canonicalMedia.FpsDen : 30d;
        if (censors.Count > 0 && canonicalMedia.Width > 0 && canonicalMedia.Height > 0)
            RunTimelineCensorRegions.Write(outputSummary, BuildCensorPlan(config, censors, canonicalMedia.Width, canonicalMedia.Height));
    }

    /// <summary>The compile's resolved regions as the run timeline keeps them: each target's label, style, padding and hold, its program window and the tracked corners of every frame, on the compile's canvas.</summary>
    internal static AnchorCensorPlan BuildCensorPlan(RunTimelineStepConfig config, IReadOnlyList<ResolvedCensorRegion> censors, int canvasWidth, int canvasHeight)
    {
        Dictionary<string, int> ordinals = new(StringComparer.Ordinal);
        List<AnchorCensorRegion> regions = [];
        foreach (ResolvedCensorRegion r in censors)
        {
            int ordinal = ordinals.GetValueOrDefault(r.RegionId);
            ordinals[r.RegionId] = ordinal + 1;
            regions.Add(new AnchorCensorRegion(
                CensorTranslator.WindowId(r.RegionId, ordinal), r.Label, config.CensorStyle.ToString(), r.Padding, Math.Clamp(config.CensorHoldSec, 0, 3),
                r.SourceIndex, r.OutputStartSec, r.OutputEndSec, r.FpsNum, r.FpsDen,
                [.. r.Keyframes.Select(k => new AnchorCensorBox(k.FrameIndex, k.X0, k.Y0, k.X1, k.Y1, k.X2, k.Y2, k.X3, k.Y3))]));
        }

        return new AnchorCensorPlan(canvasWidth, canvasHeight, regions);
    }

    /// <summary>The file a source index is, as the shadow timeline's anchors know it (project file, else step result); null when the artifact does not say.</summary>
    internal static ReelBolt.Shared.Editing.AssetRef? SourceAsset(IReadOnlyList<VideoAnalysisSourceInfo>? sources, int sourceIndex) =>
        sources?.FirstOrDefault(s => s.SourceIndex == sourceIndex) is { } s
            ? s.ProjectFileId is { } file ? new ReelBolt.Shared.Editing.AssetRef(ReelBolt.Shared.Data.Models.AssetRefKind.ProjectFile, file)
                : s.StepResultId is { } result ? new ReelBolt.Shared.Editing.AssetRef(ReelBolt.Shared.Data.Models.AssetRefKind.StepResult, StepResultId: result) : null
            : null;

    /// <summary>True when the compile's run timeline was written whole: its shadow wrote, with nothing dropped and nothing refused.</summary>
    internal static bool TimelineWhole(ShadowTimelineOutcome? shadow) => shadow is { Dropped.Count: 0, Refusals.Count: 0 };

    /// <summary>The <c>timelineDrops</c> member of a ShadowOnly compile's output: what its new batches could not place, or null (any other compile, or nothing dropped).</summary>
    internal static JsonArray? TimelineDropsNode(bool shadowOnly, ShadowTimelineOutcome? shadow) =>
        shadowOnly && shadow is { Dropped.Count: > 0 }
            ? new JsonArray([.. shadow.Dropped.Select(d => (JsonNode)new JsonObject { ["item"] = d.Id, ["reason"] = d.Reason.ToString() })])
            : null;

    /// <summary>The resolved region effects as the run timeline keeps them: effect word, strength, feather, opacity, the analysis and the tracks by source.</summary>
    internal static IReadOnlyList<AnchorRegionEffect> BuildAnchorRegionEffects(
        IReadOnlyList<ResolvedRegionEffect> effects, IReadOnlyList<ResolvedRegionMask> masks, Guid? analysisStepResultId)
    {
        string? analysis = analysisStepResultId?.ToString();
        List<AnchorRegionEffect> kept = [];
        for (int i = 0; i < effects.Count; i++)
        {
            ResolvedRegionEffect effect = effects[i];
            List<AnchorRegionTrack> tracks = [];
            foreach (IGrouping<int, ResolvedRegionMask> source in effect.MaskIndexes
                         .Where(idx => idx >= 0 && idx < masks.Count).Select(idx => masks[idx]).GroupBy(m => m.SourceIndex))
            {
                tracks.Add(new AnchorRegionTrack(
                    source.Key,
                    [.. source.Select(m => m.TrackId).Distinct(StringComparer.Ordinal)],
                    [.. source.SelectMany(m => m.Windows)
                        .Select(w => new AnchorWindow(Math.Round(w.OutputStartSec, 3), Math.Round(w.OutputEndSec, 3)))
                        .Distinct()]));
            }

            kept.Add(new AnchorRegionEffect(
                "re" + i, effect.Effect.ToString().ToLowerInvariant(), effect.Invert, effect.Strength, effect.FeatherPx, effect.Opacity,
                analysis, tracks, effect.Window?.FromSec, effect.Window?.ToSec, effect.Window?.Never ?? false));
        }

        return kept;
    }

    private static void MarkFollowDropped(List<MotionReportEntry> report, string trackId, string reason)
    {
        int i = report.FindIndex(e => e.Applied && e.EventId == trackId);
        if (i >= 0)
            report[i] = report[i] with { Applied = false, Reason = reason };
    }

    /// <summary>
    /// The voice lines the compile placed (a pick-up's included) and its dialogue gate, as the run timeline keeps them. The windows are the
    /// gate's own merged windows, unrounded. Null when there is neither a line nor a gate. A line's file is its project file (empty when it
    /// has none yet: the fold then refuses its placement by name); the voice it was spoken in is recorded on it.
    /// </summary>
    /// <summary>The sound the compile mixed in, as the timeline keeps it: each cue's level in dB, play length and fade-out. Null when it mixed no cue.</summary>
    internal static AnchorSoundMix? BuildSoundMix(IReadOnlyList<ResolvedSfxCue> sfx, ResolvedMusic? music = null)
    {
        if (sfx.Count == 0 && music is null) return null;
        static double Db(double linear) => 20.0 * Math.Log10(Math.Max(linear, 1e-5));
        AnchorMusicBed? bed = music is null ? null : new AnchorMusicBed(
            music.AnchorId, Db(music.BedGainLinear), Db(music.DuckGainLinear), music.RampSec, music.FadeInSec, music.FadeOutSec, music.PlayEndSec,
            music.LoopInput, music.StartShiftSec, [.. music.LiftWindows.Select(w => new AnchorWindow(w.StartSec, w.EndSec))], music.Limit,
            music.ProjectFileId, music.TrackDurationSec);
        if (sfx.Count == 0 && bed is null) return null;
        return new AnchorSoundMix([.. sfx.Select(c => new AnchorSfxCue(c.SfxId, c.AnchorId, Db(c.GainLinear), c.PlayDurationSec, c.FadeOutSec, c.OutputStartSec))], bed);
    }

    /// <summary>
    /// The caption look the compile burns with, as the run timeline keeps it: the resolved style, size, colours, band rectangle and text inset, from
    /// the same <see cref="CaptionLayout"/> and <see cref="CaptionFilterBuilder"/> formulas the compile uses. Null when the compile burns no caption.
    /// </summary>
    internal static AnchorCaptionLook? BuildCaptionLook(RunTimelineStepConfig config, int width, int height)
    {
        if (!config.EnableCaptions) return null;
        static string Pick(string? value, string fallback, bool allowNone)
        {
            if (allowNone && string.Equals(value, "none", StringComparison.OrdinalIgnoreCase)) return "none";
            return CaptionColor.TryParse(value, out _) ? value!.Trim() : fallback;
        }

        int w = Math.Max(16, width), h = Math.Max(16, height);
        CaptionLayout layout = CaptionLayout.Resolve(w, h, config.CaptionStyle, config.CaptionFontSizePct, config.CaptionPosition);
        int fontSize = layout.FontSizePx;
        int boxH = (int)Math.Round(fontSize * 1.7);
        int boxX = (int)Math.Round(w * 0.08);
        int boxW = w - 2 * boxX;
        int boxY = h - (int)Math.Round(h * 0.10) - boxH;
        int textPadX = Math.Max(4, (int)Math.Round(fontSize * 0.5));
        CaptionFont font = config.CaptionFont == CaptionFont.Auto ? CaptionFontCatalog.ForStyle(config.CaptionStyle) : config.CaptionFont;
        return new AnchorCaptionLook(
            config.CaptionStyle.ToString(), fontSize,
            Pick(config.CaptionFontColor, "white", allowNone: false), Pick(config.CaptionBoxColor, "black@0.6", allowNone: true),
            boxX, boxY, boxW, boxH, textPadX, layout.Position.ToString(),
            CaptionFontCatalog.Get(font).Font.ToString(), Pick(config.CaptionHighlightColor, "yellow", allowNone: false));
    }

    internal static AnchorVoiceMix? BuildVoiceMix(IReadOnlyList<ResolvedVoiceoverLine> lines, DialogueGate? gate, double holdSec = 0)
    {
        if (lines.Count == 0 && gate is null && holdSec <= 0) return null;
        AnchorDialogueGate? kept = gate is null ? null : new AnchorDialogueGate(
            gate.Mode, 20 * Math.Log10(Math.Max(1e-6, gate.DuckGainLinear)), (int)Math.Round(gate.RampSec * 1000),
            [.. DialogueGate.Merge(gate.DuckWindows).Select(w => new AnchorWindow(w.Start, w.End))],
            [.. DialogueGate.Merge(gate.MuteWindows).Select(w => new AnchorWindow(w.Start, w.End))]);
        return new AnchorVoiceMix([.. lines.Select(l => new AnchorVoiceLine(l.LineId, l.ProjectFileId, l.OutputStartSec, l.PlayDurationSec,
            l.ProjectVoiceId?.ToString("D") ?? RecordedProjectVoice(l) ?? RunTimelineVoiceMix.LibraryVoice, l.RemoteVoiceId))], kept, holdSec);
    }
}
