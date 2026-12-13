using System.Text.Json;
using ReelBolt.Shared.Data.Models;
using ReelBolt.Shared.Workflows;

namespace ReelBolt.WorkflowEngine.Execution.Caching;

/// <summary>
/// A revision tag per deterministic step type, hashed into every step-cache key
/// (<see cref="StepCacheKeyBuilder"/>). The key already covers a step's configuration and its fully
/// resolved inputs, but not the CODE that turns them into output — so when a deterministic
/// executor's output changes for the same inputs, an identical re-run kept being served the old
/// result from cache. That is exactly how a fixed tracker would have kept replaying the broken
/// analysis it was fixed for.
///
/// <para>
/// <b>Bump the tag for a step type whenever its executor would produce different output from the
/// same config and inputs.</b> Prompt changes need no bump for an Agent step — its system prompt is
/// already hashed — but they do for a room step such as EditRoom, whose charter and seat/director
/// prompts are not. A step type with no entry hashes the empty string.
/// </para>
/// </summary>
public static class DeterministicStepRevisions
{
    /// <summary>The revision tag for <paramref name="stepType"/>.</summary>
    public static string For(StepType stepType) => stepType switch
    {
        // Purity-gated, self-tuned chroma growth; edge-contrast/temporal confidence; stride motion;
        // markerless object tracking with a format-tolerant vision locator; sub-pixel edge-line
        // insert corners sampled at the source's own frame rate.
        // Transient (sub-MinShotMs) shot spans folded into the shot they cut into; author-declared
        // scenes and generated-clip descriptions replace detection/captioning; no placements on a
        // composition; lenient caption list parsing; transcript segments with no speech (ASR
        // hallucinations on music/silence) discarded before ids are assigned; located shot subjects,
        // refined on a zoomed crop (LocateSubjects); an "orientation" block naming each source's shape and
        // the run's target format (docs/editing-styles.md); author-trimmed source windows (VideoSourceRef
        // InSec/OutSec) and long shots split into sub-shots (MaxShotSec, Part); measured music beat
        // facts (AnalyzeMusicBeats); plate edges re-located from the neighbouring frame's
        // (finger/reflection-robust), and visible-but-untracked plate spans recorded; sub-shot cut
        // points from the content (SubShotMode Content: motion pauses, framing changes, audio dips,
        // meta.subShots), each hold cut at its centre, every sub-shot boundary on a source frame edge;
        // insert plates detected on a full-chroma grid, outliers judged by a single-kink (hinge) path,
        // and corners, surface corners and bows smoothed by a robust, motion-adaptive, held-frame-aware fit.
        // The mask content key is now segmented by ObjectMatchScope (mask-scope-key-5): an analyze step
        // cached before that fix could hold the other scope's track set for the same config.
        // The artifact's sources[] now carry the ProjectFile / StepResult a source was resolved from
        // (source-identity-6), so a cached analysis lacking it would seed a trimmed source unresolved.
        // display-rotation-7 (#772): probe width/height are the DECODED size (Display Matrix 90/270 swaps them) and
        // segmentation uploads an upright mezzanine, so a cached analysis of a rotated source holds sideways geometry/masks.
        // edit-moments-1 (VideoAnalyze): the event detector reads an edited video with EditMomentAnalyzer. Stored events of the same video change: frame-exact hard cuts (also inside panels and in montages), soft transitions, appear/leave/move/change by cell wavefronts, a Flash type (whole-frame and local), CaptionTick for running caption words, whole-picture moves; view.events and the outline carry a plain-word "what"; the offer to a sound designer is one per 2 s at most, 0.8 s apart. Events also carry a "kind" where it is known (a hard cut between two full pictures and a camera move inside one are "footage"), and footage is left out of the sound offer. A camera move found by the global motion fit carries the way the camera goes (left, right, up, down, a diagonal, in, out) and its "what" says so.
        // hdr-tonemap-1 (VideoAnalyze, render plan, ThumbnailGenerate, ExtractFrame): HLG/PQ sources are tone-mapped to BT.709 before the keyframes, the frame grabs and the compiled picture are made.
        // hdr-tonemap-2 (VideoAnalyze, render plan, ThumbnailGenerate, ExtractFrame): the HLG tone-map knee moved to mobius param=0.2, so every delivered picture and frame grab from HLG changes. VideoAnalyze is here because its vision keyframes and contact sheets go through HdrToneMap.Filter (the delivery chain), not the unchanged AnalysisFilter; a cached analysis would otherwise carry captions from the pre-change rendering.
        // untrusted-view-names-1 (picture-overlay security): every analysis view now sanitises the
        // user-supplied names it carries (overlayMedia, music, musicTracks, sfxClips) and adds the
        // untrustedText notice, for flag-on and flag-off configs alike. A pre-fix cache entry holds
        // the old, unsanitised view, so this suffix is UNCONDITIONAL: an existing analysis re-runs
        // once rather than replaying raw names to a downstream agent.
        // events-1 (video events analysis): view.events / meta.events / the artifact's merged Events (AnalyzeEvents). UNCONDITIONAL like the other tags: an analysis cached before the flag existed re-runs once.
        // outline-1 (progressive context): view.outline / view.sectionEvents / meta.outline (Outline); the events digest joins the outline digest. UNCONDITIONAL like events-1.
        // word-timings-1 (VideoAnalyze): word timings are also read from segment-nested words, so a cached analysis of the same audio may now carry words.
        StepType.VideoAnalyze => "2026-10-17.insert-smoothing-content-sub-shots-6+prompted-region-effects-1+mask-gap-check-2+reacquire-slots-3+match-scope-4+mask-scope-key-5+source-identity-6+run-brief-source-1+display-rotation-7+display-upright-9+hdr-tonemap-2+analysis-copy-3+untrusted-view-names-1+events-1+outline-1+view-coverage-1+speech-outline-1+edit-moments-1+tap-seed-1+word-source-index-1+word-timings-1",
        // run-brief-language-voice-1: the brief fills Language / ProjectVoiceId and voice mode none skips the step.
        // run-brief-length-1 (render plan) and run-brief-source-1 (VideoAnalyze): the brief fills TargetDurationSec / the ASR language hint.
        // Lines carry their sanitized spoken text and anchor id (what captions are cut from);
        // health-aware speech provider choice + voice_provider_* warnings.
        // narration-fit-measured-1: the pre-synthesis gate moved from the 1.8 budget x 1.15 to the
        // 4.0 words/s hard ceiling, so the same input can now complete where it previously failed.
        StepType.Voiceover => "2026-10-04.voiceover-text-provider-health-1+run-brief-language-voice-1+pronunciation-overrides-nfc-1+narration-fit-enforce-1+fish-language-1+project-pronunciation-glossary-1+narration-fit-measured-1",
        // First revision. The selection rule (ThumbnailCandidateSelector), the fit/quality args and
        // the text band all live in first-party code and change the bytes from the same config, so
        // this tag is what lets a later change to any of them invalidate a cached thumbnail.
        StepType.ThumbnailGenerate => "2026-10-09.thumbnail-candidate-selection-1+hdr-tonemap-2",
        // First revision: the frame-seek rule (time / first / last), crop-then-downscale filter and encoder args.
        // Revision 2 (QA-P1-14): the output JSON no longer carries frameStorageKey (the no-storage-key rule),
        // so an identical re-run must not be served the cached output that still did.
        StepType.ExtractFrame => "2026-10-18.extract-frame-2+hdr-tonemap-2",
        // First revision: region selection (explicit pins over the catch-all, screens only) and the emitted plan shape.
        StepType.PinInsert => "2026-10-18.pin-insert-1",
        StepType.AudioCleanup => "2026-11-02.audio-cleanup-1",
        StepType.VideoEnhance => "2026-11-03.video-enhance-1",
        // First revision. An EditRoom step has no AgentDefinition of its own: its seats and director are named
        // inside EditRoomConfigJson by id, and the charter (EditRoomStepExecutor.EditRoomCharterPrompt) plus the
        // built-in seat and director prompts are resolved at run time, so none of them is in the key. A change to
        // any of those prompts therefore needs this bump or an identical re-run replays the old decision.
        // edit-room-shot-judging-1: speech is not the only content (action and scenery judged on merit), "g" ids
        // are silence spans attached to the shot they start in, and "the brief" is the User Request.
        // outline-ids-2: ids come from meta.offeredIdRanges too (a very long film has no phrase list), ColorGradeRoom reads outline.colour.
        // outline-ids-1: in outline mode the ids listed as ranges (view.outline.phrases / shots) are offered too, and the charter
        // carries the long-footage paragraph.
        StepType.EditRoom => "2026-11-01.edit-room-shot-judging-1+outline-ids-2",
        // outline-ids-1 (GraphicsRoom, ColorGradeRoom): the charter carries the long-footage paragraph, ColorGradeRoom also offers the
        // shot ids listed as ranges in outline mode, and the GraphicsRoom turns may read the footage and events tools. The charters are
        // resolved at run time, so only this tag turns the change into a cache miss.
        StepType.GraphicsRoom => "2026-11-10.outline-ids-1",
        StepType.ColorGradeRoom => "2026-11-10.outline-ids-2",
        // First revision: the loudness node carries checks[] (LoudnessAssessor findings, silence pass).
        StepType.TimelineRender => "2026-11-10.loudness-checks-1+motion-timeline-carry-1",
        _ => string.Empty
    };

    /// <summary>
    /// The revision tag for a step with this configuration. Identical to <see cref="For(StepType)"/> except
    /// for config-conditional suffixes: a VideoAnalyze whose <c>sceneDetection</c> is <c>Sensitive</c>, that
    /// produces an offer list (view-budget-1) or emits overlay offers. Each lets one feature be revised
    /// without touching any other key. <paramref name="configJson"/> is the step's OWN config.
    /// </summary>
    public static string For(StepType stepType, string? configJson)
    {
        string tag = For(stepType);

        // run-timeline-render-1: a render of the run timeline's head (not a stored editor timeline) renders what the run's batches
        // folded to. Conditional, so every stored-timeline render keeps its key.
        if (stepType == StepType.TimelineRender && TryReadBoolProperty(configJson, ReelBolt.Shared.Workflows.RunTimeline.RunTimelineConfigKeys.UseRunTimeline, IsTrue))
            return tag + "+run-timeline-render-1";

        if (stepType != StepType.VideoAnalyze)
            return tag;

        // cursor-tracks-1: an analysis that derives cursor tracks (opt-in DeriveCursorTracks) gains u{n} tracks in the artifact.
        // Only such a config changes, so every other analysis keeps its cache key and its bytes.
        if (TryReadBoolProperty(configJson, "deriveCursorTracks", IsTrue))
            tag += "+cursor-tracks-1";

        if (UsesSensitiveSceneDetection(configJson))
            tag += "+sensitive-scenes-1";

        // soft-scenes-1 (dynamic-edit T-001): SceneDetection Soft adds a lagged frame-difference pass and
        // marks its shots. Only a Soft analysis changes, so every other config keeps its cache key.
        if (UsesSoftSceneDetection(configJson))
            tag += "+soft-scenes-1";

        // view-budget-1 (issue 3, run a60d5aae): a view whose detail DEGRADED to None keeps its overlay
        // placements when they still fit, and the envelope warns (overlay_placements_suppressed,
        // music_tracks_suppressed, sfx_clips_suppressed, insert_regions_suppressed,
        // overlay_offers_suppressed) when an offer list was left out for budget. Only a step that can
        // produce one of those lists changes, so the suffix is conditional on them and every other
        // analysis keeps its cache key (and is not re-analysed for this). Placed before
        // media-overlay-offers-1 so that suffix stays the tag's last.
        if (UsesViewBudgetOffers(configJson))
            tag += "+view-budget-1";

        // reserved-view-2 adds outline.colour, meta.offeredIdRanges and no limit key on outline warnings.
        // reserved-view-1 (footage edit quality): with the outline on, the offer lists, the outline and the whole-film phrase list
        // are kept and the size limit is raised for them (meta.effectiveMaxOutputChars) instead of the lists being dropped.
        // Conditional on the outline flag, so every other analysis keeps its cache key.
        if (TryReadBoolProperty(configJson, "outline", IsTrue))
            tag += "+reserved-view-2";

        // sfx-worthy-events-1 (footage edit quality): an analysis that offers sound-effect clips lists only the
        // moments a sound belongs to (not every beat) unless sfxWorthyEventsOnly is false. Conditional on the
        // option being effective, so every other analysis keeps its cache key.
        if (UsesSfxWorthyEvents(configJson))
            tag += "+sfx-worthy-events-1";

        // sfx-library-1 (footage edit quality): includeSfxLibrary adds the built-in library sounds to the x{n} offers (with
        // category and tag words). Conditional on the flag and the offer, so every other analysis keeps its cache key.
        if (TryReadBoolProperty(configJson, "offerSfxClips", IsTrue) && TryReadBoolProperty(configJson, "includeSfxLibrary", IsTrue))
            tag += "+sfx-library-1";

        // insert-rigid-pose-1 (green screen occlusion): a tracked insert region is solved as one rigid plate
        // (ChromaPlatePoseTracker), so a track whose corner or edge something covers keeps its geometry, and
        // a track follows its plate over the frames it is in view. The same footage yields different
        // insertRegions. Conditional on detectInsertRegions, so every other analysis keeps its cache key.
        if (TryReadBoolProperty(configJson, "detectInsertRegions", IsTrue))
            tag += "+insert-rigid-pose-1";

        // media-overlay-offers-1 (picture-overlay T-002): a flag-on VideoAnalyze lists the project's
        // pictures/videos and the overlay windows and appends them to the artifact and view, so the
        // same config produces different output. Conditional on the flag exactly as the design asks
        // (§6.3), so a flag-off analysis keeps today's cache key and is never re-analysed for this.
        if (UsesOverlayOffers(configJson))
            tag += "+media-overlay-offers-1";

        // music-beat-read-1 (dynamic-edit): analyzeMusicBeats measures the beat grid with the remote-session retry, so a long
        // track keeps its grid and every failure is named. Conditional on the flag; every other analysis keeps its key.
        if (TryReadBoolProperty(configJson, "analyzeMusicBeats", IsTrue))
            tag += "+music-beat-read-1";

        // receipt-view-1 (shared-project-engine phase 1): a Receipt-mode analysis hands the agents a receipt in place of the
        // bounded view, so the same config produces a different output. Conditional on viewMode being Receipt; a Full (or
        // absent) mode keeps today's cache key and is never re-analysed for this.
        if (UsesReceiptView(configJson))
            tag += "+receipt-view-1";

        if (TimelineRangeCacheSources.Any(configJson))
            tag += "+timeline-range-1";

        return tag;
    }

    /// <summary>True when the VideoAnalyze config's view mode is Receipt, read as the step reads it.</summary>
    private static bool UsesReceiptView(string? configJson) => ReelBolt.Shared.Workflows.VideoEvents.VideoViewModes.IsReceipt(configJson);

    private static readonly string[] ViewBudgetOfferFlags =
        ["emitOverlayPlacements", "offerMusicTracks", "offerSfxClips", "detectInsertRegions", "emitOverlayOffers"];

    private static bool UsesViewBudgetOffers(string? configJson) =>
        ViewBudgetOfferFlags.Any(flag => TryReadBoolProperty(configJson, flag, IsTrue))
        || TryReadBoolProperty(configJson, "trackObjects", value => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0);

    private static bool UsesSfxWorthyEvents(string? configJson) =>
        TryReadBoolProperty(configJson, "offerSfxClips", IsTrue)
        && !TryReadBoolProperty(configJson, "sfxWorthyEventsOnly", value => value.ValueKind == JsonValueKind.False);

    private static bool IsTrue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => value.TryGetInt32(out int n) && n != 0,
        JsonValueKind.String => bool.TryParse(value.GetString(), out bool enabled) && enabled,
        _ => false
    };

    private static bool UsesSensitiveSceneDetection(string? configJson) =>
        TryReadBoolProperty(configJson, "sceneDetection", value => value.ValueKind switch
        {
            JsonValueKind.String => string.Equals(value.GetString(), nameof(SceneDetectionMode.Sensitive), StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => value.TryGetInt32(out int n) && n == (int)SceneDetectionMode.Sensitive,
            _ => false
        });

    private static bool UsesSoftSceneDetection(string? configJson) =>
        TryReadBoolProperty(configJson, "sceneDetection", value => value.ValueKind switch
        {
            JsonValueKind.String => string.Equals(value.GetString(), nameof(SceneDetectionMode.Soft), StringComparison.OrdinalIgnoreCase),
            JsonValueKind.Number => value.TryGetInt32(out int n) && n == (int)SceneDetectionMode.Soft,
            _ => false
        });

    /// <summary>True when the config JSON's <c>emitOverlayOffers</c> is explicitly true (the analyzer's default is false).</summary>
    private static bool UsesOverlayOffers(string? configJson) =>
        TryReadBoolProperty(configJson, "emitOverlayOffers", value => value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => value.TryGetInt32(out int n) && n != 0,
            JsonValueKind.String => bool.TryParse(value.GetString(), out bool enabled) && enabled,
            _ => false
        });

    private static bool TryReadBoolProperty(
        string? configJson, string name, Func<JsonElement, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(configJson))
            return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            foreach (JsonProperty property in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return predicate(property.Value);
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }
}
