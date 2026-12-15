# Agent timelines: the capability matrix and the contract

Status: SHIPPED. The matrix records what exists in the code today; the MCP and public-API
contract in sections 6 to 9 is built and published.

Related: the shared-project-engine.md design note (not in this export; the timeline document, the
hosts and the validator), [`editor.md`](../editor.md) (the editor's own controls),
[`video-editing.md`](../video-editing.md) (anchors and the compile),
[`platform-assistant-mcp.md`](../platform-assistant-mcp.md) (the MCP surface),
[`public-api.md`](../public-api.md) (the public API).

## 1. What this document decides

An outside assistant connected over MCP must be able to do what a person does in the
editor: create a timeline (blank or from a finished run), make edits, accept them, verify
the result, render it and fetch the film. It reaches every engine feature by name, and it
snaps to the same published anchors the editor snaps to. The public API gives an agent
holding an API key the same loop.

Two rules hold throughout:

1. **One path.** Every MCP and public-API write goes through the same
   `EditTimelineValidator`, the same `baseRevision` check and the same project permission
   as the editor's `PATCH`. There is no private write path and no bypass for an assistant.
2. **Nothing an agent plans around may refuse unconditionally.** A published tool that
   only answers `not_stageable_yet` is either implemented or removed from the catalogue;
   a tool that exists and then disappears is worse than no tool.

## 2. How to read the matrix

Each row is one capability, the field of the timeline document where it lives, what the
MCP surface can do with it today, what the editor can do with it today, and the anchors
it attaches to. The evidence column cites the source file and line that prove the row.

| Gap value | Meaning |
|---|---|
| **done** | The engine carries it; an MCP client can set it (once the lifecycle rows are closed) and the editor writes the same document field. |
| **MCP-only gap** | The engine and the editor carry it; the MCP surface has no tool, or the published tool answers `not_stageable_yet`. |
| **UI-only gap** | The engine and a working MCP tool carry it; the editor has no control writing that field. |
| **both** | Neither side reaches it today. |

The capability rows in section 3 are judged **with the five lifecycle rows closed** (B1 to
B5). The lifecycle rows are the universal blocker, so they are counted once rather than
repeated in every capability row.

**This matrix is a snapshot at `71660d027`.** Every "always refuses" in the MCP column
(`PlaceMusic`, `ApplyRegionEffect`, `AddMove`, `FollowSubject`, `AddRamp`, `AddFlash`,
`PinScreen`) is now a working tool (section 6), and the editor controls listed as missing for
program fades, loudness, screen inserts and output fit have landed (section 5). Where a row and
a later section disagree, the later section is current.

The matrix was read from the code at `71660d027`, not from earlier documentation. The
sources are `inference/src/ReelBolt.Engine.Core/Editing/*.cs`, the run-timeline and timeline
fold sources under `inference/src/ReelBolt.Shared/Workflows/RunTimeline/`,
`inference/src/ReelBolt.Inference.Api/Services/Assistant/McpTimeline*.cs`, the editor
components under `web/components/editor/` and `web/lib/editing/`, and the controllers
`EditTimelinesController.cs`, `MediaAnalysisController.cs` and
`EditTimelineFollowController.cs`. A bare file name below is one of these.

## 3. Capability families

### A. Engine capabilities (28 rows)

| # | Capability | Where it lives in the document | MCP surface today | Editor today | Anchors | Gap |
|---|---|---|---|---|---|---|
| A1 | Cut planning, keep-spans, remove-span | `Track` media clips; ripple ops (`extract`/`trim`/`blade`); `Item.Intent.AnchorId` (`Item.cs:54`) | `KeepSpans`/`RemoveSpan` stage; `KeepSpans` compiles to client-side cuts (`McpTimelineTools.cs:746`; `apply-proposal.ts:24`) | Cut, trim, ripple delete (`ClipActionMenu.tsx:169`), remove shot (`CutWorkspace.tsx:131`) | events `e{n}`, shots `s{n}`, section boundaries `c{n}`, silences, gaps | **done** |
| A2 | Band titles and on-screen graphics | `TitleClip.Band/Box/Subtext/FadeMs/SizePolicy/LegibilityFloor` (`Item.cs:373-421`; `TitleBand` and `TitleBox` at `ParityFields.cs:70,91`) | `AddTitle` stages text, kind, size and position only: no subtext, box, edge, fade or size policy | Plain titles; band move, resize, font and template (`TransformOverlay.tsx:193`, `band-title.ts`, `InspectorPanel.tsx:740`); **no subtext, box, edge, fade, size-policy or legibility control** | events `e{n}`, placements `p{n}` | **both** (band sub-fields) |
| A3 | Media overlays and cards: picture-in-picture, card, border, overlay audio | `MediaClip.Overlay` (`Item.cs:315`, `MediaOverlay` at `ParityFields.cs:202-218`), `ClipBorder` (`ParityFields.cs:56`), `Purpose` (`Item.cs:311`) | none: no `PlaceOverlay`; the design lists it, the catalogue does not | no control writes `overlay`; the picture-in-picture toast writes `transform` only (`pip-toast.tsx:13`) | media offers `m{n}`, windows `o{n}` | **both** |
| A4 | Seam transitions between shots | `Transition.TransitionType` and frames, `Transition.AudioRamp` (`Item.cs:634-661`) | partial: only the transition word on `RemoveSpan`; no transition tool | transitions (`SeamControls.tsx:77-149`, `TransitionPicker.tsx:106`); **no `AudioRamp` control** | cut pairs | **both** (`AudioRamp`) |
| A5 | Program fades: picture and sound, colour | `EditTimelineSettings.Program` (`EditTimeline.cs:22`), `ProgramFades` (`ParityFields.cs:131-145`) | none | none: types only (`types.ts:235-255`); the settings panel has size, rate and aspect only (`TimelineSettingsPanel.tsx:43-90`) | program start and end | **both** |
| A6 | Loudness target | `ProgramIntent.Loudness` (`ParityFields.cs:184`) | none | partial: `LoudnessTargetSection.tsx:16` stores a local target and moves faders; Deliver writes the render request (`RenderSettings.tsx:132`), not `settings.program.loudness` | program | **both** |
| A7 | Music bed and gain | music `MediaClip.GainDb` (`Item.cs:209`), `Track.Duck` (`EditTimeline.cs:77`), the compile's `MusicGainDb` | `PlaceMusic` published but **always refuses** (`not_stageable_yet`, `McpTimelineTools.cs:115-117`) | clip gain (`InspectorPanel.tsx:562`), fader and pan (`MixerPanel.tsx:132`); duck writes gain keys, not `Track.Duck` (`DuckSection.tsx`, `duck-state.ts:90`) | beats, downbeats, silences | **MCP-only gap** |
| A8 | Sound effects | audio `MediaClip` at a resolved anchor; `Intent("sfx", anchorId)` (`TimelineFold.Audio.cs:82`) | `PlaceSound` stages (add track, place on top) | SFX library adds assets (`SfxLibraryPanel.tsx:113`), placed as normal clips; no anchor picker | events `e{n}`, shots, section boundaries, silences | **done** |
| A9 | Captions and caption looks | `Caption.Look/Position/Text`, plus the kept compile fields `Style/FontSizePx/FontColor/BoxColor/Box*/TextPadX/Highlight/HighlightColor/Font` (`Item.cs:551-632`) | none | `SubtitlesPanel.tsx:158`, `CaptionLookPicker.tsx` write `look`/`position`; **no control for the kept style, font, colours, box or highlight** | program time | **both** |
| A10 | Voice-over and pickups | audio clips; `Track.Duck`; `AnchorVoiceMix` on the run side | none: `PlaceVoiceLine` absent | VO records (`VoRecorderPanel.tsx:97`); **no pickups, no program voice-over or duck fields** | speech units, words, gaps | **both** |
| A11 | Region effects: object effects, event windows | `MediaClip.RegionEffects` (`Item.cs:276`) | `ApplyRegionEffect` published but **always refuses** | `ObjectEffectsSection.tsx:99` writes `regionEffects` | region tracks `g{n}`, insert regions `r{n}`, events | **MCP-only gap** |
| A12 | Reframes and follow-the-subject | `MediaClip.Reframe` (`Item.cs:257`), `ClipTransform` keys (`Item.cs:332`) | `AddMove` and `FollowSubject` published but **always refuse** | reframe (`MaskReframeFields.tsx:61`), follow writes transform keys (`FollowSection.tsx:241`) | subject and follow tracks, events | **MCP-only gap** |
| A13 | Event moves: zoom, pan, shake | `ClipTransform` keys (`Item.cs:332`) | `AddMove` published but **always refuses** | Events lane zoom, pan and shake write a keyframe (`event-actions.ts`) | events `e{n}` | **MCP-only gap** |
| A14 | Flash cues | run side `FlashCues` become tint and transform; editor side is a three-frame white `generatorClip` | `AddFlash` published but **always refuses** | Events lane Flash writes a generator clip (`flashPlan`), a different mechanism | events `e{n}` | **both** |
| A15 | Speed ramps | `MediaClip.SpeedRamp` (`Item.cs:303`, `SpeedRamp` at `ParityFields.cs:46-54`); retime | `AddRamp` published but **always refuses** | constant `retime` only (`InspectorPanel.tsx:366`); **no `speedRamp` from-to control** | events `e{n}` | **both** |
| A16 | Cut on events | clip boundaries snapped to `e{n}` | partial: `KeepSpans` cuts at ids; no event-specific tool | Events lane "Cut here" (`blade`) | events `e{n}` | **done** |
| A17 | Screen inserts: pinned, surface, reflections, plates | `InsertClip.Surface/Reflections/Plates/Quad/Matte` (`Item.cs:502-550`) | `PinScreen` published but **always refuses** | no insert creation; Compose edits only `quad` and `matte` (`ComposeProperties.tsx:213-270`) | insert regions `r{n}` | **both** |
| A18 | Generated clips placed on the timeline | `MediaClip` placed for Cutaway, ColdOpen, EndCard and SeamBridge | none: `PlaceGeneratedClip` absent | media-pool insert of the delivered file; no `GeneratedClips` control | generation step, clip id | **MCP-only gap** |
| A19 | Censor: labelled regions, whole frame | whole-frame seeder withholds windows; labelled regions are carried by track `n8` | none | region blur and pixelate possible (`ObjectEffectsSection.tsx`); **no whole-frame censor control** | region tracks, labels | **both** |
| A20 | Colour grade: words and stack | `ProgramIntent.Grade` (`ParityFields.cs:167`, `ProgramGrade` at `:220`); `GradeStack`, `ColorGroup`, `AdjustmentClip` (`Item.cs:754`) | `SetLook` stages (`setProperty grade`, `EditProposal.cs:1354`) | clip grade, groups and nodes (`ColorWorkspace.tsx:194`, `GradeNodeList.tsx`); **no `settings.program.grade` control** | program, clip | **UI-only gap** (program words) |
| A21 | Output format and fit | settings size and aspect (`EditTimelineSettings`, `EditTimeline.cs:14-27`), `AspectPolicy`, per-source fit | none | partial: resolution, rate and `aspectPolicy` (`TimelineSettingsPanel.tsx:46-90`); **no `CanvasFill`, `OutputFit` or `SourceFits`** (workflow only, `VideoCompileStepConfig.tsx:520`) | program | **both** |
| A22 | Dynamics: the pace of the edit | **engine parity open** (`VideoCompileParityInventory.cs:321-322`): punches, speeds and one-frame strobes are carried, but a whip slides and blurs the picture without moving the cut, so a dynamics run is still refused by name at the start; the track's `AudioDynamics` is audio-only | none | none (audio dynamics only, `BusesPanel.tsx:50`) | events, beats | **both** (engine gap first) |
| A23 | Track properties: gain, pan, EQ, denoise, leveler, duck | `Track.GainDb/Pan/Eq/Dynamics/Denoise/Leveler/Duck` (`EditTimeline.cs:33-79`) | none | gain, pan and EQ (`MixerPanel.tsx:116-180`), denoise and leveler (`CleanVoice.tsx`); **`Track.Duck` unwritten** | track | **MCP-only gap** |
| A24 | Markers, annotations, intents | `Marker` (`EditTimeline.cs:106`), `EditAnnotation` (`ParityFields.cs:32`), `Item.Intent` (`Item.cs:54`) | `AddNote` stages (as `addMarker`); no marker tool | markers (`MarkersPanel.tsx`); **annotations and intents have no control** (`MediaView.tsx:132` is project media, not the document) | any anchor, source time | **both** (annotations and intents) |
| A25 | Sequences and compound clips | `Sequences` (`EditTimeline.cs:146`), `CompoundClip` (`Item.cs:687`) | none | `StructurePanel.tsx:102`, `SequenceEditorModal.tsx:32` | none | **MCP-only gap** |
| A26 | Multicam | `MulticamClip` (`Item.cs:713`), angles, cuts | none | `StructurePanel.tsx:139-155` | angles | **MCP-only gap** |
| A27 | Audio buses | `Buses`, `AudioBus` (`EditTimeline.cs:147,179`) | none | `BusesPanel.tsx:186-212` | track | **MCP-only gap** |
| A28 | Silence trimming: Remove, Cap, Pad, Mute | planner `ranges + report` becomes trim, extract, blade and mute ops; one revision bump, one undoable program per mode | `ApplySilenceTrim { timelineId, baseRevision, policy { mode, minSilenceMs 300, padMs, maxGapMs, sides }, scope? { mediaRefs? } }` is the agreed shape and is **not built**; destructive, no always-ask over MCP | today `RemoveSilenceDialog.tsx:85` is a client-side heuristic (`remove-silence.ts`); the per-mode control with pad, cap, floor and sides is **not built** | gaps `gap:{n}` (primary), silences, words | **both** (engine planner in progress; the MCP tool and the editor control are still to build) |

### B. Lifecycle: what an MCP client needs to work in a loop (5 rows)

| # | Capability | Where it lives | MCP surface today | Editor today | Gap |
|---|---|---|---|---|---|
| B1 | Create a blank timeline | `POST /edit-timelines` (`EditTimelinesController.cs:393`), Edit permission | `CreateEditTimeline` | Hub **New timeline** | **done** |
| B2 | Copy a run into a new timeline | `POST /edit-timelines` with `SeedStepResultId` (`:423`), output gate (`:435`); `POST /{id}/duplicate` (`:1445`) | none; an MCP OAuth token is denied on these routes (`McpScopeRoutes.cs:16`) | **Open in editor** row (`openTimelineForRender`) | **MCP-only gap** |
| B3 | Read and verify: validator, diff | `EditTimelineValidator.Validate` on PATCH (`:752`); `ReadTimeline` returns a staged view and document text; `CheckTimeline` returns counts and lanes, **not** validator violations (`TimelineAgentTools.cs:491-516`) | partial: no validator run, no headless diff, no frame-accurate read | Viewer, check, history | **MCP-only gap** |
| B4 | Accept or apply an edit | `PATCH` with `changeSetId` and `changeSetSeen` (`:778-805`); validator and `baseRevision` (`409`) | none; an MCP set is explicitly refused on accept: `400 CHANGE_SET_SEEN_REQUIRED` (`:3515`) | Save accepts the set | **MCP-only gap** |
| B5 | Render and fetch the film | `POST /{id}/render` (`:1532`), `GET /{id}/renders` (`:2261`), output download | none; only the generic `SaveWorkflow` and `ExecuteWorkflow` path with a `TimelineRender` step | Deliver | **MCP-only gap** |

### C. Snapping points: one catalogue (15 rows)

One catalogue is required. Today there is none: anchors live in four places (the stored
analyses, the `VideoAnalyze` artifact, the document and the render-event sidecar) and each
is exposed differently. The id families the engine actually uses: `s{n}` detected shot,
`t{n}` speech unit, `w{n}` word, `g{n}` silence span **and** `g{n}` segmentation track (a
collision: `BuildIdTimeIndex` binds `g` to silence only), `r{n}` insert region, `u{n}`
cursor, `c{n}` outline section, `e{n}` event (detected and declared merged).

| # | Anchor kind | Produced where | API today | MCP today | Editor today | Attachable by id, unplaced reported? | Gap |
|---|---|---|---|---|---|---|---|
| C1 | detection event `e{n}` (declared render events merged) | artifact `Events` and `RenderEvents` (`VideoAnalysisArtifact.cs:149,213`); on-demand `events` | `GET …/media/{ref}/analysis/events`; artifact | `ListVideoEvents`, `DescribeVideoWindow` (run artifact; ids and words, "never a time") | Events lane and snap (`useEventsLaneController.tsx:142`) | `AddTitle` and `PlaceSound` take `e{n}`; the fold reports `anchor_cut_away`; MCP reads do not report fold drops | **MCP-only gap** |
| C2 | shot `s{n}` (the only shot store; **scenes are not modelled**) | artifact `VideoAnalysisShot` (`:739`); on-demand `shots` ranges without ids | `GET …/analysis/shots`; artifact | none (`ListVideoShots` and `GetVideoOutline` are WorkflowEngine-only) | read only; not a snap target | no | **both** |
| C3 | speech unit `t{n}` | artifact `VideoAnalysisSegment` (`:797`) | `GET …/analysis/transcript`; artifact | only nearest `t{n}` lines inside `ListVideoEvents` and `DescribeVideoWindow` | `TranscriptPanel.tsx` (read) | no | **both** |
| C4 | beat | `AnalysisBeatsResult.BeatTimesSec`; artifact `Beat` | `GET …/analysis/beats` | `GetMusicBeats` bars only, no raw beat array | beat grid and snap (`useTransport.ts:112`) | no | **MCP-only gap** |
| C5 | downbeat | `FirstDownbeatIndex` and `BeatsPerBar` | `GET …/analysis/beats` | `GetMusicBeats` bars only | snap | no | **MCP-only gap** |
| C6 | silence boundary `g{n}` | artifact `VideoAnalysisSilenceSpan` (`:785`); on-demand ranges without ids | `GET …/analysis/silence`; artifact | none | `RemoveSilenceDialog.tsx` (client heuristic) | no; input to `ApplySilenceTrim` (A28) | **both** |
| C7 | **gap `gap:{n}`** (explicit word spacing) | `FalAiScribeTranscriptionClient` keeps the provider's `spacing` as `TranscriptResult.Gaps`; the on-demand `transcript` kind stores them as `AnalysisTranscriptResult.Gaps` | `GetMediaAnalysis` `kind: "gaps"` through the stored-analysis reader | none (tool registration is the parity owner's) | none | no; the primary anchor for `ApplySilenceTrim` (A28) | **MCP-only gap** |
| C8 | word `w{n}` | artifact `VideoAnalysisWord` (`:813`); on-demand words without ids | `GET …/analysis/transcript`; artifact | none | transcript panel (read) | no | **both** |
| C9 | subject and follow track | `POST`/`GET …/media/{ref}/subject-tracks`, `POST …/edit-timelines/{id}/follow`; artifact cursor `u{n}` | the routes above | no listing; `FollowSubject` write only (refuses) | `FollowSection.tsx` | no | **both** |
| C10 | insert plate region `r{n}` | artifact `VideoInsertRegionTrack` (`:421`) | artifact only | no listing; `PinScreen` write only (refuses) | none | `PinScreen` would take `r{n}` but always refuses | **both** |
| C11 | region-effect track `g{n}` (segmentation) | artifact `VideoSegmentationTrack` (`:1175`), **id collides with silence `g{n}`** | `GET …/step-results/{id}/segmentation-tracks` | no listing; `ApplyRegionEffect` write only (refuses) | `ObjectEffectsSection.tsx` (indirect) | `ApplyRegionEffect` would take it but always refuses | **both** |
| C12 | chapter or section boundary `c{n}` | `VideoEventOutline` sections | artifact outline only | only the `section` filter of `ListVideoEvents`; no outline-listing tool | none | no | **MCP-only gap** |
| C13 | user marker | document `Marker` | timeline document (`PATCH`) | none (no marker tool; `AddNote` only) | `MarkersPanel.tsx` and snap (`snapping.ts:36`) | no | **MCP-only gap** |
| C14 | declared render event | `RenderEvents` sidecar, merged into `e{n}` | artifact | through `ListVideoEvents` | Events lane | same as C1 | **MCP-only gap** |
| C15 | one published catalogue: stable namespaced id, kind, label, source time, output time, confidence, filters by kind, window and confidence | — | none | none | none | — | **both** |

### D. Analysis in slices over MCP (8 rows)

The MCP tool registration and the tool shape are one owner's; the readers and the data
contract are another's, and one tool has one owner. The approved shape:

- `GetMediaAnalysis { mediaRef, kind, fromSec?, toSec?, cursor?, limit? }`, `kind` a closed
  enum `shots | silences | motion | events | beats | gaps` (transcript words are read through
  `ReadProjectTranscript`, below). Read-only, free, capped in tokens and in calls per turn,
  project access re-checked per call, and no storage keys in answers.
- `ReadProjectTranscript { mediaRef, fromSec, toSec, cursor?, limit? }` returns words with
  per-word start and end, the `estimated` flag, and the recogniser's own `confidence` when it
  reported one (`null` when it did not).
- **Honesty over emptiness.** Each answer distinguishes *not analysed* (and what to do),
  *degraded* and *genuinely empty*. An empty array never reads as "no shots" when nobody
  ran shot detection.
- **Scenes do not exist as a store.** Outline sections (`c{n}`) are what exists; no outline
  section is labelled "scene".

| # | Slice or rule | State today | Approved shape | Gap |
|---|---|---|---|---|
| D1 | `GetMediaAnalysis`: shots | stored by the free `shots` kind, **unexposed over MCP** | `kind: "shots"`, windowed | **both** |
| D2 | `GetMediaAnalysis`: silences | stored by the free `silence` kind, **unexposed over MCP** | `kind: "silences"`, windowed | **both** |
| D3 | `GetMediaAnalysis`: motion | stored by the free `motion` kind, **unexposed over MCP** | `kind: "motion"`, windowed | **both** |
| D4 | `GetMediaAnalysis`: events | `ListVideoEvents` and `DescribeVideoWindow` are reachable over chat and MCP, but in run-artifact scope, words only, **no times** | `kind: "events"`, media or timeline scope, source and output time | **MCP-only gap** |
| D5 | `GetMediaAnalysis`: beats | `GetMusicBeats` reachable over MCP, **bars only, no raw beat or downbeat array** | `kind: "beats"`, raw beat and downbeat times | **MCP-only gap** |
| D6 | `ReadProjectTranscript`: words | the transcript is stored (metered), **unexposed over MCP** | words with start and end plus `estimated` and the recogniser's `confidence` when reported, windowed | **both** |
| D7 | `GetMediaAnalysis`: gaps | stored inside the metered `transcript` row as the recogniser's measured `spacing` (`AnalysisTranscriptResult.Gaps`); the same list the silence planner reads | `kind: "gaps"`, windowed, honesty states | **MCP-only gap** |
| D8 | honesty, pagination, caps | no; REST returns the whole result | not-analysed versus degraded versus empty; `cursor` and `limit`; token and call caps; no storage keys | **both** |

### E. Public API (`/api/public/v1`): a first-class agent surface (5 rows)

An MCP OAuth token is refused on every REST route by design, so every capability is a tool.
An agent with an `rbk_` API key must be able to do the same lifecycle over the public API.
The public API now serves the timeline lifecycle under `/projects/{p}/timelines` (create,
read, edit, render, poll and output link); anchors and analysis slices are still MCP-only.

For this family only, the four values read as: **done** means both agent surfaces;
**MCP-only gap** means the MCP path exists and the public API does not; **both** means
neither. `UI-only gap` does not apply.

| # | Public API capability | Today | MCP today | Gap |
|---|---|---|---|---|
| E1 | create a timeline (blank or from a run) | `POST …/timelines` (`stepResultId`) | create tools | **done** |
| E2 | read a timeline (document, revision, anchors, analysis slices) | `GET …/timelines/{id}` (document, revision) | partial (`ReadTimeline`, the run-artifact readers) | **MCP-only gap** |
| E3 | edit a timeline (ops, a staged set, accept) | `PATCH …/timelines/{id}` (ops + `baseRevision`) | stage-only | **MCP-only gap** |
| E4 | render a timeline | `POST …/timelines/{id}/render` | render tool | **done** |
| E5 | fetch the rendered film | `GET …/renders/{executionId}` + short-lived output link | `GetExecutionStatus` and `SaveOutputAsFile` | **done** |

## 4. The counts

| Family | Rows | done | MCP-only gap | UI-only gap | both |
|---|---|---|---|---|---|
| A. Engine capabilities | 28 | 3 | 9 | 1 | 15 |
| B. Lifecycle | 5 | 0 | 5 | 0 | 0 |
| C. Snapping points | 15 | 0 | 6 | 0 | 9 |
| D. Analysis slices | 8 | 0 | 2 | 0 | 6 |
| E. Public API | 5 | 3 | 2 | 0 | 0 |
| **Total** | **61** | **6** | **24** | **1** | **30** |

The three done rows are A1 (cuts), A8 (sound effects) and A16 (cut on events). The one
UI-only row is A20's program colour words. A11, A12 and A13 are MCP-only only because the
tool exists and refuses; unblocking the staging compiler is a small change, not a new tool.
A9 moved from an MCP-only gap to `both` after the caption-kept-fields change landed: the
engine now carries the kept caption style, font, colours, box and highlight, and neither
the MCP surface nor the editor sets them. A22 stays `both` with the engine gap first: a
dynamics whip cannot yet be laid on the timeline, so a dynamics run is refused by name.

## 5. What lands first

**Landed.** The lifecycle (B1 to B5), the anchor catalogue and the analysis slices (sections 7
and 8), and the editor controls for censor, screen inserts, program fades and loudness, media
overlays and output fit are built. The plan below is kept as the order they were built in; the
capability rows in section 3 are the historical reading that each step closed.

1. **The MCP lifecycle (B1 to B5).** Accept the caller's own staged set through the same
   `PATCH`, validator and `baseRevision` path; create blank and from a run; render and
   fetch. Nothing an agent does can land until this exists, and it makes every "staged"
   row real. The agreed `ApplySilenceTrim` shape (A28) is a direct edit carrying
   `baseRevision`; the same validator path serves it.
2. **The snapping catalogue and the analysis slices (C15 and D1 to D8).** One
   `ListAnchors` plus `GetMediaAnalysis` surface with namespaced stable ids, source and
   output time, labels, confidence, filters, attach-by-id and an honest `unplaced` report;
   `gap:{n}` comes from word spacing (A28's primary anchor). This is the prerequisite for
   every anchored capability (A1, A2, A8, A16, A28, C10, C11).
3. **The UI-only engine fields (A19, A17, A5/A6 and A3/A21).** Censor, screen inserts,
   program fades and loudness, media overlays and cards, and output fit: the engine carries
   them and no person can set them. These are the rows where "every engine feature in the
   editor" is literally false today.

## 6. The agent-timeline contract over MCP

The MCP catalogue publishes **30** timeline tools, every one read-only or destructive
(`McpTimelineCatalog.cs`): 7 reads — `ReadTimeline`, `DescribeTimelineItem`,
`ListTimelineChanges`, `CheckTimeline`, `GetTimelineRender`, `GetMediaAnalysis` and
`ReadProjectTranscript` — and 22 writes — `CreateEditTimeline`, `CreateEditTimelineFromRun`,
`ApplyTimelineChanges`, `RejectTimelineChanges`, `RenderTimeline`, `ApplyTimelineOps`,
`KeepSpans`, `RemoveSpan`, `PlaceMusic`, `PlaceSound`, `AddTitle`, `AddGraphicAsset`,
`SetLook`, `AddMove`, `AddRamp`, `AddFlash`, `FollowSubject`, `ApplyRegionEffect`,
`PinScreen`, `ReviseItem`, `RemoveItem` and `AddNote` — plus the metered `AskSpecialist`.
No tool answers `not_stageable_yet`: every write stages into the caller's open change set,
and the direct calls below are one atomic program. Every write, direct or staged, ends in the
same `EditTimelineValidator` run.

The lifecycle tools are grouped by what they do to the document.

| Tool | Kind | Arguments | What it does |
|---|---|---|---|
| `CreateEditTimeline` | destructive | `{ name? }` | Creates a blank timeline in the call's project through `POST /edit-timelines`: Edit on the project, the same quota and the same document defaults. Returns the timeline id and its first revision. |
| `CreateEditTimelineFromRun` | destructive | `{ stepResultId, name? }` | Copies a finished run's timeline into a new editable timeline through the same create route with `SeedStepResultId` and the same output gate: a held result answers as absent. Returns the timeline id, revision and the `unplacedItems` the copy could not carry. |
| `ApplyTimelineChanges` | destructive | `{ timelineId, baseRevision, changeSetId?, changeSetSeen?, ops? }` | Accepts the caller's own staged change set, or applies a direct op list, as one atomic program through `PATCH /{id}` with the same `EditTimelineValidator` and `baseRevision`. A stale base answers `409` with the head revision; a refusal lists every violation path and message. Returns the new revision and the applied count. |
| `RejectTimelineChanges` | destructive, idempotent | `{ timelineId }` | Records the caller's decision to turn their own open staged set down. The document is never touched. |
| `ApplyTimelineOps` | destructive | `{ editTimelineId, baseRevision, ops[] }` | Applies one atomic batch of the editor's closed 34-op catalogue through the PATCH write core, as one revision with an executable undo. The whole batch or nothing. |
| `CheckTimeline` | read | `{ timelineId, revision? }` | Runs the validator and returns what it found: `violations[]` with `path` and `message`, revision, item counts per lane, the whole-document item total and the lanes the caller may write. |
| `RenderTimeline` | destructive | `{ timelineId, revision, settings? }` | Starts a render of one revision on the shared render queue (plan, then credits), priced and held before it starts. Returns the execution id to poll; a read-only or trial plan is refused exactly as the route refuses it. |
| `GetTimelineRender` | read | `{ timelineId, executionId? }` | One render's state, revision, size and duration; when done, a short-lived output link (200) or `202` while the link is being prepared. Never a storage key. |
| `GetMediaAnalysis` | read | `{ mediaRef, kind, fromSec?, toSec?, cursor?, limit? }` | The windowed analysis slices of section 7, one `kind` per call. |
| `ReadProjectTranscript` | read | `{ mediaRef, fromSec, toSec, cursor?, limit? }` | Words with start, end, `estimated` and the recogniser's `confidence` when reported (section 7). |

Silence trimming is not an MCP tool: `ApplySilenceTrim` was never published, and the planner is
reached through the editor's Trim silence control and the timeline REST routes. The public anchor
catalogue is read through `ReadTimeline` and every other timeline read (`unplacedAnchors`), not
through a separate `ListAnchors` tool, which was never published.

Two shapes stay together because they are one decision:

- **Staged versus direct.** The existing tools stage into one open change set for the
  caller and the timeline; `ApplySilenceTrim`, create and render are direct calls whose own
  shape is one atomic program. Both kinds go through the same `PATCH` and validator, so the
  author of a set is never a reason to relax the rules.
- **Refusals are readable.** A stale base names the head revision; a validator refusal lists
  every path and message; an accept refusal names the change set to re-read. A refusal that
  only says "no" is a bug.

## 7. Analysis reads: `GetMediaAnalysis` and `ReadProjectTranscript`

`GetMediaAnalysis` returns one slice per call:

```
GetMediaAnalysis {
  mediaRef,
  kind: "shots" | "silences" | "motion" | "events" | "beats" | "gaps",
  fromSec?, toSec?,
  cursor?, limit?
}
```

- **Closed kind set.** `gaps` reads the measured word spacing stored inside the transcript
  row; there is no free-form kind and no "all kinds" call. `transcript` is a stored kind but
  not a `GetMediaAnalysis` kind: its words are read through `ReadProjectTranscript` and its
  measured gaps through `kind: "gaps"`, so no tool asks `GetMediaAnalysis` for `transcript`.
- **Windowed and paginated.** Every item carries source time; an events answer also carries
  output time when the media is on the bound timeline. `limit` caps the page and `cursor`
  resumes it. A call returns at most 16,000 serialized characters
  (`AnalysisReaderBounds.MaxCharacters`, roughly 2,000 to 4,000 tokens depending on the
  tokenizer; the character cap is the hard bound, the token figure an approximation), and a
  turn makes at most six reads, matching the existing event readers.
- **Access per call.** Project access is re-checked on every call; a quarantined artifact is
  never read; another project is absent rather than refused.
- **No storage keys.** An answer carries ids, labels, words and times, never a bucket key,
  a signed URL or a run id.
- **The hint is structured, not a URL.** A `notAnalysed` answer carries
  `nextStep: {kind, cost, instruction}` — the kind to request, whether it is free or metered, and
  a sentence on what to do. The call that would produce it is the media analysis route
  (`POST /api/v1/projects/{p}/media/{ref}/analysis` with its `kinds` body), named by this
  documentation, never a URL and never a path field in the answer.
- **Thirty-two sources per report.** A timeline anchor report reads and reports at most 32
  distinct media sources per request (`TimelineAnchorCatalogue.MaxMediaPerRequest`); the rest
  are left for a narrower request, and the list keeps its own `cursor` and `limit` (100 by
  default, 500 at most).
- **Compound and multicam media are placed.** The anchor catalogue flattens the document before
  it maps placements (`TimelineFlattener.Flatten`), so a clip inside a compound or multicam
  contributes its media like any other clip. There is no "not listed" caveat.
- **Unplaced means `output: null`.** An anchor no enabled clip plays has `output: null` and no
  guessed time; its `placements` list is empty. An item attached to it keeps its own frame and
  is reported through `unplacedAnchors`.

`ReadProjectTranscript { mediaRef, fromSec, toSec, cursor?, limit? }` returns words in time
order with `startSec`, `endSec`, `estimated` and `confidence`. `estimated` is true when the
time came from a model alignment rather than from the provider's own word bounds; a caller
that needs frame accuracy must snap a word, not trust the flag. `confidence` is the
recogniser's own per-word figure, absent (null) when it did not report one and on rows
written before it was kept.

On the local engine the same tool reads the transcript stored by a request that the project
consented to (see `docs/local-engine.md`, "Transcription with your own key"). It never starts a
transcription: with no stored transcript it answers `notAnalysed` and says a key and the
project's consent are needed. The answer also carries the stored `language` when there is one.

### The analysis data contract: stored, exposed, step-executor-only

The stored kinds divide into exactly three groups. These are the only kinds that exist;
scenes are not one.

| Stored kind | Stored by | Served by |
|---|---|---|
| `shots` | free shot detection | `GetMediaAnalysis` `kind: "shots"` |
| `silence` | free silence detection | `GetMediaAnalysis` `kind: "silences"` |
| `motion` | free motion analysis | `GetMediaAnalysis` `kind: "motion"` |
| `events` | free event detection | `GetMediaAnalysis` `kind: "events"` |
| `beats` | free beat analysis | `GetMediaAnalysis` `kind: "beats"` |
| `transcript` | metered transcription | `ReadProjectTranscript` (words and confidence); `GetMediaAnalysis` `kind: "gaps"` (its measured gaps) |
| `shot_look`, `subtitle_track`, `shot_captions` | `VideoAnalyze` steps (free, free, metered) | **step-executor-only**: written for the run's own steps and the edit-proposal facts, never served by these readers |

The transcript row carries two things the recogniser may or may not report: each word's own
`confidence`, and the measured silences between words (`gaps`). Both are stored only as the
recogniser gave them; nothing is inferred. `gaps` absent means the recogniser did not report
measured spacing (an older row, or a provider that does not measure it), while an empty list
means it looked and found none; the gaps kind answers those two states differently
(`degraded` versus `ready` with no items). The gaps kind and the silence planner read the one
stored list through the same function, so a tool and a planner cannot disagree about the
ranges. Re-analysis of an existing file is what backfills these fields; no migration rewrites
old rows.

**Honesty over emptiness.** Every answer says which of three states it is in, with these
exact wire strings:

| State | What the answer carries |
|---|---|
| not analysed | `status: "notAnalysed"` and the analysis call that would produce it; never an empty list |
| degraded | `status: "degraded"` with the reason (a provider fallback, a partial run, missing stored data), plus whatever was found |
| empty | `status: "ready"` with an empty `items` list, which means the analysis ran and found nothing |

The other statuses are `working`, `failed`, `refused`, `forbidden`, `notFound` and
`unavailable`; none of them carries items.

An empty array is never allowed to read as "no shots" when nobody ran shot detection.

**Scenes are not a store.** Shots are `s{n}` only; `t{n}` is a speech unit and `w{n}` a
word. Outline sections are `c{n}`, and no section is labelled "scene" in any answer. There is
no `renderEvent` anchor kind either: declared render events merge into the one `event` kind
and its `e{n}` ids, and `event` is the only kind either event family is published under.

## 8. Public anchor ids

Every anchor the catalogue publishes for a media file has a **namespaced** public id of the
form `kind:{mediaKey}:{localId}`. The media key is the first **16 hex digits** of the media's
analysis digest (or of a SHA-256 of the media token when no digest exists). The namespace is
what makes two media files, and two internal families with the same letter, unambiguous
without renaming anything inside the engine.

| Family | Public id | Example |
|---|---|---|
| detection event (declared render events merged) | `event:{mediaKey}:{id}` | `event:1a2b3c4d5e6f7a8b:e1` |
| shot | `shot:{mediaKey}:{id}` | `shot:1a2b3c4d5e6f7a8b:s3` |
| speech unit | `speech:{mediaKey}:{id}` | `speech:1a2b3c4d5e6f7a8b:t4` |
| word | `word:{mediaKey}:{id}` | `word:1a2b3c4d5e6f7a8b:w17` |
| beat | `beat:{mediaKey}:{id}` | `beat:1a2b3c4d5e6f7a8b:17` |
| downbeat | `downbeat:{mediaKey}:{id}` | `downbeat:1a2b3c4d5e6f7a8b:9` |
| silence span | `silence:{mediaKey}:{id}` | `silence:1a2b3c4d5e6f7a8b:g2` |
| word gap | `gap:{mediaKey}:{id}` | `gap:1a2b3c4d5e6f7a8b:gap:0` |
| region-effect or segmentation track | `region:{mediaKey}:{id}` | `region:1a2b3c4d5e6f7a8b:g2` |
| subject or follow track | `subject:{mediaKey}:{id}` | `subject:1a2b3c4d5e6f7a8b:u3` |
| insert plate region | `insert:{mediaKey}:{id}` | `insert:1a2b3c4d5e6f7a8b:r1` |
| chapter or section boundary | `section:{mediaKey}:{id}` | `section:1a2b3c4d5e6f7a8b:c2` |
| user marker (no media of its own) | `marker:{guid}` | `marker:3f0c…` |

`silence:…:g2` and `region:…:g2` are different anchors even though both point at an internal
`g2`; this resolves the collision in section 3 (C6 and C11) without touching the engine's
internals. The `mediaKey` is always present, so adding a second media never changes an id.
`speech:t{n}` is not published on its own: the speech kind stays `notAnalysed` until the
artifact loader publishes speech units as anchors, and the answer says so rather than
returning an empty list.

**Permanent.** A public id is never renamed once published. If an anchor must go, its id
is **retired**, never reused for a new anchor: a saved edit, a proposal or a change set that
names a retired id answers `unknown_id`, so it can never silently land on the wrong thing.
A write accepts only an id the catalogue publishes for that project; anything else is a typed
refusal before anything is staged.

**Attach and unplaced.** An attached item stores the namespaced id in `Item.Intent.AnchorId`.
A moved anchor carries the item with it (the item keeps its stored id). A lost anchor — the
anchor no enabled clip plays right now — leaves the item where it was and reports it through
`unplacedAnchors: [{itemId, anchorId, reason}]` on the timeline read and every MCP read; the
reason is `anchor_cut_away` when the anchor exists but is not placed, or `unknown_anchor` when
it is not in the catalogue. The editor paints it as **Unplaced** at its place and never moves
it. Re-cutting the anchor back clears the flag on the next read.

## 9. The public API plan

An API key (`rbk_…`) reaches the same lifecycle through `/api/public/v1`, because an MCP
OAuth token is refused on every REST route by design (`McpScopeRoutes.cs:16`). The public
surface is a first-class agent surface, not a second-class mirror.

- **Same rules.** Every timeline route re-checks project access from the key, declares a
  scope (fail-closed, like every public endpoint), goes through `EditTimelineValidator` and
  `baseRevision`, and writes the same audit row. A key's rate limit and daily cap apply.
- **The lifecycle is served.** `Controllers/PublicApi/PublicEditTimelinesController`
  serves create (blank or from a run step result), read with `unplacedAnchors`, edit (a full
  document and its ops, with `baseRevision` and the validator), render, render poll and a
  short-lived output link. The render runs through the one shared `TimelineRenderQueue` and is
  attributed to the calling key (`workflow_executions.api_key_id`). Scopes are
  `timelines.read` and `timelines.write`.
- **What stays MCP-only.** The staged change set (`changeSetId`) is refused on the public
  PATCH, and the anchor catalogue and analysis slices are read through the MCP tools rather
  than a public route. Each MCP tool calls the same server method as the editor, so the two
  surfaces cannot drift.

The tool and route counts on the MCP page change when a tool ships; the count changes land
with the tools, not before.
