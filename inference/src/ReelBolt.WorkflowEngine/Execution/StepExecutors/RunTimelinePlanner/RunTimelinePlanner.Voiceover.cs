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
    // ---- Voiceover line resolution (see docs/video-editing.md "Voiceover" — TODO add doc link once written):
    // purely soft-failure, exactly like music/graphics/SFX/inserts — a missing/bad voiceover step,
    // an unresolvable line, or an unavailable amix build all degrade to "no voiceover applied",
    // never to a failed compile. Lines are read from the Voiceover step's own output JSON
    // (not a model decision like SFX/graphics), and windows are fed into
    // MusicMixPlanner.PlanLiftWindows's additionalNoLiftWindows to prevent music lifts into
    // voiceover windows. ----

    /// <summary>The audio project files the Voiceover step published for this run's delivered lines, by their storage key; empty when the lookup is unavailable.</summary>
    private async Task<Dictionary<string, Guid>> PublishedNarrationFilesAsync(Guid projectId, Guid executionId, CancellationToken ct)
    {
        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            WorkflowEngineDbContext? db = scope.ServiceProvider.GetService<WorkflowEngineDbContext>();
            if (db is null) return [];
            string prefix = ProjectFilePath.BuildStorageKey(
                projectId, VoiceLineStorage.NarrationCategory, directoryPath: null, storageFileName: "voiceover/" + executionId.ToString("D") + "/");
            return await db.ProjectFiles.AsNoTracking()
                .Where(f => f.ProjectId == projectId && f.StorageKey.StartsWith(prefix))
                .Select(f => new { f.Id, f.StorageKey })
                .ToDictionaryAsync(f => f.StorageKey, f => f.Id, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Run timeline step: the published narration files of execution {ExecutionId} could not be read", executionId);
            return [];
        }
    }

    private async Task<(List<ResolvedVoiceoverLine> Lines, JsonObject VoiceoverNode, List<(double Start, double End)> Windows, List<CaptionSourceLine> CaptionSources)> ResolveVoiceoverAsync(
        StepExecutionContext context,
        RunTimelineStepConfig config,
        VideoAnalysisArtifact artifact,
        OutputTimeline timeline,
        IReadOnlyList<ResolvedSpan> keptSpans,
        IMediaWorkspace workspace,
        CancellationToken ct,
        IReadOnlyDictionary<int, bool>? sourceAudioInOutput = null)
    {
        var voiceover = new JsonObject { ["enabled"] = true, ["applied"] = false, ["unavailable"] = false };
        List<JsonObject> dropped = new();
        var lineNodes = new JsonArray();
        List<ResolvedVoiceoverLine> resolved = [];
        List<(double Start, double End)> windows = [];
        bool hasOverlap = false;

        // What the caption stage and the intelligibility facts need, captured ADDITIVELY while the
        // Voiceover step's view.lines[] is parsed: the sanitized text the producer actually spoke
        // (`text`, absent on step outputs persisted before phase 3) and the per-word timings its
        // alignment pass produced (`words`, absent when no Transcription provider ran). Both are
        // read with TryGetProperty only — an old producer's line simply contributes no caption and
        // no WER, never a failed compile.
        Dictionary<string, (string? Text, List<CaptionSourceWord>? Words)> lineTextAndWords = new(StringComparer.Ordinal);
        List<CaptionSourceLine> captionSources = [];
        // Per resolved line: the line WAV's own mean RMS (dBFS) and the dialogue level of the shot
        // it starts over, for voiceover.headroom. Null when either could not be measured.
        List<(string LineId, double? LineRmsDbfs, double? ShotRmsDbfs)> headroomInputs = [];
        int linesOverNoDialogue = 0;

        // How many lines the Voiceover step DECLARED — every entry in view.lines that carries a
        // line id, whatever its status or duration. This is deliberately NOT the count of lines
        // that survived parsing: a line whose status is "failed" or "skipped" has durationSec 0
        // and is filtered out before this point, yet it was still declared, and a node reporting
        // "nothing to apply" has to distinguish "the producer was asked for nothing" from "the
        // producer was asked and delivered nothing usable".
        int declaredLineCount = 0;

        // Lines whose anchor the edit cut away but that were re-anchored onto a kept span that can
        // fit them. Reported additively on the node (only when > 0) so the warning the run card
        // reads and the review cap cannot disagree about how much narration the render carries.
        int reanchoredLineCount = 0;

        // The RAW (unrounded) output second each resolved line starts at, keyed by line id. A side
        // lookup rather than a new key on the line node, because the node's emitted shape is a
        // contract: `outputStartSec` stays the 3-decimal rounded value every consumer already
        // reads. The fit lookup needs the raw one — see the containment call in Finish() — and the
        // fallback there (the node's own rounded value) covers any line node that somehow has no
        // entry here, so this can only ever make the lookup stricter, never miss a line.
        Dictionary<string, double> rawOutputStartSecByLineId = new(StringComparer.Ordinal);

        Dictionary<string, Guid>? publishedNarration = null;
        async Task<Guid> PublishedNarrationFileAsync(string lineId, string sourceStorageKey)
        {
            publishedNarration ??= await PublishedNarrationFilesAsync(context.Execution.ProjectId, context.Execution.Id, ct);
            string key = ProjectFilePath.BuildStorageKey(
                context.Execution.ProjectId, VoiceLineStorage.NarrationCategory, directoryPath: null,
                storageFileName: VoiceLineStorage.NarrationRelativePath(context.Execution.Id, lineId, sourceStorageKey));
            return publishedNarration.GetValueOrDefault(key);
        }
        Dictionary<string, double> rawAnchorStartSecByLineId = new(StringComparer.Ordinal);

        // Lines placed through their anchor id. Their picture-window fit is measured against
        // whatever shot is on screen at their start, from ANY source clip — an unanchored line keeps
        // the primary-source lookup it always had.
        HashSet<string> anchoredLineIds = new(StringComparer.Ordinal);

        // Line ids dropped specifically because their artifact object is not in the bucket. Kept
        // separate from `dropped` (which also carries cut-away and probe failures) because this
        // one list is the operator's "the narration is missing from storage" signal.
        List<string> missingArtifactLineIds = [];

        // Set only by the amix-normalize probe: that path's reason string describes the
        // environment, the artifacts are all present, so it must not be overwritten below.
        bool amixUnavailable = false;

        // OPTIONAL passthrough, captured while the Voiceover step's own view.lines[] is parsed:
        // a line-level fit object contributed UPSTREAM by the NarrationFitSolver (Backend's
        // word-count facts). Absent on every compile that has no solver, which is all of them
        // today — so this is tolerant by construction and never a requirement. Read with
        // TryGetProperty only, and copied into the compile's line node verbatim under solverFit —
        // NOT under "fit", which at THIS node's top level is the node-level summary; a malformed
        // one is dropped rather than failing the step.
        Dictionary<string, JsonNode> solverLineFits = new(StringComparer.Ordinal);

        (List<ResolvedVoiceoverLine>, JsonObject, List<(double, double)>, List<CaptionSourceLine>) Finish()
        {
            voiceover["appliedLineCount"] = resolved.Count;
            // DECLARED, not resolved. This line used to mirror appliedLineCount exactly, which made
            // the pair a duplicate and left the node unable to state the one fact the narration cap
            // exists to read: `lineCount > 0 && appliedLineCount == 0` — "the producer was asked for
            // lines and the render carries none of them". With the duplicate in place that predicate
            // was unsatisfiable on the very path it was written for (all_lines_unavailable reports
            // 0/0), so a cap keyed off it would have been dead code. `declaredLineCount` is counted
            // before the usability filter at its own increment site below, which is exactly the
            // declared-vs-resolved distinction this key now reports.
            voiceover["lineCount"] = declaredLineCount;
            voiceover["applied"] = resolved.Count > 0;
            voiceover["lines"] = lineNodes;
            voiceover["dropped"] = ToJsonArray(dropped);
            // Additive and only when the edit actually forced a move: how many applied lines were
            // re-anchored onto a kept span because their anchor was cut away.
            if (reanchoredLineCount > 0)
                voiceover["reanchoredLineCount"] = reanchoredLineCount;

            if (missingArtifactLineIds.Count > 0)
            {
                var missingNodes = new JsonArray();
                foreach (string missingLineId in missingArtifactLineIds)
                    missingNodes.Add(missingLineId);
                voiceover["missingArtifactLineIds"] = missingNodes;
            }

            if (hasOverlap)
                voiceover["overlap"] = true;

            // Condition 5: lines were declared and NOT ONE resolved. Every other reason on this
            // node explains a lookup that went wrong; this one states the OUTCOME an operator
            // needs, because the render about to be produced is green and narration-less. It is
            // a report, not a new failure — the compile still returns a valid result.
            //
            // This is the arm that now reports lineCount > 0 with appliedLineCount == 0 (it did not
            // before the lineCount assignment above was corrected). The render this arm describes
            // carries NO NARRATION — the declared lines all lost their artifacts — which is exactly
            // the shape the narration cap reads, and the reason `lineCount` had to become the
            // declared count rather than a copy of `appliedLineCount`.
            if (declaredLineCount > 0 && resolved.Count == 0 && !amixUnavailable)
                voiceover["reason"] = "all_lines_unavailable";

            // ---- Picture-window fit facts: ADDITIVE, and soft-failure only ----
            // Every resolved line gets measured against the output placement its start landed in
            // (the shot it starts in, carried over following shots with no line of their own — NOT
            // the gap to the next line, which would call a line that runs into the next line's shot
            // a fit). The keys are appended AFTER every pre-existing
            // one, so no existing key is renamed, removed or reordered, and the node-level
            // "fit" roll-up is what VideoReviewAgent reads to drive a ReviewLoop re-write instead
            // of a green pass. Nothing in this block can fail the step: the lookup is a pure list
            // walk, the arithmetic is total, and a window that cannot be found is REPORTED rather
            // than thrown.
            List<NarrationLineFit> measuredLineFits = [];
            List<string> unknownWindowLineIds = [];
            foreach (JsonNode? node in lineNodes)
            {
                if (node is not JsonObject lineNode)
                    continue;

                string fitLineId = lineNode["lineId"]?.GetValue<string>() ?? string.Empty;
                double fitOutputStartSec = lineNode["outputStartSec"]?.GetValue<double>() ?? 0;
                double fitPlayDurationSec = lineNode["playDurationSec"]?.GetValue<double>() ?? 0;

                // Containment is decided on the RAW start, because the bounds it is compared
                // against are raw and half-open on the exclusive end. A line starting at 9.9999 in
                // a shot ending at 10.0 reports outputStartSec 10.0 — that rounding is the node's
                // contract — and 10.0 is in no placement at all, so looking the shot up with the
                // rounded value silently dropped a genuinely overflowing line out of
                // measuredLineCount/overflowLineCount and reported a capped-looking
                // `applicable:true, overflowLineCount:0`. Measure() below still receives the
                // ROUNDED value, so every number the node reports is unchanged.
                double fitLookupOutputStartSec =
                    rawOutputStartSecByLineId.TryGetValue(fitLineId, out double rawOutputStartSec)
                        ? rawOutputStartSec
                        : fitOutputStartSec;

                bool foundPlacement = anchoredLineIds.Contains(fitLineId)
                    ? timeline.TryGetContainingPlacement(fitLookupOutputStartSec, out TimelinePlacement containingPlacement)
                    : timeline.TryGetContainingPlacement(fitLookupOutputStartSec, VoiceoverSourceIndex, out containingPlacement);
                if (foundPlacement)
                {
                    // A line may carry over cuts into following shots that start no line of
                    // their own (docs/voiceover.md "Lines that carry over a cut").
                    // The carry stops at the shot ANOTHER line was written for (its anchor), not at
                    // the second its audio happens to start: narration plays back to back, so the
                    // next line always starts where this one ends, and keying the carry on that
                    // made every line longer than one 1.5 s photo beat an "overflow".
                    List<double> otherStarts = lineNodes.OfType<JsonObject>()
                        .Select(o => o["lineId"]?.GetValue<string>() ?? string.Empty)
                        .Where(id => !string.Equals(id, fitLineId, StringComparison.Ordinal))
                        .Select(id => rawAnchorStartSecByLineId.TryGetValue(id, out double raw) ? raw : double.NaN)
                        .Where(double.IsFinite)
                        .ToList();
                    (double carriedEndSec, int carriedShots) = NarrationFitFacts.CarryWindowEnd(
                        timeline.Placements, containingPlacement, fitLookupOutputStartSec, otherStarts);
                    NarrationLineFit lineFit = NarrationFitFacts.Measure(
                        containingPlacement, fitOutputStartSec, fitPlayDurationSec, carriedEndSec, carriedShots);
                    lineNode["windowStartSec"] = lineFit.WindowStartSec;
                    lineNode["windowEndSec"] = lineFit.WindowEndSec;
                    lineNode["windowSec"] = lineFit.WindowSec;
                    lineNode["overflowSec"] = lineFit.OverflowSec;
                    lineNode["fits"] = lineFit.Fits;
                    if (lineFit.CarriedShotCount > 0)
                        lineNode["carriedShots"] = lineFit.CarriedShotCount;
                    measuredLineFits.Add(lineFit);
                }
                else
                {
                    unknownWindowLineIds.Add(fitLineId);
                }

                if (solverLineFits.TryGetValue(fitLineId, out JsonNode? solverFit))
                {
                    lineNode["solverFit"] = solverFit;
                    lineNode["fitSource"] = "solver";
                }
                else
                {
                    // Never require an upstream fit: without one, the line is measured here, and
                    // the source says so. The measurement above is unaffected either way —
                    // overflowSec/fits stay compile-measured on both arms.
                    lineNode["fitSource"] = "compile_measured";
                }
            }

            voiceover["fit"] = BuildVoiceoverFitNode(measuredLineFits, unknownWindowLineIds, resolved.Count);

            // ---- Intelligibility facts (see docs/voiceover.md "Review facts"): ADDITIVE, never a
            // throw, and `applicable:false` (never absent) whenever they cannot be computed. ----
            voiceover["headroom"] = headroomInputs.Count == 0 && linesOverNoDialogue > 0
                ? new JsonObject { ["applicable"] = false, ["reason"] = "no_dialogue_audio_in_output" }
                : NarrationIntelligibilityFacts.BuildHeadroomNode(headroomInputs);
            voiceover["wer"] = NarrationIntelligibilityFacts.BuildWerNode(
                resolved.Select(r => r.LineId)
                    .Select(id => (id, lineTextAndWords.TryGetValue(id, out var tw) ? tw.Text : null,
                        lineTextAndWords.TryGetValue(id, out var tw2) ? tw2.Words : null))
                    .ToList());

            return (resolved, voiceover, windows, captionSources);
        }

        // ---- 1. Resolve the Voiceover step ----
        if (!config.EnableVoiceover || !config.VoiceoverStepOrder.HasValue)
        {
            voiceover["reason"] = "voiceover_not_enabled";
            return Finish();
        }

        StepOutputHistoryEntry? voiceoverEntry = context.StepOutputHistory?.FirstOrDefault(h => h.StepOrder == config.VoiceoverStepOrder.Value);
        if (voiceoverEntry is null)
        {
            _logger.LogInformation(
                "Run timeline step {StepOrder}: Voiceover step {VoiceoverStepOrder} not found in history.",
                context.Step.StepOrder, config.VoiceoverStepOrder.Value);
            voiceover["reason"] = "voiceover_step_not_found";
            return Finish();
        }

        // ---- 2. Parse the voiceover step's output JSON ----
        JsonElement voiceoverOutput;
        try
        {
            if (string.IsNullOrEmpty(voiceoverEntry.Output))
            {
                voiceover["reason"] = "voiceover_output_empty";
                return Finish();
            }

            voiceoverOutput = JsonSerializer.Deserialize<JsonElement>(voiceoverEntry.Output, DecisionJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogInformation(
                ex, "Run timeline step {StepOrder}: Voiceover step output is not valid JSON.", context.Step.StepOrder);
            voiceover["reason"] = "voiceover_output_invalid_json";
            return Finish();
        }

        // Extract lines from the voiceover output's view section
        if (!voiceoverOutput.TryGetProperty("view", out JsonElement viewElem) ||
            !viewElem.TryGetProperty("lines", out JsonElement linesElem))
        {
            voiceover["reason"] = "voiceover_lines_not_found";
            return Finish();
        }

        List<(string Id, double StartSec, double DurationSec, string? StorageKey, string? AnchorId)> voiceoverLinesList = [];
        Dictionary<string, string> voiceByLine = new(StringComparer.Ordinal);
        Dictionary<string, string> projectByLine = new(StringComparer.Ordinal);
        // The voice the step itself says it used (its own record), for a line that does not name one.
        string? stepVoice = StepRecordedVoice(voiceoverOutput);
        Guid? stepProjectVoice = StepRecordedProjectVoice(voiceoverOutput);
        try
        {
            if (linesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement lineElem in linesElem.EnumerateArray())
                {
                    if (!lineElem.TryGetProperty("id", out JsonElement idElem) ||
                        !lineElem.TryGetProperty("startSec", out JsonElement startElem) ||
                        !lineElem.TryGetProperty("durationSec", out JsonElement durElem))
                        continue;

                    string? lineId = idElem.GetString();
                    double startSec = startElem.GetDouble();
                    double durationSec = durElem.GetDouble();

                    if (string.IsNullOrEmpty(lineId))
                        continue;

                    // A named line was declared by the producer, whether or not it is usable (a
                    // "skipped"/"failed" line legitimately carries durationSec 0). Counted here,
                    // before the usability filter, so Finish() can report the declared-vs-resolved
                    // distinction instead of reporting "no lines" for a step that declared three.
                    declaredLineCount++;

                    if (durationSec <= 0)
                        continue;

                    // an "ok" line names its own artifact through "storageKey", and that key
                    // is content-addressed — it contains NO execution id, so the object a cached
                    // step output points at still exists under a LATER execution. The property is
                    // OMITTED entirely (JsonIgnore WhenWritingNull) on "skipped"/"failed" lines,
                    // which is why this is TryGetProperty and not GetProperty: GetProperty throws
                    // on exactly the lines the producer deliberately left without a key.
                    string? lineStorageKey = null;
                    if (lineElem.TryGetProperty("storageKey", out JsonElement storageKeyElem) &&
                        storageKeyElem.ValueKind == JsonValueKind.String)
                    {
                        string? candidateKey = storageKeyElem.GetString();
                        if (!string.IsNullOrWhiteSpace(candidateKey))
                            lineStorageKey = candidateKey;
                    }

                    // The cut-anchor id a NarrationPlan line was written for (absent on Inline /
                    // ScriptScenes lines). When it names a known id, the line is placed at that
                    // anchor's own moment on its OWN source clip — see PlanVoiceoverLinePlacements.
                    string? lineAnchorId = lineElem.TryGetProperty("anchorId", out JsonElement anchorElem) &&
                                           anchorElem.ValueKind == JsonValueKind.String
                        ? anchorElem.GetString()
                        : null;

                    voiceoverLinesList.Add((lineId, startSec, durationSec, lineStorageKey, lineAnchorId));
                    if (lineElem.TryGetProperty("voiceProject", out JsonElement lineProjectElem) && lineProjectElem.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(lineProjectElem.GetString()))
                        projectByLine[lineId] = lineProjectElem.GetString()!;
                    if (lineElem.TryGetProperty("voiceId", out JsonElement lineVoiceElem) && lineVoiceElem.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(lineVoiceElem.GetString()))
                        voiceByLine[lineId] = lineVoiceElem.GetString()!;

                    // Sanitized spoken text + word timings, both optional (see lineTextAndWords).
                    string? spokenText = lineElem.TryGetProperty("text", out JsonElement textElem) && textElem.ValueKind == JsonValueKind.String
                        ? textElem.GetString()
                        : null;
                    List<CaptionSourceWord>? alignedWords = null;
                    if (lineElem.TryGetProperty("words", out JsonElement wordsElem) && wordsElem.ValueKind == JsonValueKind.Array)
                    {
                        alignedWords = [];
                        foreach (JsonElement wordElem in wordsElem.EnumerateArray())
                        {
                            if (wordElem.ValueKind != JsonValueKind.Object ||
                                !wordElem.TryGetProperty("text", out JsonElement wText) || wText.ValueKind != JsonValueKind.String ||
                                !wordElem.TryGetProperty("startSec", out JsonElement wStart) || wStart.ValueKind != JsonValueKind.Number ||
                                !wordElem.TryGetProperty("endSec", out JsonElement wEnd) || wEnd.ValueKind != JsonValueKind.Number)
                                continue;
                            alignedWords.Add(new CaptionSourceWord(wText.GetString() ?? string.Empty, wStart.GetDouble(), wEnd.GetDouble()));
                        }
                        if (alignedWords.Count == 0)
                            alignedWords = null;
                    }
                    lineTextAndWords[lineId] = (spokenText, alignedWords);

                    // Optional upstream fit passthrough (see solverLineFits). The SOURCE property
                    // stays "fit" — that is the Voiceover step's view.lines[] contract, which this
                    // rename does not touch. Read with TryGetProperty only and only when it really
                    // is an object, so an old producer's line — or a future solver that emits a
                    // scalar here — is simply tolerated instead of failing the compile. The copy
                    // is verbatim: the compile neither interprets nor validates the solver's
                    // facts, and the only thing it changes is the key it serializes them under
                    // (solverFit — deliberately not "fit", which at this node's top level is the
                    // node-level summary).
                    if (lineElem.TryGetProperty("fit", out JsonElement solverFitElem) &&
                        solverFitElem.ValueKind == JsonValueKind.Object)
                    {
                        try
                        {
                            solverLineFits[lineId] = JsonNode.Parse(solverFitElem.GetRawText())!;
                        }
                        catch (JsonException)
                        {
                            // A malformed upstream fit is ignored; the compile-measured facts are
                            // unaffected by its absence.
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Run timeline step {StepOrder}: Failed to extract voiceover lines from output.", context.Step.StepOrder);
            voiceover["reason"] = "voiceover_lines_extraction_failed";
            return Finish();
        }

        if (voiceoverLinesList.Count == 0)
        {
            // Every DECLARED line in this plan carried durationSec <= 0 (a "skipped"/"failed" line
            // persists exactly that way), so nothing usable survived the usability filter. When the
            // plan declared lines, this arm — like the all_lines_unavailable one — reports
            // lineCount > 0 with appliedLineCount == 0: the render about to be produced carries NO
            // NARRATION, which is what the review cap is for. A plan that declared nothing at all
            // keeps lineCount 0 and no cap fires.
            voiceover["reason"] = "no_valid_voiceover_lines";
            return Finish();
        }

        // ---- 3. amix normalize-option probe (same requirement as music/SFX) ----
        if (!await IsAmixNormalizeAvailableAsync(ct))
        {
            // Reached only with at least one usable declared line (the arm above returns first), so
            // this too reports lineCount > 0 with appliedLineCount == 0 — and `unavailable = true`
            // is the node's own statement that the container could not mix. The render about to be
            // produced carries NO NARRATION, which is what the review cap is for.
            amixUnavailable = true;
            voiceover["unavailable"] = true;
            voiceover["reason"] = "The ffmpeg build in this container's amix filter does not expose a normalize option.";
            return Finish();
        }

        // ---- 4. Place every line on the output timeline (pure), then download + probe each ----
        IReadOnlyList<VoiceoverLinePlacement> placements = PlanVoiceoverLinePlacements(
            voiceoverLinesList.Select(l => (l.Id, l.StartSec, l.DurationSec, l.AnchorId)).ToList(),
            BuildIdTimeIndex(artifact),
            timeline,
            keptSpans);

        // A line whose anchor the edit cut away and that no kept span can fit is not silently
        // dropped: fail the compile before downloading anything, naming every such line. The lines
        // that DID place are unaffected — the node-level mostly-dropped warning and the review cap
        // stay exactly as they are for the loss shapes this check does not cover (missing artifacts).
        List<string> anchorLostLineIds = [];
        List<string> anchorLostDetails = [];
        for (int lineIndex = 0; lineIndex < voiceoverLinesList.Count; lineIndex++)
        {
            if (placements[lineIndex].DropReason != NarrationAnchorLostReason)
                continue;

            var (lostLineId, lostStartSec, lostDurationSec, _, lostAnchorId) = voiceoverLinesList[lineIndex];
            anchorLostLineIds.Add(lostLineId);
            anchorLostDetails.Add(lostAnchorId is not null
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{lostLineId} (anchor {lostAnchorId} was cut away; {lostDurationSec:0.###} s of speech, no kept clip is that long)")
                : string.Create(CultureInfo.InvariantCulture,
                    $"{lostLineId} (its start at {lostStartSec:0.###} s was cut away; {lostDurationSec:0.###} s of speech, no kept clip is that long)"));
        }

        if (anchorLostLineIds.Count > 0)
        {
            throw new NarrationAnchorLostException(
                "The edit cut away the part of the film the narration was written for, and these lines cannot be spoken anywhere: "
                + string.Join("; ", anchorLostDetails) + ".");
        }

        for (int lineIndex = 0; lineIndex < voiceoverLinesList.Count; lineIndex++)
        {
            var (lineId, _, sourceDurationSec, lineStorageKey, lineAnchorId) = voiceoverLinesList[lineIndex];
            VoiceoverLinePlacement linePlacement = placements[lineIndex];
            int sourceIndex = linePlacement.SourceIndex;
            double sourcStartSec = linePlacement.SourceStartSec;

            // Declared outside the try so the not-found catch can name the key it failed on.
            string storageKey = string.Empty;

            try
            {
                // T-065 made each line's artifact content-addressed and put its FULL key in the
                // line's own "storageKey" — so THAT is the key to read. Using it is the whole point
                // of the key carries no execution id, so when this compile's Voiceover step
                // came from a step-cache hit produced by an EARLIER execution, the key still names
                // an object that exists. Rebuilding an execution-scoped key here (what this code
                // did before) derives a key that no run has ever uploaded, drops EVERY line as
                // line_file_not_found, and still reports the compile Completed.
                if (lineStorageKey is not null)
                {
                    storageKey = lineStorageKey;
                }
                else
                {
                    // Legacy fallback: step outputs persisted BEFORE T-065 carry no "storageKey",
                    // so the only object they can possibly mean is the execution-scoped one the
                    // old producer wrote. Kept so an execution replayed from old history still
                    // resolves its own lines.
                    storageKey = ProjectFilePath.BuildStorageKey(
                        context.Execution.ProjectId,
                        "agentFiles",
                        directoryPath: null,
                        storageFileName: $"voiceover/{context.Execution.Id}/{lineId}.wav");
                }

                string ext = UserMediaInputFormats.SafeExtension(storageKey, ".wav");
                string lineVirtualPath = $"voiceover-{lineId}{ext}";

                // StageAsync enforces the projects/{projectId}/ scope, so a key from the step output
                // can never be coerced into reading another project's object.
                await workspace.StageAsync(storageKey, lineVirtualPath, ct);
                string localPath = await workspace.MaterializeAsync(lineVirtualPath, ct);
                MediaProbeResult probe = await _mediaProbe.ProbeAsync(workspace, lineVirtualPath, ct);

                if (probe.DurationSec <= 0 || probe.AudioCodec is null)
                    throw new InvalidOperationException("Voiceover line has no audio stream or zero duration.");

                // The line's output start, decided up front by PlanVoiceoverLinePlacements: an
                // anchored line lands on its anchor's own source clip, an unanchored one maps its
                // declared start through the primary source exactly as before.
                double? mappedStartSec = linePlacement.OutputStartSec;
                if (mappedStartSec is null)
                {
                    _logger.LogInformation(
                        "Run timeline step {StepOrder}: Voiceover line {LineId} was not placed ({Reason}).",
                        context.Step.StepOrder, lineId, linePlacement.DropReason);
                    var droppedNode = new JsonObject { ["reason"] = linePlacement.DropReason ?? "line_cut_away", ["lineId"] = lineId };
                    if (lineAnchorId is not null)
                        droppedNode["anchorId"] = lineAnchorId;
                    dropped.Add(droppedNode);
                    continue;
                }

                resolved.Add(new ResolvedVoiceoverLine(
                    LineId: lineId,
                    ProjectFileId: await PublishedNarrationFileAsync(lineId, storageKey),
                    FileName: storageKey,
                    LocalPath: localPath,
                    OutputStartSec: mappedStartSec.Value,
                    PlayDurationSec: sourceDurationSec,
                    GainLinear: 1.0,
                    RemoteVoiceId: voiceByLine.GetValueOrDefault(lineId) ?? stepVoice,
                    ProjectVoiceId: voiceByLine.ContainsKey(lineId) && voiceByLine[lineId] != stepVoice ? null : stepProjectVoice,
                    VoiceProject: projectByLine.GetValueOrDefault(lineId)));

                // Track the output window for this line (for music lift planning)
                double lineEndSec = mappedStartSec.Value + sourceDurationSec;
                windows.Add((mappedStartSec.Value, lineEndSec));

                // Caption source + intelligibility inputs for this applied line. The text is the
                // producer's sanitized spoken text; the shot level is the analyze step's own measured
                // RMS for the shot the line starts over (null when the line starts over no measured
                // shot, or the analyze step did not measure audio).
                (string? Text, List<CaptionSourceWord>? Words) textAndWords =
                    lineTextAndWords.TryGetValue(lineId, out var captured) ? captured : (null, null);
                captionSources.Add(new CaptionSourceLine(
                    lineId, textAndWords.Text ?? string.Empty, mappedStartSec.Value, sourceDurationSec, textAndWords.Words));
                double? lineRmsDbfs = NarrationIntelligibilityFacts.TryMeasureMeanRmsDbfs(localPath);
                VideoAnalysisShot? shotUnderLine = artifact.Shots.FirstOrDefault(
                    sh => sh.SourceIndex == sourceIndex && sh.StartSec <= sourcStartSec && sourcStartSec < sh.EndSec);
                // Headroom is a balance against the dialogue the line plays over. A muted clip (or
                // one with no audio stream) and ReplaceDialogue put none under the line, and a
                // measurement of the muted take scored muted reels at 5 for "buried" narration.
                bool dialogueUnderLine = config.VoiceoverMode != VoiceoverMode.ReplaceDialogue &&
                    (sourceAudioInOutput is null || !sourceAudioInOutput.TryGetValue(sourceIndex, out bool audible) || audible);
                if (dialogueUnderLine)
                    headroomInputs.Add((lineId, lineRmsDbfs, shotUnderLine?.Audio?.RmsDbfs));
                else
                    linesOverNoDialogue++;

                // The line node carries the ROUNDED start; the raw one is remembered beside it so
                // Finish()'s containment lookup can use it (see rawOutputStartSecByLineId). The two
                // are recorded in the same block, so a node and its raw start always correspond.
                rawOutputStartSecByLineId[lineId] = mappedStartSec.Value;
                // Where the picture this line was WRITTEN FOR starts: an anchored line pushed back
                // behind the previous one still belongs to its anchor's shot.
                rawAnchorStartSecByLineId[lineId] = mappedStartSec.Value - (linePlacement.Anchored ? linePlacement.ShiftSec : 0);

                var lineNode = new JsonObject
                {
                    ["lineId"] = lineId,
                    ["outputStartSec"] = Math.Round(mappedStartSec.Value, 3),
                    ["playDurationSec"] = Math.Round(sourceDurationSec, 3)
                };
                // Anchored lines only (Inline / ScriptScenes nodes keep their exact shape): which
                // anchor and which clip placed the line, and how far it was pushed back so it would
                // not talk over the line before it.
                if (linePlacement.Anchored)
                {
                    anchoredLineIds.Add(lineId);
                    lineNode["anchorId"] = lineAnchorId;
                    lineNode["sourceIndex"] = sourceIndex;
                    if (linePlacement.ShiftSec > 0)
                        lineNode["shiftedSec"] = Math.Round(linePlacement.ShiftSec, 3);
                }

                // A line whose anchor was cut away but that found a kept span to speak over: the
                // line node says so (the fit lookup must resolve it against ANY source, like an
                // anchored line) and the node-level count lets the run card and the review cap
                // read the same number.
                if (linePlacement.Reanchored)
                {
                    reanchoredLineCount++;
                    anchoredLineIds.Add(lineId);
                    lineNode["reanchored"] = true;
                    if (linePlacement.CutAwayReason is { } cutAwayReason)
                        lineNode["reanchoredFrom"] = cutAwayReason;
                    if (!linePlacement.Anchored)
                        lineNode["sourceIndex"] = sourceIndex;
                }

                lineNodes.Add(lineNode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.ErrorCode == "NoSuchKey")
            {
                // Condition 5: the line's artifact genuinely is not in the bucket. That was
                // previously logged at Information — a level nobody reads — which is how a
                // completely failed TTS produced a green, narration-less render with no signal
                // anywhere. It is a WARNING now, and it names the FULL storage key as well as the
                // line id, because the key is the only thing an operator can hand to the object
                // store to find out what happened.
                missingArtifactLineIds.Add(lineId);
                _logger.LogWarning(
                    ex,
                    "Run timeline step {StepOrder}: Voiceover line {LineId} artifact not found at storage key {StorageKey}; the line is dropped and will not be heard in the render.",
                    context.Step.StepOrder, lineId, storageKey);
                dropped.Add(new JsonObject { ["reason"] = "line_file_not_found", ["lineId"] = lineId });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex, "Run timeline step {StepOrder}: Voiceover line download/probe failed for line {LineId}.",
                    context.Step.StepOrder, lineId);
                dropped.Add(new JsonObject { ["reason"] = "line_download_or_probe_failed", ["lineId"] = lineId });
            }
        }

        // ---- 6. Check for overlapping lines (soft warning, not a failure) ----
        for (int i = 0; i < resolved.Count; i++)
        {
            for (int j = i + 1; j < resolved.Count; j++)
            {
                var line1 = resolved[i];
                var line2 = resolved[j];
                double line1End = line1.OutputStartSec + line1.PlayDurationSec;
                double line2End = line2.OutputStartSec + line2.PlayDurationSec;

                // Check if they overlap
                if (line1.OutputStartSec < line2End && line2.OutputStartSec < line1End)
                {
                    hasOverlap = true;
                    _logger.LogInformation(
                        "Run timeline step {StepOrder}: Voiceover lines overlap: {LineId1} [{Start1}, {End1}) and {LineId2} [{Start2}, {End2}).",
                        context.Step.StepOrder, line1.LineId, Math.Round(line1.OutputStartSec, 3), Math.Round(line1End, 3),
                        line2.LineId, Math.Round(line2.OutputStartSec, 3), Math.Round(line2End, 3));
                    break;
                }
            }
            if (hasOverlap)
                break;
        }

        // ---- 7. voiceover.headroom / voiceover.wer are written by Finish() from the inputs the
        // loop above collected, so every return path (including the early ones) carries them. ----
        return Finish();
    }

    /// <summary>Where one voiceover line plays, decided before any file is downloaded.</summary>
    /// <param name="OutputStartSec">The output-timeline start, or <c>null</c> when the line is dropped.</param>
    /// <param name="DropReason"><c>line_cut_away</c> / <c>anchor_cut_away</c> / <c>line_past_program_end</c> when dropped;
    /// <c>anchor_lost</c> when the anchor was cut away and no kept span can fit the line (the step fails).</param>
    /// <param name="SourceIndex">The source clip the line was resolved against (its anchor's own clip, or the primary one).</param>
    /// <param name="SourceStartSec">The source-clip second the start was taken from (the anchor's start, or the declared start).</param>
    /// <param name="Anchored">Whether the line was placed through its anchor id.</param>
    /// <param name="ShiftSec">How far an anchored line was pushed later so it does not talk over the previous line.</param>
    /// <param name="Reanchored">Whether the line's anchor was cut away and the line was moved to the nearest kept span that fits.</param>
    /// <param name="CutAwayReason">For an <c>anchor_lost</c> placement, the original <c>line_cut_away</c>/<c>anchor_cut_away</c> reason.</param>
    internal sealed record VoiceoverLinePlacement(
        double? OutputStartSec, string? DropReason, int SourceIndex, double SourceStartSec, bool Anchored, double ShiftSec,
        bool Reanchored = false, string? CutAwayReason = null);

    /// <summary>The plan marks a line the edit cut away and no kept span can fit; the caller fails the step with this code.</summary>
    internal const string NarrationAnchorLostReason = "anchor_lost";

    /// <summary>The failure code a line that lost its anchor and cannot be re-anchored fails the compile with.</summary>
    internal const string NarrationAnchorLostFailureCode = "NARRATION_ANCHOR_LOST";

    /// <summary>Raised by the voiceover resolution when a cut-away line cannot be re-anchored; fails the compile.</summary>
    internal sealed class NarrationAnchorLostException(string message) : Exception(message);

    /// <summary>
    /// Where a cut-away source second would sit on the OUTPUT timeline: the output boundary of the
    /// nearest kept span of that source (its start when the second is before it, its end when it is
    /// after). The second itself has no output frame — it was cut away — so this is the position the
    /// re-anchor chooses its nearest kept span from. <c>null</c> when the source is not in the cut at
    /// all, in which case the caller falls back to the start of the program.
    /// </summary>
    internal static double? ProjectSourcePositionToOutput(
        double sourceSec, int sourceIndex, OutputTimeline timeline, IReadOnlyList<ResolvedSpan> spans)
    {
        double? endOfLast = null;
        foreach (TimelinePlacement placement in timeline.Placements)
        {
            if (placement.SpanIndex >= spans.Count)
                continue;

            ResolvedSpan span = spans[placement.SpanIndex];
            if (span.SourceIndex != sourceIndex)
                continue;

            if (sourceSec < span.SnappedStart)
                return placement.OutputStartSec;
            if (sourceSec < span.SnappedEnd)
                return placement.OutputStartSec + (sourceSec - span.SnappedStart);

            endOfLast = placement.OutputEndSec;
        }

        return endOfLast;
    }

    /// <summary>
    /// The nearest kept span long enough to speak <paramref name="durationSec"/>: distances are
    /// measured on the OUTPUT timeline from <paramref name="virtualOutputSec"/> (the cut-away
    /// anchor's projected output position), and a tie goes to the earlier kept span. The line
    /// starts as close to its anchor's moment as the span allows while still fitting, and the
    /// returned source seconds are where that start sits in the chosen span's own source clip.
    /// <c>null</c> when no kept span is long enough — the line cannot be spoken anywhere.
    /// </summary>
    internal static (double OutputStartSec, int SourceIndex, double SourceStartSec)? FindReanchorSpan(
        double virtualOutputSec, double durationSec, OutputTimeline timeline, IReadOnlyList<ResolvedSpan> spans)
    {
        TimelinePlacement? best = null;
        ResolvedSpan? bestSpan = null;
        double bestDistance = double.PositiveInfinity;

        foreach (TimelinePlacement placement in timeline.Placements)
        {
            if (placement.SpanIndex >= spans.Count)
                continue;

            double spanLengthSec = placement.OutputEndSec - placement.OutputStartSec;
            if (spanLengthSec + 1e-9 < durationSec)
                continue;

            double distance = virtualOutputSec < placement.OutputStartSec ? placement.OutputStartSec - virtualOutputSec
                : virtualOutputSec > placement.OutputEndSec ? virtualOutputSec - placement.OutputEndSec
                : 0;

            // Strictly nearer only: a tie keeps the FIRST kept span, which is kept-span order.
            if (distance < bestDistance - 1e-9)
            {
                bestDistance = distance;
                best = placement;
                bestSpan = spans[placement.SpanIndex];
            }
        }

        if (best is null || bestSpan is null)
            return null;

        double startSec = Math.Clamp(
            virtualOutputSec, best.OutputStartSec, Math.Max(best.OutputStartSec, best.OutputEndSec - durationSec));
        return (startSec, bestSpan.SourceIndex, bestSpan.SnappedStart + (startSec - best.OutputStartSec));
    }

    /// <summary>
    /// Places every voiceover line on the output timeline. Pure, so tests can drive it directly.
    ///
    /// <para>
    /// <b>Anchored lines</b> (a NarrationPlan line whose <c>anchorId</c> names a known
    /// <c>s{n}</c>/<c>g{n}</c>/<c>t{n}</c>): the line starts where the surviving part of its anchor
    /// starts on the OUTPUT timeline, resolved against the anchor's OWN source clip through the
    /// source-aware <see cref="OutputTimeline"/> — the same mapping SFX cues and overlays use. The
    /// declared <c>startSec</c> of such a line is a back-to-back layout the Voiceover step made
    /// without a picture (see docs/voiceover.md "NarrationPlan"); reading it as a time on source 0
    /// is what dropped 7 of 8 lines of a multi-clip narrated edit as <c>line_cut_away</c>. Anchored
    /// lines are then laid out in output order and a line that would start before the previous
    /// anchored line has finished is pushed back to that line's end (<see cref="VoiceoverLinePlacement.ShiftSec"/>)
    /// — two narration lines are never spoken over each other. A line pushed to or past the end
    /// of the program is dropped as <c>line_past_program_end</c>.
    /// </para>
    /// <para>
    /// <b>Cut-away lines are re-anchored, not dropped.</b> When an anchor's every second was cut
    /// away (<c>anchor_cut_away</c>), or an unanchored line's declared start was cut
    /// (<c>line_cut_away</c>), the line is moved to the NEAREST kept span long enough to speak its
    /// measured duration (<see cref="FindReanchorSpan"/>) and reported as
    /// <see cref="VoiceoverLinePlacement.Reanchored"/>. A line no kept span can fit cannot be
    /// spoken anywhere: its placement is <c>anchor_lost</c> and the caller fails the compile with
    /// NARRATION_ANCHOR_LOST rather than shipping a film missing it.
    /// </para>
    /// <para>
    /// <b>Unanchored lines</b> (Inline / ScriptScenes, or an anchor id the artifact does not know):
    /// exactly the previous behaviour — the declared start mapped through the primary source,
    /// re-anchored as above when that second was cut.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<VoiceoverLinePlacement> PlanVoiceoverLinePlacements(
        IReadOnlyList<(string Id, double StartSec, double DurationSec, string? AnchorId)> lines,
        IReadOnlyDictionary<string, (double Start, double End, int SourceIndex)> idTimes,
        OutputTimeline timeline,
        IReadOnlyList<ResolvedSpan> keptSpans)
    {
        var result = new VoiceoverLinePlacement[lines.Count];
        var anchored = new List<(int Index, double Start)>();

        for (int i = 0; i < lines.Count; i++)
        {
            (string _, double startSec, double durationSec, string? anchorId) = lines[i];
            if (!string.IsNullOrEmpty(anchorId) &&
                idTimes.TryGetValue(anchorId, out (double Start, double End, int SourceIndex) anchor))
            {
                // The FIRST surviving second of the anchor — a keep span may begin partway into it.
                (double Start, double End)? window = timeline.MapWindowToOutput(anchor.Start, anchor.End, anchor.SourceIndex);
                if (window is not null)
                {
                    result[i] = new VoiceoverLinePlacement(window.Value.Start, null, anchor.SourceIndex, anchor.Start, true, 0);
                    anchored.Add((i, window.Value.Start));
                    continue;
                }

                result[i] = Reanchor(
                    i, anchor.Start, anchor.SourceIndex, durationSec, true, "anchor_cut_away", timeline, keptSpans, anchored);
                continue;
            }

            double? mapped = timeline.MapToOutputSec(startSec, VoiceoverSourceIndex);
            if (mapped is not null)
            {
                result[i] = new VoiceoverLinePlacement(mapped, null, VoiceoverSourceIndex, startSec, false, 0);
                continue;
            }

            result[i] = Reanchor(
                i, startSec, VoiceoverSourceIndex, durationSec, false, "line_cut_away", timeline, keptSpans, anchored);
        }

        // Output order (stable on plan order for equal starts), then no line starts before the
        // previous one has finished.
        double cursor = double.NegativeInfinity;
        foreach ((int index, double start) in anchored.OrderBy(a => a.Start).ThenBy(a => a.Index))
        {
            double placedStart = Math.Max(start, cursor);
            VoiceoverLinePlacement planned = result[index];
            if (placedStart >= timeline.TotalSec)
            {
                result[index] = planned with { OutputStartSec = null, DropReason = "line_past_program_end", ShiftSec = placedStart - start };
                continue;
            }

            result[index] = planned with { OutputStartSec = placedStart, ShiftSec = placedStart - start };
            double duration = lines[index].DurationSec;
            cursor = placedStart + (double.IsFinite(duration) && duration > 0 ? duration : 0);
        }

        return result;
    }

    /// <summary>
    /// Re-anchors one cut-away line to the nearest kept span that can fit its measured duration, or
    /// marks it <c>anchor_lost</c> when no span can. Adds the re-anchored line to the anchored layout
    /// so it can never talk over another line.
    /// </summary>
    private static VoiceoverLinePlacement Reanchor(
        int index, double sourceStartSec, int sourceIndex, double durationSec,
        bool anchoredById, string cutAwayReason,
        OutputTimeline timeline, IReadOnlyList<ResolvedSpan> keptSpans, List<(int Index, double Start)> anchored)
    {
        // A source that is not in the cut at all has no output position of its own; the start of the
        // program is the deterministic fallback, and the nearest fitting span is simply the first.
        double virtualOutputSec = ProjectSourcePositionToOutput(sourceStartSec, sourceIndex, timeline, keptSpans) ?? 0.0;
        (double OutputStartSec, int SourceIndex, double SourceStartSec)? reanchor =
            FindReanchorSpan(virtualOutputSec, durationSec, timeline, keptSpans);
        if (reanchor is null)
            return new VoiceoverLinePlacement(
                null, NarrationAnchorLostReason, sourceIndex, sourceStartSec, anchoredById, 0,
                Reanchored: false, CutAwayReason: cutAwayReason);

        anchored.Add((index, reanchor.Value.OutputStartSec));
        return new VoiceoverLinePlacement(
            reanchor.Value.OutputStartSec, null, reanchor.Value.SourceIndex, reanchor.Value.SourceStartSec,
            anchoredById, 0, Reanchored: true, CutAwayReason: cutAwayReason);
    }

    /// <summary>The project voice a Voiceover step output records for the whole step (<c>meta.voice.projectVoiceId</c>, or the voice casting chose), or null.</summary>
    internal static Guid? StepRecordedProjectVoice(JsonElement output)
    {
        VoiceoverOutputVoices voices = VoiceoverOutputVoices.Read(output.ValueKind == JsonValueKind.Object ? output.GetRawText() : null);
        return voices.ProjectVoiceId ?? voices.CastProjectVoiceId;
    }

    /// <summary>The vendor voice id a Voiceover step output records for the whole step (<c>meta.voice.remoteVoiceId</c>), or null.</summary>
    internal static string? StepRecordedVoice(JsonElement output) =>
        output.ValueKind == JsonValueKind.Object && output.TryGetProperty("meta", out JsonElement meta) && meta.ValueKind == JsonValueKind.Object
        && meta.TryGetProperty("voice", out JsonElement voice) && voice.ValueKind == JsonValueKind.Object
        && voice.TryGetProperty("remoteVoiceId", out JsonElement id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString())
            ? id.GetString() : null;

    /// <summary>The project voice the Voiceover step recorded on a line itself, when it names one; null for a library line or no record.</summary>
    private static string? RecordedProjectVoice(ResolvedVoiceoverLine line) =>
        Guid.TryParse(line.VoiceProject, out Guid voice) ? voice.ToString("D") : null;

    /// <summary>
    /// Builds the dialogue gate for the configured <see cref="RunTimelineStepConfig.VoiceoverMode"/>
    /// plus the pickup windows (always muted). Null when there is nothing to gate — OverMusic with
    /// no pickups — which keeps every audio chain byte-identical.
    /// </summary>
    internal static DialogueGate? BuildDialogueGate(
        RunTimelineStepConfig config,
        IReadOnlyList<(double Start, double End)> narrationWindows,
        IReadOnlyList<(double Start, double End)> pickupWindows)
    {
        List<(double Start, double End)> duck = [];
        List<(double Start, double End)> mute = [];
        switch (config.VoiceoverMode)
        {
            case VoiceoverMode.DuckDialogue:
                duck.AddRange(narrationWindows);
                break;
            case VoiceoverMode.ReplaceDialogue:
                mute.AddRange(narrationWindows);
                break;
            default:
                break;
        }
        mute.AddRange(pickupWindows);

        if (duck.Count == 0 && mute.Count == 0)
            return null;

        return new DialogueGate(
            duck, mute,
            DuckGainLinear: Math.Pow(10, Math.Clamp(config.VoiceoverDuckDb, -40, 0) / 20.0),
            RampSec: Math.Clamp(config.VoiceoverDuckRampMs, 0, 1000) / 1000.0,
            Mode: config.VoiceoverMode.ToString());
    }

    /// <summary>
    /// Builds the node-level <c>voiceover.fit</c> roll-up from the lines that were actually
    /// measured. Two shapes only, and never a throw:
    ///
    /// <list type="bullet">
    /// <item><c>{ applicable: true, measuredLineCount, overflowLineCount, overflowTotalSec,
    /// maxOverflowSec, unknownWindowLineIds }</c> — at least one line's window was found.
    /// <c>unknownWindowLineIds</c> is always present (possibly empty) so a PARTIAL measurement is
    /// visible rather than silently averaged into the totals.</item>
    /// <item><c>{ applicable: false, reason }</c> — nothing could be measured, with
    /// <c>no_resolved_lines</c> when no line resolved at all and <c>window_not_found</c> when
    /// lines resolved but none had a containing placement.</item>
    /// </list>
    ///
    /// <para>
    /// Degrading is the contract: a compile that cannot measure fit records WHY and still returns
    /// <see cref="StepStatus.Completed"/> with valid JSON, exactly like every other soft-failure
    /// path on this node. A missing measurement must never become a failed render.
    /// </para>
    /// </summary>
    private static JsonObject BuildVoiceoverFitNode(
        IReadOnlyList<NarrationLineFit> measuredLineFits,
        IReadOnlyList<string> unknownWindowLineIds,
        int resolvedLineCount)
    {
        NarrationFitSummary summary = NarrationFitFacts.Summarize(measuredLineFits, unknownWindowLineIds);

        if (!summary.Applicable)
        {
            return new JsonObject
            {
                ["applicable"] = false,
                ["reason"] = resolvedLineCount == 0 ? "no_resolved_lines" : "window_not_found"
            };
        }

        var unknownNodes = new JsonArray();
        foreach (string unknownLineId in summary.UnknownWindowLineIds)
            unknownNodes.Add(unknownLineId);

        return new JsonObject
        {
            ["applicable"] = true,
            ["measuredLineCount"] = summary.MeasuredLineCount,
            ["overflowLineCount"] = summary.OverflowLineCount,
            ["overflowTotalSec"] = summary.OverflowTotalSec,
            ["maxOverflowSec"] = summary.MaxOverflowSec,
            ["unknownWindowLineIds"] = unknownNodes
        };
    }

    /// <summary>
    /// Deterministic evidence for <c>AgentType.VideoReviewAgent</c> (see docs/video-editing.md
    /// "Background music"/"review loop"): the duration-weighted mean dialogue RMS across the KEPT
    /// spans only (from Phase 1's per-shot <see cref="VideoAnalysisShotAudio.RmsDbfs"/>) against
    /// the resolved ducked-music level, so a reviewer sees a hard, server-computed headroom number
    /// rather than something a model estimates from audio it cannot hear. <c>applicable: false</c>
    /// when no kept shot carries a Phase 1 audio descriptor (AnalyzeAudioLevels was off/degraded).
    /// </summary>
    private static JsonObject BuildDialogueHeadroom(
        VideoAnalysisArtifact artifact, IReadOnlyList<ResolvedSpan> resolvedSpans, double bedDb, int duckAttenDb, bool duckingOff)
    {
        double totalWeight = 0;
        double weightedSum = 0;

        foreach (VideoAnalysisShot shot in artifact.Shots)
        {
            if (shot.Audio is null)
                continue;

            foreach (ResolvedSpan span in resolvedSpans)
            {
                if (span.SourceIndex != shot.SourceIndex)
                    continue;

                double overlap = Math.Min(span.SnappedEnd, shot.EndSec) - Math.Max(span.SnappedStart, shot.StartSec);
                if (overlap <= 0)
                    continue;

                totalWeight += overlap;
                weightedSum += overlap * shot.Audio.RmsDbfs;
            }
        }

        if (totalWeight <= 0)
            return new JsonObject { ["applicable"] = false };

        double meanDialogueRmsDbfs = Math.Round(weightedSum / totalWeight, 1);
        double duckedMusicDbfs = Math.Round((double)(duckingOff ? bedDb : bedDb + duckAttenDb), 1);

        return new JsonObject
        {
            ["applicable"] = true,
            ["meanDialogueRmsDbfs"] = meanDialogueRmsDbfs,
            ["duckedMusicDbfs"] = duckedMusicDbfs,
            ["headroomDb"] = Math.Round(meanDialogueRmsDbfs - duckedMusicDbfs, 1)
        };
    }

    /// <summary>The <c>speechCoverage</c> output node: how much speech the cut list kept and where the plan's sound effects sit (see <see cref="SpeechCoverage"/>).</summary>
    private static JsonObject? BuildSpeechCoverageNode(
        VideoAnalysisArtifact artifact,
        IReadOnlyList<(double Start, double End, int SourceIndex, IReadOnlyList<string> OriginIds)> finalSpans,
        IReadOnlyList<ResolvedSfxCue> resolvedSfx,
        JsonObject? sfxNode,
        double targetDurationSec,
        Func<int, bool> isBridgeSource)
    {
        var tokens = new List<SpeechToken>();
        foreach (IGrouping<int, VideoAnalysisWord> g in artifact.Words.GroupBy(w => w.SourceIndex))
            tokens.AddRange(g.Select(w => new SpeechToken(w.StartSec, w.EndSec, g.Key)));
        var wordSources = tokens.Select(t => t.SourceIndex).ToHashSet();
        tokens.AddRange(artifact.Segments.Where(sg => !wordSources.Contains(sg.SourceIndex))
            .Select(sg => new SpeechToken(sg.StartSec, sg.EndSec, sg.SourceIndex)));

        var skip = new HashSet<int>(artifact.Sources?.Where(si => si.IsComposition).Select(si => si.SourceIndex) ?? []);
        foreach (int idx in finalSpans.Select(sp => sp.SourceIndex).Distinct().Where(isBridgeSource))
            skip.Add(idx);

        // Only the plan's own cues (the sfx node lists them); inserted-asset sound is not an effect.
        int planned = sfxNode?["cues"] is JsonArray planCues ? planCues.Count : 0;
        var cues = resolvedSfx.Take(planned)
            .Select(c => new CoverageSfxCue(
                c.OutputStartSec, c.AnchorId, Math.Round(20 * Math.Log10(Math.Max(1e-6, c.GainLinear)), 1)))
            .ToList();
        return SpeechCoverage.Build(
            finalSpans.Select(sp => (sp.Start, sp.End, sp.SourceIndex)).ToList(), tokens, cues, targetDurationSec, skip);
    }

    /// <summary>Seconds of picture held after the last narration line ends — a line that stops on the very last frame reads as cut off.</summary>
    internal const double NarrationTailSec = 0.25;

    /// <summary>
    /// How long the program must be extended so its last narration line (plus
    /// <see cref="NarrationTailSec"/>) ends before the picture does — 0 when every line already
    /// fits. <paramref name="programOffsetSec"/> is the generated cold open in front of the body
    /// the lines are timed against. See docs/voiceover.md "Narration and the end of the program".
    /// </summary>
    internal static double ComputeNarrationHoldSec(
        IReadOnlyList<ResolvedVoiceoverLine> lines, double programSec, double programOffsetSec = 0)
    {
        if (lines.Count == 0 || programSec <= 0)
            return 0;
        double lastEnd = programOffsetSec + lines.Max(l => l.OutputStartSec + l.PlayDurationSec);
        double hold = lastEnd + NarrationTailSec - programSec;
        return hold > 0.001 ? Math.Round(hold, 3) : 0;
    }

    /// <summary>Holds the last frame for <paramref name="holdSec"/> (the narration hold's picture half).</summary>
    internal static string BuildNarrationHoldVideoFilter(double holdSec) =>
        $"tpad=stop_mode=clone:stop_duration={FfmpegArgvFormat.Number(Math.Round(holdSec, 3))}";

    /// <summary>
    /// The C1 warning for an edit that left offered clips unused (or a composition unbroken) with no
    /// verified reason from the brief — the customer-facing half of the <c>interleave</c> review fact.
    /// </summary>
    internal static JsonObject BuildInterleaveWarning(InterleaveVerdict verdict)
    {
        string message = verdict.UsedSources.Count == 1
            ? $"The edit uses only one of the {verdict.OfferedSources.Count} clips it was given; the others were left out " +
              "without a reason from the brief."
            : "The finished composition plays as one unbroken run; none of the other clips was placed between its scenes, " +
              "and the brief gave no reason to keep it that way.";
        return new JsonObject { ["code"] = "single_source_edit", ["message"] = message };
    }

    /// <summary>The customer-facing warning of the voiceover source-speech guard (plain words, no ids).</summary>
    internal static JsonObject BuildSourceSpeechGuardWarning(VoiceoverSourceSpeechGuardResult guard) => new()
    {
        ["code"] = guard.WarningCode,
        ["message"] = guard.MuteSource
            ? "The video you started from already has narration in its own sound, so its sound was turned off to avoid hearing the narration twice. " +
              "Music and sound effects still play."
            : "The footage already has speech under the narration, so the two may talk over each other. " +
              "Use the Duck dialogue or Replace dialogue voiceover mode to lower or remove that speech."
    };
}
