---
name: cut-from-footage
description: Cut a long piece of footage down to its good parts over MCP - read the analysis (words, shots, silences, events, beats, gaps), keep the lines worth keeping, cut by blade and ripple delete, and close or trim silences. Use when asked to shorten a recording, remove mistakes or silence, pick the best takes, or tighten a rough cut.
---

# Cut well from footage

You cut by **what is said and shown**, using the stored analysis. The tools take ids, frames and
the editor's own edit ops; they never ask you to guess a time.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Read the footage

- `ReadTimeline` gives the document view (untrusted text between `<untrusted>` marks) with `i`
  items, `h` shots, `l` spoken lines, `e` moments and `x` sound files, plus `Facts available`.
  A window (`fromFrame`/`toFrame`, or `fromSec`/`toSec`) adds the record and source frames of the
  items inside it.
- `GetMediaAnalysis` (`mediaRef` = `file:{guid}` or `step_result:{guid}`, `kind` = `shots`,
  `silences`, `motion`, `events`, `beats` or `gaps`, optional `fromSec`/`toSec`, `cursor`/`limit`
  up to 200) reads one stored analysis kind. `ReadProjectTranscript` (`mediaRef`, `fromSec`,
  `toSec` required, `cursor`/`limit`) reads words with their own `startSec`, `endSec`,
  `estimated` and `confidence`.
- **Read the status** on every analysis answer: `ready`, `notAnalysed`, `degraded`, `working`,
  `failed`, `refused`, `forbidden`, `notFound`, `unavailable`. `notAnalysed` is not "nothing
  there": the answer carries a `nextStep` (what to run and its cost). An empty `items` under
  `ready` genuinely means nothing was found.

If the facts are none, ask the person to analyse the file (the editor, or a `VideoAnalyze`), then
read again. Do not cut on what you cannot see or hear.

## Choose the cut

### By what is said (keep lines)

1. `ReadTimeline`; skim the `l` lines and `h` shots. Note the strongest opening, the lines that
   carry the story, and the mistakes or repeats.
2. Work in sentences. Keep a line if it advances the story; drop filler, false starts, repeats and
   anything that repeats a kept line.
3. `KeepSpans` with the line ids to keep, comma-separated (`l3,l4,l7`). It keeps only those lines of
   each clip; the rest of those clips is cut. All the ids may belong to different clips in one call.
4. Remove whole items that do not belong with `RemoveSpan` (an item id, `i6`).
5. Check with `CheckTimeline` and accept the set (see `edit-timeline`).

### By time and spans (the editor's ops)

For cuts that are not line-shaped — a range, a blade on a frame, a silence — use
`ApplyTimelineOps` with the editor's own op objects and `baseRevision`:

- `blade`: `{type:"blade", itemId, atFrame, newItemId}` splits a clip at a frame; the right half
  takes `newItemId`.
- `extract`: `{type:"extract", itemId}` ripple-deletes an item and closes only what it was adjacent
  to; `lift`: `{type:"lift", itemId}` removes it and leaves the gap.
- `trim`: `{type:"trim", itemId, edge:"in"|"out", mode:"ripple"|"roll"|"slip"|"slide",
  deltaFrames}`; `deltaFrames` is a request and is clamped, so read the result.
- `deleteGap`: `{type:"deleteGap", trackId, atFrame}` removes the gap containing that frame and
  shifts later items left; `closeGaps`: `{type:"closeGaps", trackId}` removes every interior gap on
  a track.
- `move`: `{type:"move", itemId, toTrackId, toRecordIn}`.

At most 200 ops per call, applied atomically: one unknown op or validator violation refuses the
whole batch and writes nothing. The batch waits in a change set for the person to accept; one op
batch per set (`CHANGE_SET_HAS_OPS` if one is already open). See `edit-timeline` for the full
catalogue and the undo.

### Silences and gaps

`GetMediaAnalysis` with `kind: "silences"` lists the measured silences; `kind: "gaps"` lists the
transcript's spacing. `kind: "beats"` gives the beat grid (and its downbeats).

`ApplySilenceTrim` is the planner the editor's silence control uses, as one call:

- `baseRevision`: the revision you read; a different one is refused with the current one.
- `policy`: `mode` `Remove` (ripple the picture), `Cap` (shorten a gap to `maxGapMs`), `Pad` (keep
  `padMs` either side of speech and remove the middle) or `Mute` (silence the sound in place, no
  picture ripple); `minSilenceMs` (default 300), `padMs`, `maxGapMs`, `sides` `Both`/`Before`/`After`.
- `scope`: optional `{ mediaRefs: ["file:{guid}" or a file alias like f1] }`; omit for every source.

It stages the whole trim as **one** change set and answers the gaps considered and touched, the
seconds removed or muted, every gap left alone with a reason, and `revision` (`landsAtRevision` is
what `ApplyTimelineChanges` will land). More than 20,000 gaps on one source or 50,000 across the
request is refused with `TOO_MANY_GAPS`; accept the set with `ApplyTimelineChanges`. A pending set
that already holds changes answers `CHANGE_SET_HAS_CHANGES`.

For finer control, the editor's own ops are available in `ApplyTimelineOps`: `deleteGap`
(`trackId` + a frame inside the gap), `closeGaps` (`trackId`) and `trim`.

## What a good cut looks like

- **Every kept sentence is whole.** A line ends at a pause or punctuation.
- **Leave a breath.** The ops close only what you ask them to; do not butt every line together.
- **Open strong, close clean.** Keep the best first line and a real ending.
- **Drop repeats, not variety.**
- **Respect the story.** Shots `h` and moments `e` tell you what is on screen.

## Cost and review

The analysis reads are free. The transcript run is billed per audio minute and is named by the
`nextStep`; start it from the editor or a workflow, not from the read. Staging and applying ops are
free; the render is paid (`render-and-fetch`). Nothing is in the film until the set is accepted.

## Limits

200 actions per change set and 200 ops per call; one op batch per set; 60 writes and 600 reads per
minute per person per project. An id that is not offered answers `unknown_id`; read again.
