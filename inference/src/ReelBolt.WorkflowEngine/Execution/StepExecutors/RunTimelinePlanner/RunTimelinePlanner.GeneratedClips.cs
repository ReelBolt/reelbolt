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
    // Generated clips (plan §5 Wave A): manifest resolution + the placement table. Soft-failure
    // only, exactly like graphics/music/inserts/grade/SFX — an unresolvable or malformed manifest,
    // an unavailable clip, an anchor that was cut away, a purpose this wave does not implement, and
    // a clip over MaxGeneratedClips ALL degrade PER CLIP, and none of them can take the cut
    // hostage. The only hard failure in this whole addition is the StreamCopy combination, checked
    // up front with every other pure config error (GENERATED_CLIPS_REQUIRE_REENCODE).
    //
    // There is deliberately NO per-purpose placement configuration: placement derives from the
    // manifest's own per-clip `purpose`, exactly as graphics/inserts derive from their plan's own
    // items — a second config surface would only let the two disagree.
    //
    // What this wave places:
    //   * Cutaway   — replaces the PICTURE ONLY over the anchor's output-timeline window, leaving
    //                 the base audio chain completely untouched (dialogue continuous, J/L-cut).
    //   * ColdOpen  — prepended as its own concat segment.
    //   * EndCard   — appended as its own concat segment.
    // SeamBridge/Extend/ScreenContent are waves B/C and degrade with
    // `not_supported_in_this_wave` rather than being silently misplaced as one of the three above.
    // ---------------------------------------------------------------------

    /// <summary>One generated clip this wave actually places, already downloaded and normalized.</summary>
    /// <param name="ClipId">The manifest's own clip id, reported verbatim.</param>
    /// <param name="Purpose">The manifest's purpose word, trimmed and lower-cased.</param>
    /// <param name="LocalPath">Local scratch path of the NORMALIZED clip (see <see cref="GeneratedClipNormalizer"/>).</param>
    /// <param name="DurationSec">The normalized clip's own PROBED duration — never the manifest's requested number.</param>
    /// <param name="HasAudio">Whether the normalized clip really carries an audio stream. Probed, never assumed — a silent clip gets matching-duration <c>anullsrc</c> synthesized exactly as the multi-source path does per span.</param>
    /// <param name="AnchorId">The offered cut-anchor id the manifest named (Cutaway only).</param>
    /// <param name="OutputStartSec">Cutaway only: where the picture replacement begins on the OUTPUT timeline.</param>
    /// <param name="OutputEndSec">Cutaway only: where it ends.</param>
    internal sealed record ResolvedGeneratedClip(
        string ClipId,
        string Purpose,
        string LocalPath,
        double DurationSec,
        bool HasAudio,
        string? AnchorId = null,
        double OutputStartSec = 0,
        double OutputEndSec = 0,
        /// <summary>Set by a dynamic edit: the window edges are whole frames, and the encode writes them half a frame early so the frames on and off are exact.</summary>
        bool FrameSnapped = false,
        /// <summary>The stored object the clip was downloaded from, which the run timeline names as its file.</summary>
        string? StorageKey = null);

    /// <summary>One manifest clip that was NOT applied, with the single reason it was not.</summary>
    internal sealed record DroppedGeneratedClip(string ClipId, string? Purpose, string Reason);

    internal sealed record GeneratedClipsPlan(
        IReadOnlyList<ResolvedGeneratedClip> ColdOpens,
        IReadOnlyList<ResolvedGeneratedClip> EndCards,
        IReadOnlyList<ResolvedGeneratedClip> Cutaways,
        IReadOnlyList<DroppedGeneratedClip> Dropped,
        /// <summary>Total seconds a cold open / end card adds to the finished piece (0 for cutaways, which replace picture in place).</summary>
        double AddedSec,
        /// <summary>The <c>generatedClips</c> EDL/outputSummary node — null exactly when EnableGeneratedClips is false.</summary>
        JsonObject? Node,
        /// <summary>Wave C: ScreenContent clips routed to the tracked-insert path (they spend INSERT slots, never MaxGeneratedClips). Appended, defaulted.</summary>
        IReadOnlyList<PendingScreenContentInsert>? ScreenContentInserts = null)
    {
        /// <summary>Nothing to apply — the untouched pre-wave encode path.</summary>
        public static readonly GeneratedClipsPlan None = new([], [], [], [], 0, null);

        /// <summary>
        /// Every clip that needs its own ffmpeg <c>-i</c>, in the order
        /// <see cref="EncodeReencodeSegmentedAsync"/> assigns input indices from its own
        /// <c>generatedInputBase</c>.
        /// </summary>
        public IEnumerable<ResolvedGeneratedClip> AllClips => ColdOpens.Concat(EndCards).Concat(Cutaways);

        /// <summary>Whether a cold open and/or an end card is present — i.e. whether the segmented encode needs its generated <c>concat</c> stage at all.</summary>
        public bool HasSegments => ColdOpens.Count > 0 || EndCards.Count > 0;

        /// <summary>Whether anything at all was applied.</summary>
        public bool Any => HasSegments || Cutaways.Count > 0;
    }

    /// <summary>
    /// Builds the <c>generatedClips</c> node shared by the EDL and <c>outputSummary</c>. Only ever
    /// built when <see cref="RunTimelineStepConfig.EnableGeneratedClips"/> is true, so its presence
    /// is itself the "enabled" signal — exactly like <c>graphics</c>/<c>music</c>/<c>inserts</c>/
    /// <c>colorGrade</c>/<c>sfx</c>.
    /// </summary>
    private static JsonObject BuildGeneratedClipsNode(
        RunTimelineStepConfig config,
        int? manifestStepOrder,
        int cutawaysApplied,
        int coldOpensApplied,
        int endCardsApplied,
        IReadOnlyList<DroppedGeneratedClip> dropped,
        string? reason = null,
        int seamBridgesApplied = 0,
        // Wave C (appended, defaulted): both keys are written ONLY when present, so every pre-wave-C
        // node is byte-identical.
        int screenContentRouted = 0,
        JsonObject? takeSelection = null)
    {
        JsonNode? stepOrderNode = manifestStepOrder.HasValue
            ? JsonValue.Create(manifestStepOrder.Value)
            : null;

        var node = new JsonObject
        {
            ["enabled"] = true,
            ["manifestStepOrder"] = stepOrderNode,
            ["appliedCount"] = cutawaysApplied + coldOpensApplied + endCardsApplied + seamBridgesApplied,
            ["cutawaysApplied"] = cutawaysApplied,
            ["seamBridgesApplied"] = seamBridgesApplied,
            ["coldOpensApplied"] = coldOpensApplied,
            ["endCardsApplied"] = endCardsApplied,
            ["maxGeneratedClips"] = Math.Max(0, config.MaxGeneratedClips),
            ["dropped"] = new JsonArray(dropped.Select(d => (JsonNode)new JsonObject
            {
                ["clipId"] = d.ClipId,
                ["purpose"] = d.Purpose,
                ["reason"] = d.Reason
            }).ToArray())
        };

        if (reason is not null)
            node["reason"] = reason;

        if (screenContentRouted > 0)
            node["screenContentRoutedToInserts"] = screenContentRouted;

        if (takeSelection is not null)
            node["takeSelection"] = takeSelection;

        return node;
    }

    /// <summary>
    /// Resolves <see cref="RunTimelineStepConfig.GeneratedClips"/> to the generating
    /// <c>VideoGenerate</c> step's per-clip manifest (that step's <c>ArtifactStorageKey</c>),
    /// downloads and normalizes every usable clip, and builds this wave's placement table.
    /// </summary>
    /// <remarks>
    /// Mirrors <see cref="ResolveAnalysisArtifactKeyAsync"/>'s <c>StepOutputHistory</c> lookup
    /// (LastOrDefault by StepOrder for <c>Step</c>; the entry before the current step for
    /// <c>Previous</c>). Every failure past the up-front config checks is SOFT: the caller simply
    /// gets <see cref="GeneratedClipsPlan.None"/> plus a populated node, and the cut proceeds.
    /// </remarks>
    private async Task<GeneratedClipsPlan> ResolveGeneratedClipsAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        OutputTimeline? timeline,
        IMediaWorkspace workspace,
        HashSet<string> offeredIdSet,
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes,
        CancellationToken ct,
        SeamBridgeSplice? bridges = null,
        IReadOnlyList<AlternationWindow>? alternationWindows = null,
        GeneratedClipsPlan? segmentPass = null)
    {
        bridges ??= SeamBridgeSplice.None;
        // QA-DYN-54: two passes. With no timeline this is the SEGMENT pass (cold open and end card only: download, normalise, probe), run
        // before the beat sync because the cold open's length decides where the music plays against the body. With a timeline it is the
        // full pass and reuses what the segment pass resolved (nothing is downloaded twice); a segment clip keeps its slot.
        bool segmentsOnly = timeline is null;
        var dropped = new List<DroppedGeneratedClip>(segmentsOnly ? [] : bridges.Dropped);
        int? manifestStepOrder = null;
        int bridgesApplied = bridges.Bridges.Count;
        var screenContent = new List<PendingScreenContentInsert>();
        JsonObject? takeSelectionNode = null;

        GeneratedClipsPlan Fail(string reason, string message)
        {
            _logger.LogWarning(
                "Run timeline step {StepOrder}: generated clips not applied ({Reason}): {Message}",
                context.Step.StepOrder, reason, message);

            return new GeneratedClipsPlan(
                [], [], [], dropped, 0,
                BuildGeneratedClipsNode(config, manifestStepOrder, 0, 0, 0, dropped, reason, bridgesApplied,
                    screenContentRouted: screenContent.Count, takeSelection: takeSelectionNode));
        }

        if (config.GeneratedClips is null)
        {
            return Fail("plan_unresolved", "No GeneratedClips step reference is configured.");
        }

        // ---- Resolve the generating step's ArtifactStorageKey from StepOutputHistory ----

        StepOutputHistoryEntry? entry = config.GeneratedClips.From switch
        {
            // The entry immediately BEFORE this step in execution order. Index-based (rather than
            // "the last entry with a lower StepOrder") so a ReviewLoop loop-back's stale duplicate
            // history entries cannot make "Previous" resolve to something other than the step that
            // actually ran right before this one.
            ExtractInputSource.Previous => context.CurrentStepIndex > 0 &&
                                           context.CurrentStepIndex - 1 < context.StepOutputHistory.Count
                ? context.StepOutputHistory[context.CurrentStepIndex - 1]
                : context.StepOutputHistory.LastOrDefault(),
            // LastOrDefault, not FirstOrDefault — the identical rationale
            // ResolveAnalysisArtifactKeyAsync's own lookup carries: after a loop-back,
            // StepOutputHistory can hold two entries for the same StepOrder and an explicit
            // step-order reference must always resolve to that step's MOST RECENT output.
            ExtractInputSource.Step => config.GeneratedClips.StepOrder.HasValue
                ? context.StepOutputHistory.LastOrDefault(h => h.StepOrder == config.GeneratedClips.StepOrder.Value)
                : null,
            _ => null
        };

        if (entry is null)
        {
            return Fail(
                "plan_unresolved",
                $"GeneratedClips input ({DescribeInputRef(config.GeneratedClips)}) did not resolve to a step output in this execution.");
        }

        manifestStepOrder = entry.StepOrder;

        if (string.IsNullOrWhiteSpace(entry.ArtifactStorageKey))
        {
            return Fail(
                "plan_unresolved",
                $"Step {entry.StepOrder} produced no ArtifactStorageKey; the per-clip generated-clip manifest is required to place anything.");
        }

        // ---- Download + parse the manifest. A manifest that cannot be fetched or parsed is
        // indistinguishably "nothing was planned" from this step's point of view, so both degrade
        // to nothing applied. ----

        const string ManifestVirtualPath = "generated-clips.json";
        JsonNode? manifestRoot;
        try
        {
            await workspace.StageAsync(entry.ArtifactStorageKey, ManifestVirtualPath, ct);

            string manifestJson = await ReadWorkspaceTextAsync(workspace, ManifestVirtualPath, ct);
            manifestRoot = JsonNode.Parse(manifestJson);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail("manifest_invalid", $"The generated-clip manifest could not be downloaded/parsed: {ex.Message}");
        }

        if (manifestRoot is not JsonObject manifest || manifest["clips"] is not JsonArray clipsArray)
        {
            return Fail(
                "manifest_invalid",
                "The generated-clip manifest did not contain a 'clips' array — nothing to place.");
        }

        // ---- Wave C (#93 phase 4): the dailies room's take selection, when configured. Resolved
        // ONCE here; an unresolvable/malformed selection degrades to "no filter" (every take still
        // flows through exactly as before) and says so on the node, never failing the compile.
        // Seam bridges were spliced by ResolveSeamBridgesAsync before this point and are not
        // filtered by the selection. ----
        TakeSelectionFilter? takeFilter = null;
        if (config.TakeSelection is not null)
        {
            (takeFilter, takeSelectionNode) = ResolveTakeSelectionFilter(context, config.TakeSelection);
            takeFilter?.Prime(clipsArray);
        }

        // ---- The placement table: per clip, in manifest order, each independently degradable. ----

        int maxGeneratedClips = Math.Max(0, config.MaxGeneratedClips);
        List<ResolvedGeneratedClip> coldOpens = [];
        List<ResolvedGeneratedClip> endCards = [];
        List<ResolvedGeneratedClip> cutaways = [];
        int clipOrdinal = 0;

        foreach (JsonNode? clipNode in clipsArray)
        {
            clipOrdinal++;

            if (clipNode is not JsonObject clipObject)
            {
                dropped.Add(new DroppedGeneratedClip($"#{clipOrdinal}", null, "clip_not_available"));
                continue;
            }

            string clipId = clipObject["clipId"]?.GetValue<string>() is { Length: > 0 } id ? id : $"#{clipOrdinal}";
            string? purposeRaw = clipObject["purpose"]?.GetValue<string>();
            string purpose = purposeRaw?.Trim().ToLowerInvariant() ?? string.Empty;

            // Seam bridges were already spliced into the cut (or dropped, with their own reason)
            // by ResolveSeamBridgesAsync, before the output timeline was built.
            if (purpose == PurposeSeamBridge)
                continue;

            // The segment pass looks at cold opens and end cards alone: everything else is the full pass's business.
            if (segmentsOnly && purpose is not (PurposeColdOpen or PurposeEndCard))
                continue;

            // Wave C: the take filter runs BEFORE purpose classification so a non-selected take of
            // any purpose is dropped with one reason, and never spends a download or a slot.
            if (takeFilter is not null && !takeFilter.Admits(clipObject, clipId, out string takeReason))
            {
                dropped.Add(new DroppedGeneratedClip(clipId, string.IsNullOrEmpty(purpose) ? null : purpose, takeReason));
                continue;
            }

            // Wave C: ScreenContent is routed to the tracked-insert path, not placed here.
            if (purpose == PurposeScreenContent)
            {
                ClassifyScreenContentCandidate(context, config, artifact, offeredIdSet, idTimes, dropped, screenContent, clipObject, clipId, clipOrdinal);
                continue;
            }

            // ((15)) Wave B: never silently misplaced as a cutaway or a segment.
            if (DeferredPurposeWords.Contains(purpose))
            {
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, "not_supported_in_this_wave"));
                continue;
            }

            bool isCutaway = purpose == PurposeCutaway;
            bool isColdOpen = purpose == PurposeColdOpen;
            bool isEndCard = purpose == PurposeEndCard;
            if (!isCutaway && !isColdOpen && !isEndCard)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, string.IsNullOrEmpty(purpose) ? null : purpose, "unknown_purpose"));
                continue;
            }

            // The segment pass already resolved this clip (or already said why not): the full pass takes its answer.
            if (segmentPass is not null && (isColdOpen || isEndCard))
            {
                ResolvedGeneratedClip? resolvedBefore = (isColdOpen ? segmentPass.ColdOpens : segmentPass.EndCards).FirstOrDefault(c => c.ClipId == clipId);
                if (resolvedBefore is not null)
                {
                    (isColdOpen ? coldOpens : endCards).Add(resolvedBefore);
                    continue;
                }

                DroppedGeneratedClip? droppedBefore = segmentPass.Dropped.FirstOrDefault(d => d.ClipId == clipId);
                if (droppedBefore is not null)
                {
                    dropped.Add(droppedBefore);
                    continue;
                }
            }

            // ((16)) At most MaxGeneratedClips clips are APPLIED, in manifest order. Checked here —
            // after the purpose gate, before any download — and counted only on genuine
            // application, so an unusable clip reports its own, more specific reason instead of
            // silently consuming one of the slots.
            // QA-DYN-66: segments the segment pass resolved hold their slots first, so a cutaway listed before them can never push the total over the cap
            // (slots go to segments, then cutaways in manifest order).
            int segmentSlots = segmentPass is not null ? segmentPass.ColdOpens.Count + segmentPass.EndCards.Count : coldOpens.Count + endCards.Count;
            if (bridgesApplied + segmentSlots + cutaways.Count >= maxGeneratedClips)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, "max_generated_clips_exceeded"));
                continue;
            }

            // ((8)) Every placement's precondition: the clip really was generated and really is
            // retrievable. Nothing below ever applies a clip that failed this.
            string? status = clipObject["status"]?.GetValue<string>();
            string? storageKey = clipObject["storageKey"]?.GetValue<string>();
            if (!string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(storageKey))
            {
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, "clip_not_available"));
                continue;
            }

            (string? localClipPath, string? clipVirtualPath, string? usableReason) =
                await DownloadAndNormalizeGeneratedClipAsync(context, workspace, clipId, clipOrdinal, storageKey, ct);
            if (localClipPath is null)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, usableReason!));
                continue;
            }

            // The normalized clip is probed, never assumed: its real duration drives the concat
            // segment length and the cutaway window's upper bound, and whether it carries an audio
            // stream decides between its own audio and synthesized silence.
            MediaProbeResult clipProbe;
            try
            {
                clipProbe = await _mediaProbe.ProbeAsync(workspace, clipVirtualPath!, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Run timeline step {StepOrder}: normalized generated clip {ClipId} could not be probed; dropping this clip.",
                    context.Step.StepOrder, clipId);
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, "clip_unusable"));
                continue;
            }

            if (clipProbe.DurationSec <= 0 || clipProbe.VideoCodec is null)
            {
                dropped.Add(new DroppedGeneratedClip(clipId, purpose, "clip_unusable"));
                continue;
            }

            if (isCutaway)
            {
                // ((9)) The anchor is an OFFERED cut-anchor id, resolved through the same
                // id-to-time index the cut itself uses and then through the output timeline —
                // never a time the model supplied (there is no time field on a planned shot).
                (ResolvedGeneratedClip? cutaway, string? reason) = ResolveGeneratedCutaway(
                    timeline!, offeredIdSet, idTimes, clipObject, clipId, localClipPath, clipProbe, alternationWindows);

                if (cutaway is null)
                {
                    dropped.Add(new DroppedGeneratedClip(clipId, purpose, reason!));
                    continue;
                }

                cutaways.Add(cutaway with { StorageKey = storageKey });
            }
            else
            {
                var segment = new ResolvedGeneratedClip(
                    clipId, purpose, localClipPath, clipProbe.DurationSec, clipProbe.AudioCodec is not null, StorageKey: storageKey);

                if (isColdOpen)
                    coldOpens.Add(segment);
                else
                    endCards.Add(segment);
            }
        }

        double addedSec = coldOpens.Sum(c => c.DurationSec) + endCards.Sum(c => c.DurationSec);

        _logger.LogInformation(
            "Run timeline step {StepOrder}: generated-clip manifest from step {ManifestStepOrder} — {Cutaways} cutaway(s), " +
            "{ColdOpens} cold open(s), {EndCards} end card(s), {Dropped} dropped, +{AddedSec:F3}s.",
            context.Step.StepOrder, entry.StepOrder, cutaways.Count, coldOpens.Count, endCards.Count, dropped.Count, addedSec);

        return new GeneratedClipsPlan(
            coldOpens, endCards, cutaways, dropped, addedSec,
            BuildGeneratedClipsNode(
                config, manifestStepOrder, cutaways.Count, coldOpens.Count, endCards.Count, dropped,
                seamBridgesApplied: bridgesApplied, screenContentRouted: screenContent.Count, takeSelection: takeSelectionNode),
            screenContent);
    }

    /// <summary>
    /// The generated-clip manifest's <c>clips</c> array, or null when it cannot be resolved — the
    /// same resolution <see cref="ResolveGeneratedClipsAsync"/> performs, which reports the reason.
    /// </summary>
    private async Task<JsonArray?> TryLoadGeneratedClipManifestAsync(
        StepExecutionContext context, RunTimelineStepConfig config, IMediaWorkspace workspace, CancellationToken ct)
    {
        if (config.GeneratedClips is null)
            return null;

        StepOutputHistoryEntry? entry = config.GeneratedClips.From switch
        {
            ExtractInputSource.Previous => context.CurrentStepIndex > 0 &&
                                           context.CurrentStepIndex - 1 < context.StepOutputHistory.Count
                ? context.StepOutputHistory[context.CurrentStepIndex - 1]
                : context.StepOutputHistory.LastOrDefault(),
            ExtractInputSource.Step => config.GeneratedClips.StepOrder.HasValue
                ? context.StepOutputHistory.LastOrDefault(h => h.StepOrder == config.GeneratedClips.StepOrder.Value)
                : null,
            _ => null
        };

        if (entry is null || string.IsNullOrWhiteSpace(entry.ArtifactStorageKey))
            return null;

        try
        {
            const string ManifestVirtualPath = "generated-clips-bridges.json";
            await workspace.StageAsync(entry.ArtifactStorageKey, ManifestVirtualPath, ct);
            return JsonNode.Parse(await ReadWorkspaceTextAsync(workspace, ManifestVirtualPath, ct)) is JsonObject manifest
                ? manifest["clips"] as JsonArray
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Run timeline step {StepOrder}: generated-clip manifest unreadable while resolving seam bridges.",
                context.Step.StepOrder);
            return null;
        }
    }

    /// <summary>
    /// Downloads one manifest clip and normalizes it ONCE through the media-owned
    /// <see cref="GeneratedClipNormalizer"/> (constant frame rate + <c>yuv420p</c> + a canonical
    /// audio codec), returning the normalized local path — or <c>null</c> plus the drop reason.
    /// </summary>
    /// <remarks>
    /// A download that fails is <c>clip_not_available</c> (the clip exists in the plan but is not
    /// retrievable); a clip that downloads but will not probe/re-encode is <c>clip_unusable</c> —
    /// the same two-stage distinction <see cref="ResolveGraphicsAsync"/> draws between
    /// <c>asset_download_or_probe_failed</c> and a bad asset. Never throws for a bad clip: one
    /// unusable generated clip must never fail the compile.
    /// </remarks>
    private async Task<(string? LocalPath, string? VirtualPath, string? Reason)> DownloadAndNormalizeGeneratedClipAsync(
        StepExecutionContext context,
        IMediaWorkspace workspace,
        string clipId,
        int clipOrdinal,
        string storageKey,
        CancellationToken ct)
    {
        // The extension is used to build a local scratch file name, so — exactly like
        // AllowedRenderedAssetExtensions — it is allowlisted rather than trusted verbatim.
        string rawExtension = Path.GetExtension(storageKey);
        string extension = AllowedGeneratedClipExtensions.Contains(rawExtension) ? rawExtension : ".mp4";
        string downloadedVirtualPath = $"gclip-{clipOrdinal}{extension}";
        string normalizedVirtualPath = $"gclip-{clipOrdinal}-norm.mp4";
        string downloadedPath;
        string normalizedPath;

        try
        {
            await workspace.StageAsync(storageKey, downloadedVirtualPath, ct);
            downloadedPath = await workspace.MaterializeAsync(downloadedVirtualPath, ct);
            normalizedPath = await workspace.MaterializeAsync(normalizedVirtualPath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Run timeline step {StepOrder}: generated clip {ClipId} could not be downloaded; dropping this clip.",
                context.Step.StepOrder, clipId);
            return (null, null, "clip_not_available");
        }

        try
        {
            // The compatibility overload is gone from THIS call site: the normalizer runs entirely
            // through the workspace, so the clip it validates and re-encodes is addressed by the
            // session-relative names it was staged and materialized under.
            await _clipNormalizer.NormalizeAsync(workspace, downloadedVirtualPath, normalizedVirtualPath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Run timeline step {StepOrder}: generated clip {ClipId} could not be normalized; dropping this clip.",
                context.Step.StepOrder, clipId);
            return (null, null, "clip_unusable");
        }

        return (normalizedPath, normalizedVirtualPath, null);
    }

    /// <summary>
    /// Resolves one <c>Cutaway</c> manifest clip's OUTPUT-timeline window: its anchor id must have
    /// been OFFERED, must still exist in the output (its start, and the window it implies, must not
    /// have been cut away), and the resulting window must be non-empty.
    /// </summary>
    /// <remarks>
    /// Window = <c>[anchorStart, min(anchorStart + clipDurationSeconds, anchorEnd))</c>, in OUTPUT
    /// time — so the replacement lands on what the viewer actually sees at that moment, not on the
    /// source-time moment the anchor refers to. Every number here is computed from the artifact's
    /// own id-space and the resolved cut list; the plan contributed only an opaque id.
    /// </remarks>
    private static (ResolvedGeneratedClip? Clip, string? Reason) ResolveGeneratedCutaway(
        OutputTimeline timeline,
        HashSet<string> offeredIdSet,
        Dictionary<string, (double Start, double End, int SourceIndex)> idTimes,
        JsonObject clipObject,
        string clipId,
        string localClipPath,
        MediaProbeResult clipProbe,
        IReadOnlyList<AlternationWindow>? alternationWindows = null)
    {
        string? anchorId = clipObject["anchor"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(anchorId) ||
            !offeredIdSet.Contains(anchorId) ||
            !idTimes.TryGetValue(anchorId, out (double Start, double End, int SourceIndex) anchor))
        {
            return (null, "anchor_not_in_output");
        }

        // MapWindowToOutput intersects the anchor's own source window with the kept spans of ITS
        // OWN source clip and maps the first surviving overlap onto the output timeline — null when
        // the anchor's start (or its whole extent) was cut away.
        (double Start, double End)? keptWindow;
        if (alternationWindows is not { Count: > 0 })
        {
            keptWindow = timeline.MapWindowToOutput(anchor.Start, anchor.End, anchor.SourceIndex);
        }
        else
        {
            // QA-DYN-33: a piece of the anchor that lies inside the cells of a BeatAlternate shows the alternation (its A cells are the
            // anchor's footage, played between the B cells), not the anchor's own continuous footage. A cutaway there would take the
            // first cell over; it is placed on the first piece the alternation does not rewrite instead (before its first cell, or the
            // winner's hold when that is the anchor), and skipped with a reason when there is none.
            keptWindow = null;
            bool hostsAlternation = false;
            foreach ((double pieceStart, double pieceEnd) in timeline.MapWindowToOutputAll(anchor.Start, anchor.End, anchor.SourceIndex))
            {
                double mid = (pieceStart + pieceEnd) / 2.0;
                if (pieceEnd <= pieceStart || alternationWindows.Any(w => mid >= w.Start && mid < w.End))
                {
                    hostsAlternation |= pieceEnd > pieceStart;
                    continue;
                }

                keptWindow = (pieceStart, pieceEnd);
                break;
            }

            if (keptWindow is null && hostsAlternation)
                return (null, "anchor_hosts_alternation");
        }

        if (keptWindow is null || keptWindow.Value.End <= keptWindow.Value.Start)
        {
            return (null, "anchor_not_in_output");
        }

        // The manifest's own requested duration is what bounds the cutaway, exactly as the plan
        // asked; the probed length of what was actually generated is the fallback when the manifest
        // does not carry one (a failed/skipped take leaves it null).
        double? requestedSec = clipObject["durationSeconds"] is JsonValue durationNode &&
                               durationNode.TryGetValue(out int requestedDuration)
            ? requestedDuration
            : null;
        double clipDurationSec = requestedSec is > 0 ? requestedSec.Value : clipProbe.DurationSec;

        double outputStart = keptWindow.Value.Start;
        double outputEnd = Math.Min(outputStart + clipDurationSec, keptWindow.Value.End);
        if (clipDurationSec <= 0 || outputEnd <= outputStart)
        {
            return (null, "empty_window");
        }

        // QA-DYN-51: a window of a frame or two (the piece in front of a mid-shot alternation, a sliver between two cuts) shows the clip
        // as a visible flash. Three frames at 30 fps is the shortest that reads as a shot; shorter windows are skipped and reported.
        if (outputEnd - outputStart < MinCutawaySec)
        {
            return (null, "cutaway_too_short");
        }

        return (new ResolvedGeneratedClip(
            clipId, PurposeCutaway, localClipPath, clipProbe.DurationSec, clipProbe.AudioCodec is not null,
            AnchorId: anchorId, OutputStartSec: outputStart, OutputEndSec: outputEnd), null);
    }
}
