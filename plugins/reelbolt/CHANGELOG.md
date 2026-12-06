# Changelog

## 0.10.0

### Added

- **`reelbolt-cli` skill.** Maps what the `reelbolt` command line covers (projects, files, timelines,
  workflows, runs, outputs, webhooks) and what stays on the MCP tools. With no hook line it starts
  with `reelbolt doctor --json` and follows its `compatible` field. Sign-in should include the scope
  `docs.read`; `doctor` does not check scopes, `reelbolt auth status` shows them.
- **SessionStart probe.** `bin/reelbolt-probe.mjs` runs `reelbolt doctor --json` with a two-second
  timeout, always exits 0, and tells the session whether to use the CLI or the MCP tools. The MCP
  server stays connected as the fallback.

## 0.9.1

What changed for a customer or their agent since 0.9.0.

### Added

- **Silence trim on a timeline.** `ApplySilenceTrim` runs the same planner as the editor's silence
  control as one call: `Remove` ripples the picture, `Cap` shortens a long gap, `Pad` keeps air
  either side of speech, and `Mute` silences the sound in place without moving the picture. It names
  the gaps it considers and touches, the seconds removed or muted, and every gap it leaves with a
  reason; the whole trim is one change set to accept.

### Changed

- **Which renderer made the film.** A run's page says "This run used the previous renderer because …"
  with one plain reason (a branch shape the new renderer cannot follow, a promo missing its
  scriptwriter or author, an editing room with no video compile, media cleaned or enhanced beside the
  film, an uncovered recipe, or the new renderer not in use when the run started). The MCP run
  detail does not carry the renderer; the skill says to relay the sentence, never invent one.
- **A narration gap is our side.** A whole-sources compile with a voice-over lays each spoken line
  at its own output second from its project file. If a line's recording did not reach the film, the
  run stops by name (`NARRATION_LINE_NOT_PLACED` or `NARRATION_LINE_HAS_NO_FILE`) and the message
  says nothing the customer changed needs fixing; the step is refunded and the run is simply made
  again. The generic "remove or change that part" advice no longer appears for a narration gap.
- **`cut-from-footage`, `edit-timeline`, `voice-and-dubbing`, `inspect-run`, `what-it-costs` and
  `when-something-refuses`** follow the silence-trim tool, the narration refusal sentences and the
  renderer note. The inventory is the counted 132-tool catalogue (101 base + 31 timeline).

## 0.9.0

The whole timeline lifecycle is now over MCP: create, read, stage, accept or reject, undo with the
editor's own edit ops, attach to anchors, pin a screen, render and fetch. Three new skills cover the
parts an agent could not do before.

### Added

- **`render-and-fetch`** — `RenderTimeline` at the revision you read, `GetTimelineRender`, the
  short-lived download link, and the fact that no storage key ever comes back.
- **`snapping-points`** — the analysis reads (`GetMediaAnalysis`, `ReadProjectTranscript`) and the
  anchor catalogue (words, silences, shots, events, beats, gaps); attach by anchor id; a re-cut
  that moves the anchor carries the item, an anchor cut away leaves it flagged in
  `unplacedAnchors`.
- **`pin-a-screen`** — `PinScreen` as intent only, regions from the clip's analysis, curved,
  reversed and held screens, and a `Step` content reference refused because a timeline has no run
  behind it.

### Changed

- **`edit-timeline`** now covers the whole loop: verify with `CheckTimeline` and the
  `ListTimelineChanges` diff, accept with `ApplyTimelineChanges`, reject with
  `RejectTimelineChanges`, and apply the editor's closed 34-op catalogue with `ApplyTimelineOps`,
  including `undo: true` for an accepted batch. One op batch per change set.
- **`cut-from-footage`** reads the analysis kinds and cuts with the editor's ops (`blade`,
  `extract`, `lift`, `trim`, `deleteGap`, `closeGaps`), not only spoken lines.
- **`motion-graphics-and-overlays`** and **`music-and-sound`** now document the sixteen staging
  tools that work today (music, graphic assets, moves, ramps, flashes, follow, region effects,
  screen pins).
- **`captions-and-subtitles`** renders the captions a timeline has (`burnIn`, `sidecar`, `both`)
  and reads timed words with `ReadProjectTranscript`.
- **`when-something-refuses`**, **`what-it-costs`**, **`start-here`**, the README and the inventory
  follow the 30-tool timeline family and the 131-tool MCP catalogue.

## 0.8.0

The plugin becomes a full editing companion: task-shaped skills for the jobs people actually ask
for, written against the tools the server publishes today.

### Added

- **`start-here`** — the entry point: what a project, timeline, run and output are, your first
  calls, which skill to read next, and what is not available over MCP yet.
- **`edit-timeline`** — create a blank timeline or one from a run (`CreateEditTimeline`,
  `CreateEditTimelineFromRun`), read it and stage changes on it; the exact read and write tools;
  what is stageable today and what answers `not_stageable_yet`; checking and undoing your own
  staging; the action and rate limits.
- **`cut-from-footage`** — cut a recording down using the analysis (spoken lines, shots, quiet
  gaps, moments), keep whole lines, remove whole items, and what a good cut looks like.
- **`captions-and-subtitles`** — burn-in, sidecar SRT/VTT and translated subtitles through the
  `languages` recipe; what the transcript does and does not give you.
- **`voice-and-dubbing`** — voices, the library, pronunciation, dubbing, and redoing one spoken line
  with a change request; the consent rule for cloned voices.
- **`music-and-sound`** — the free sound library, placing a sound on a moment, music and a planned
  mix through a recipe, and audio cleanup (local free, hosted blocked over MCP).
- **`motion-graphics-and-overlays`** — titles, picture overlays, screen inserts, object effects, and
  the motion and region tools that are editor-only today.
- **`avatars-and-objects`** — making objects, not people; the object statement; library import;
  clips with avatars; media consent.
- **`pictures`** — the picture and thumbnail editor: layers, canvas, the paid AI picture tools and
  designed graphics.
- **`outputs-and-publishing`** — output links, keeping a render, shapes and resolutions, post text,
  social reads, and the publishing actions that stay in the app.
- **`what-it-costs`** — free versus paid tools, pricing a run, holds and refunds, rate and call
  limits.
- **`when-something-refuses`** — the refusal codes an MCP call returns and the fix for each.

### Changed

- **`design-system`** now covers the product profile, the extra brand fields and the workspace brand
  library boundary.
- **`inspect-run`** now covers the free video-event reads.
- **`consent-and-budget`** now covers per-call media permission for avatars and picture subjects.
- **`author-workflow`** names the current gallery recipes.
- The README lists every skill and the full tool set, and documents the timeline tools.

## 0.7.0

- Run watcher, browser sign-in, recipes, runs, design system and the consent and budget rules.

## 0.5.0

- First published marketplace entry.
