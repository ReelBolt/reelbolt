using System.Text.Json.Serialization;

namespace ReelBolt.Shared.Data.Models;

/// <summary>
/// Type of agent available in the system.
/// </summary>
public enum AgentType
{
    CodeStructureAnalyzer,
    DependencyAnalyzer,
    ComponentInventoryAnalyzer,
    RouteAndApiAnalyzer,
    StyleAndThemeExtractor,
    RemotionComponentTranslator,
    AnimationStrategyAgent,
    DirectorAgent,
    ScriptwriterAgent,
    AuthorAgent,
    ReviewAgent,
    FileSummarizerAgent,
    Custom,
    /// <summary>
    /// Deterministic, non-LLM data extraction and projection built-in agent used by
    /// StepType.Extract steps. Never sent to a model.
    /// </summary>
    ExtractTransform,
    /// <summary>
    /// LLM agent that decides which shots/silence gaps/transcript spans to KEEP from a bounded,
    /// id-anchored view of a video analysis (StepType.VideoAnalyze output). Never emits a
    /// timestamp — see ReelBolt.Shared.Data.OutputSchemas.VideoEditDecisionOutput.
    /// </summary>
    VideoStoryEditor,
    /// <summary>
    /// Deterministic, non-LLM video derushing, cutting, and generation. Runs ffmpeg or calls
    /// an external video-generation provider, never a model itself.
    /// </summary>
    VideoTransform,
    /// <summary>
    /// LLM agent that plans zero or more motion-graphics overlays (lower-thirds, titles,
    /// callouts) anchored ONLY to opaque placement ids offered by a StepType.VideoAnalyze step
    /// (Phase 3). Never emits a coordinate or a timestamp — see
    /// ReelBolt.Shared.Data.OutputSchemas.MotionGraphicsPlanOutput.
    /// </summary>
    MotionGraphicsPlanner,
    /// <summary>
    /// LLM agent used by a StepType.ReviewLoop step in the video-editing templates
    /// (video-derush-edit / video-derush-edit-graphics) to score the compiled edit and, when the
    /// score is below MinScore, loop execution back to an earlier VideoStoryEditor/
    /// MotionGraphicsPlanner step with concrete feedback. Reviews deterministic facts already
    /// computed by RunTimelinePlanner (transcript sentence-boundary check, overlay frame
    /// coverage) rather than judging code/lint quality like AgentType.ReviewAgent — see
    /// ReelBolt.Shared.Data.OutputSchemas.VideoReviewOutput and docs/video-editing.md.
    /// </summary>
    VideoReviewAgent,
    /// <summary>
    /// LLM agent that picks a single background-music track (an offered "m{n}" id, drawn from a
    /// StepType.VideoAnalyze step's OfferMusicTracks-derived candidate list) plus enum-word
    /// choices for intensity/ducking/fit for the video-editing pipeline's optional background
    /// music (see docs/video-editing.md "Background music"). Never emits a dB value, level, or
    /// timestamp - see ReelBolt.Shared.Data.OutputSchemas.MusicPlanOutput. The deterministic
    /// alternative (RunTimelineStepConfig.MusicTrackProjectFileId, set directly by the workflow
    /// author) does not require this agent at all.
    /// </summary>
    MusicSupervisor,
    /// <summary>
    /// LLM agent used TWICE by a StepType.EditRoom step: once per-turn as the moderator
    /// participant in the room's live Microsoft.Agents.AI.Workflows group chat (free-form prose,
    /// emits the literal sentinel "ROOM_DECIDED" once satisfied), and once more, OUTSIDE the group
    /// chat, for a single ordinary structured-output synthesis call that converts the room's
    /// discussion into ONE schema-validated VideoEditDecisionOutput — the exact same schema
    /// AgentType.VideoStoryEditor emits, and reused verbatim: same rushcut invariant (never a
    /// timestamp, only offered ids). See docs/video-editing.md "The edit room".
    /// </summary>
    VideoEditDirector,
    /// <summary>
    /// LLM agent used TWICE by a StepType.GraphicsRoom step — the motion-graphics analogue of
    /// AgentType.VideoEditDirector: once per-turn as the lead-artist moderator participant in the
    /// room's live group chat (free-form prose, emits the literal sentinel "ROOM_DECIDED" once
    /// satisfied), and once more, OUTSIDE the group chat, for a single ordinary structured-output
    /// synthesis call that converts the room's discussion into ONE schema-validated
    /// MotionGraphicsPlanOutput — the exact same schema AgentType.MotionGraphicsPlanner emits,
    /// reused verbatim: same extended rushcut invariant (never a timestamp OR a pixel coordinate,
    /// only offered placement ids). Unlike VideoEditDirector, this agent's synthesis call carries
    /// the same sandbox+Remotion+render tool set as MotionGraphicsPlanner (minus WriteProjectFile)
    /// so a synthesized overlay can be backed by a real rendered transparent asset — see
    /// ToolGroupCatalog's rationale. Room-participant turns are tool-restricted to read-only by
    /// GraphicsRoomStepExecutor regardless. See docs/video-editing.md "The graphics room".
    /// </summary>
    MotionGraphicsDirector,
    /// <summary>
    /// LLM agent that picks ONE whole-program colour-grade treatment for a compiled edit as
    /// enum WORDS only (a named look plus strength/shadow/highlight words — see
    /// ReelBolt.Shared.Data.OutputSchemas.ColorGradePlanOutput). Never emits an RGB value, a
    /// curve/gamma/gain number, a percentage, or a timestamp — every property is a plain string
    /// (guarded by ColorGradePlanOutputInvariantTests), and RunTimelinePlanner alone
    /// resolves the words to concrete ffmpeg eq/colorbalance/colorlevels/hue parameters from
    /// first-party tables (ColorGradeFilterBuilder). Deliberates over the same bounded
    /// VideoAnalyze view (measured per-shot colour temperature/tone/saturation words) the story
    /// editor sees. See docs/video-editing.md "Color grading".
    /// </summary>
    Colorist,
    /// <summary>
    /// LLM agent used TWICE by a StepType.ColorGradeRoom step — the colour-grading analogue of
    /// AgentType.VideoEditDirector: once per-turn as the supervising-colorist moderator
    /// participant in the room's live group chat (free-form prose, emits the literal sentinel
    /// "ROOM_DECIDED" once satisfied), and once more, OUTSIDE the group chat, for a single
    /// ordinary structured-output synthesis call that converts the room's discussion into ONE
    /// schema-validated ColorGradePlanOutput — the exact same schema AgentType.Colorist emits,
    /// reused verbatim: same words-only invariant (never a numeric colour value). Same minimal
    /// read-only tool scope as VideoEditDirector — unlike MotionGraphicsDirector, nothing about
    /// a grade ever needs rendering. See docs/video-editing.md "The color grade room".
    /// </summary>
    ColorGradeDirector,
    /// <summary>
    /// LLM agent that plans zero or more discrete sound-effect cues (whooshes, clicks, dings,
    /// stingers) for a compiled edit — each cue an offered "x{n}" SFX-clip id (drawn from a
    /// StepType.VideoAnalyze step's OfferSfxClips-derived candidate list) anchored to an offered
    /// cut-anchor id ("s{n}"/"g{n}"/"t{n}"), plus enum-word Timing/Volume choices — see
    /// ReelBolt.Shared.Data.OutputSchemas.SfxPlanOutput and docs/video-editing.md
    /// "Sound effects". Never emits a timestamp, a dB value, or a duration (guarded by
    /// SfxPlanOutputInvariantTests); RunTimelinePlanner alone resolves each anchor id to an
    /// output-timeline moment and each word to a concrete gain/offset. Unlike background music,
    /// there is deliberately NO deterministic no-agent config path — cue placement is inherently
    /// editorial (see docs/video-editing.md "Sound effects" for the rejected alternative).
    /// </summary>
    SoundDesigner,
    /// <summary>
    /// Conversational workflow assistant agent providing free-form chat with read-only workflow
    /// management capabilities (list agents, validate, propose, apply, execute workflows).
    /// Never emits structured output — see Inference.Api.Agents.AssistantAgent.
    /// </summary>
    Assistant,
    /// <summary>
    /// LLM agent that plans zero or more GENERATED shots (b-roll cutaways, a cold open, an end
    /// card, screen content) from a bounded, id-anchored StepType.VideoAnalyze view — each shot
    /// an offered cut-anchor id ("s{n}"/"g{n}"/"t{n}") for its placement, optional offered "s{n}"
    /// keyframes, enum-word purpose/camera/duration choices, and free-prose prompt text — see
    /// ReelBolt.Shared.Data.OutputSchemas.GeneratedShotPlanOutput and docs/video-generation.md
    /// "Planning the shots". Never emits a timestamp, a frame count, a duration in seconds, a
    /// resolution, or a URL (guarded by GeneratedShotPlanOutputInvariantTests); the deterministic
    /// StepType.VideoGenerate step alone resolves the enum words to concrete provider parameters
    /// and is the only component that can spend money. Same minimal read-only tool scope as
    /// VideoStoryEditor/MusicSupervisor/SoundDesigner — ProjectRead + FailWorkflow only, with
    /// explicitly NO sandbox, NO render, and NO tool that can spend.
    /// </summary>
    ShotDirector,
    /// <summary>
    /// LLM agent that writes the words a voice speaks over the compiled edit (see
    /// docs/voiceover.md) — each line an offered cut-anchor id ("s{n}"/"g{n}"/"t{n}") plus the
    /// line's own prose and a prose delivery direction, never a number — see
    /// ReelBolt.Shared.Data.OutputSchemas.NarrationPlanOutput. Replaces the hand-written
    /// "Inline" narration script phase 1 shipped. The rushcut invariant, extended: every
    /// property is a plain string AND no property is even NAMED for a time (guarded by
    /// NarrationPlanOutputInvariantTests), so it is structurally incapable of emitting a
    /// timestamp, an offset, a duration, a frame number, a coordinate, or a percentage. A
    /// separate deterministic step measures how long each synthesized line actually runs against
    /// the shot it is anchored to and feeds any overflow back through the review loop; the model
    /// never counts. Same minimal read-only tool scope as
    /// VideoStoryEditor/MusicSupervisor/SoundDesigner/ShotDirector — ProjectRead + FailWorkflow
    /// only, with explicitly NO sandbox, NO render, and NO tool that can spend.
    /// </summary>
    NarrationWriter,
    /// <summary>
    /// LLM agent that plans PICKUPS for a talking-head edit (see docs/voiceover.md "Pickups"):
    /// each a corrected sentence anchored to ONE offered transcript-segment id ("t{n}") that the
    /// presenter flubbed, re-recorded by the deterministic Voiceover step in the presenter's own
    /// consented, cloned voice and spliced by the compile step over exactly that segment's window
    /// — see ReelBolt.Shared.Data.OutputSchemas.PickupPlanOutput. A SEPARATE schema from
    /// VideoEditDecisionOutput on purpose (a repair is temporal; the rushcut invariant stays
    /// untouched), with its own invariant test (PickupPlanOutputInvariantTests): every property a
    /// plain string, none named for a time. Same minimal read-only tool scope as NarrationWriter.
    /// </summary>
    PickupPlanner,
    /// <summary>
    /// LLM agent that translates a NarrationPlanOutput into another language for a localized dub
    /// (see docs/voiceover.md "Dubs"): same lines, same anchor ids, translated prose — emitting
    /// the SAME NarrationPlanOutput schema it reads, so a NarrationPlan-sourced Voiceover step
    /// consumes the translation unchanged. Same minimal read-only tool scope as NarrationWriter.
    /// </summary>
    NarrationTranslator,
    /// <summary>
    /// LLM agent that revises a finished Remotion composition in place (see
    /// docs/design/composition-revisions.md): given a restored workspace, a plain-language change
    /// request and optional targets (scene names, frame ranges, a timeline region), it makes
    /// TARGETED edits (EditSandboxFile/ApplySandboxFileEdits, a new file only for a new component),
    /// verifies the touched scenes with GetCompositionInfo/RenderPreviewStills and renders once.
    /// Run only by StepType.Revise through ICompositionRevisionRunner — deliberately not the Author
    /// agent with another prompt: Author's contract is "assemble the whole film from upstream
    /// analysis" (RenderManifestOutput, Author-specific output validation, whole-file writes),
    /// which is exactly the rewrite a revision must not do. Output: CompositionRevisionOutput.
    /// </summary>
    CompositionReviser,
    /// <summary>
    /// LLM agent that designs ONE still graphic for the picture (thumbnail) editor — a title
    /// treatment, a badge, a price tag, an arrow or callout, a stylised number, a shape composition —
    /// as React (a Remotion <c>Still</c>) in the execution's sandbox, on a TRANSPARENT frame, checking
    /// it with RenderPreviewStills. It never renders the deliverable itself: the runner renders the
    /// final transparent PNG deterministically, verifies and crops it, and the Inference API adds it
    /// as a layer. Run only by StepType.DesignGraphic through IGraphicDesignRunner (see
    /// docs/editor.md "Designed graphics"). A separate agent rather than the Author or the
    /// CompositionReviser: both contracts are about a FILM (whole-timeline assembly, or a targeted
    /// revision rendered with RenderVideoAndUploadToStorage), while this one is a single transparent
    /// still whose render the platform owns. Output: GraphicDesignOutput.
    /// </summary>
    GraphicDesigner,

    /// <summary>
    /// LLM agent for the dailies room (issue #93 phase 4): judges which of several GENERATED
    /// takes of the same planned shot (<c>v{n}t{k}</c> ids offered by a multi-source VideoAnalyze
    /// over a VideoGenerate step's clips) reads best, emitting a <c>TakeSelectionOutput</c> —
    /// offered take ids plus prose only, never a timestamp or a score number (guarded by
    /// <c>TakeSelectionOutputInvariantTests</c>). Used as every seat of a StepType.DailiesRoom
    /// step and as its solo fallback. Same minimal read-only tool scope as VideoStoryEditor.
    /// See docs/video-generation.md "Dailies: choosing between takes".
    /// </summary>
    TakeSelector,

    /// <summary>
    /// LLM agent used TWICE by a StepType.DailiesRoom step — the dailies analogue of
    /// AgentType.VideoEditDirector: once per-turn as the moderator participant in the room's live
    /// group chat (free-form prose, emits the literal sentinel "ROOM_DECIDED" once satisfied), and
    /// once more, OUTSIDE the group chat, for a single structured-output synthesis call that
    /// converts the room's discussion into ONE schema-validated TakeSelectionOutput — the exact
    /// schema AgentType.TakeSelector emits. Same minimal read-only tool scope.
    /// </summary>
    DailiesDirector,

    /// <summary>
    /// LLM agent that plans zero or more pictures or videos shown over the film (design
    /// <c>docs/design/picture-overlay.md</c> §7) — each choice an offered media id ("m{n}") from
    /// <c>view.overlayMedia</c>, an offered overlay-window id ("o{n}") from <c>view.overlayWindows</c>,
    /// and enum WORDS for form, anchor, size, border and sound; plus the one documented numeric
    /// exemption, a bounded 0..100 opacity. Never emits a timestamp or a coordinate — see
    /// ReelBolt.Shared.Data.OutputSchemas.MediaOverlayPlanOutput. Same minimal read-only tool
    /// scope as VideoStoryEditor: ProjectRead + FailWorkflow only, with explicitly NO sandbox,
    /// NO render and NO write tool — it authors nothing. Appended (never inserted) because the
    /// enum is persisted by name.
    /// </summary>
    OverlayPlanner,

    /// <summary>
    /// Plans camera moves, speed ramps, flashes and graphics on detected events (design
    /// <c>docs/design/video-events-analysis.md</c> section 5): one <c>MotionPlanOutput</c> of ids and words, applied by
    /// the render plan (<c>EnableMotion</c> + <c>MotionPlan</c>). ProjectRead + WorkflowControl only; it authors nothing.
    /// Appended (never inserted) because the enum is persisted by name.
    /// </summary>
    MotionDirector,

    /// <summary>
    /// A late planner (design <c>docs/design/dynamic-edit.md</c>) that sees the generated clip ids the story editor cannot: it
    /// emits only the <c>dynamics</c> list (<c>DynamicsPlanOutput</c>, words and offered ids), applied by the render plan
    /// (<c>DynamicsPlan</c>) on top of the story editor's own list. ProjectRead + WorkflowControl only; it authors nothing.
    /// Appended (never inserted) because the enum is persisted by name.
    /// </summary>
    DynamicsPlanner
}

/// <summary>
/// Type of track in an editing timeline.
/// </summary>
/// <remarks>
/// Edit-v2 contract encoding: camelCase string (<c>"video"</c>/<c>"audio"</c>), integers rejected.
/// </remarks>
[JsonConverter(typeof(EditTimelineEnumJsonConverter))]
public enum TrackKind
{
    Video,
    Audio
}

/// <summary>
/// How to handle aspect ratio mismatches in video editing.
/// </summary>
/// <remarks>
/// Edit-v2 contract encoding: camelCase string (<c>"fit"</c>), integers rejected.
/// </remarks>
[JsonConverter(typeof(EditTimelineEnumJsonConverter))]
public enum AspectPolicy
{
    Fit,
    Fill,
    Stretch
}

/// <summary>
/// Interpolation method for keyframed animation.
/// </summary>
/// <remarks>
/// Edit-v2 contract encoding: camelCase string (<c>"linear"</c>, <c>"easeInQuad"</c>), integers rejected.
/// </remarks>
[JsonConverter(typeof(EditTimelineEnumJsonConverter))]
public enum InterpKind
{
    Linear,
    EaseInQuad,
    EaseOutQuad,
    EaseInOutQuad,
    EaseInCubic,
    EaseOutCubic,
    EaseInOutCubic,
    Step,
    Smoothstep
}

/// <summary>
/// Origin of an edited timeline item.
/// </summary>
/// <remarks>
/// Edit-v2 contract encoding: camelCase string (<c>"manual"</c>), integers rejected.
/// </remarks>
[JsonConverter(typeof(EditTimelineEnumJsonConverter))]
public enum ProvenanceOrigin
{
    Manual,
    Generated,
    Imported,
    Analyzed
}

/// <summary>
/// Type of asset reference in editing.
/// </summary>
/// <remarks>
/// Edit-v2 contract encoding: camelCase string (<c>"projectFile"</c>/<c>"stepResult"</c>), integers rejected.
/// </remarks>
[JsonConverter(typeof(EditTimelineEnumJsonConverter))]
public enum AssetRefKind
{
    ProjectFile,
    StepResult
}
