# Apps and agents on a timeline

Run a ReelBolt app or agent on a whole timeline, or on a span of it ("add sound effects to 00:12-00:40", "tighten this
section", "grade this scene"), and have the result come back onto the same timeline as one staged change set instead of a new
film. One rendering engine already drives the editor and the workflows; this design adds a timeline as a source and a
timeline as a sink.

Status: the contract, the enum members, the switch and the run-start refusal ship first. The range render and time map
(source) and the change-set step (sink) follow; until then every use of them is refused with a named code.

## Switch

`APPS_ON_TIMELINE_ENABLED` (config key `AppsOnTimeline:Enabled`, default `false`), read by the Inference API and the workflow
engine through one reader (`AppsOnTimeline.IsEnabled`). Unset or unreadable is off.

- Off: the new enum members exist, every route refuses a `TimelineRange` source with `TIMELINE_SOURCE_DISABLED`, the editor
  hides the action, and every other run is byte-identical to a run without this feature.
- On, while the source is not built: a `TimelineRange` source is refused with `TIMELINE_SOURCE_NOT_AVAILABLE`.

## Source: `TimelineRange`

`VideoSourceKind.TimelineRange` (appended; members persist by name):

```json
{"kind":"TimelineRange","timelineId":"<guid>","timelineRevision":3,"timelineInFrame":300,"timelineOutFrame":900}
```

`VideoSourceRef` gains appended, defaulted fields `TimelineId`, `TimelineRevision`, `TimelineInFrame`, `TimelineOutFrame`, so
every stored payload keeps deserializing.

Validation (`VideoSourceRef.Validate`):

- `timelineId` is required and not empty; `ProjectFileId`, `StepOrder`, `StepResultId` and `Role` must not be set.
- `inFrame` and `outFrame` are both set or both absent; neither is negative; `outFrame` is greater than `inFrame` (frames only
  move forward).
- No frames means the whole timeline. A range is `[inFrame, outFrame)` in timeline frames, the same as `TimelineRenderRange`.
- The timeline fields are invalid on any other kind.

### Run start

One place, `RunStartGate`, so Execute, Retry, Resume, the assistant, MCP and the public API all get the same answer:

1. Switch off: `400 TIMELINE_SOURCE_DISABLED`.
2. Timeline missing, deleted or in another project: `404 TIMELINE_NOT_FOUND` (the three are indistinguishable to the caller).
3. `revision` set and not the timeline's current revision: `409 TIMELINE_CHANGED` with `{currentRevision}`.
4. Range empty, backwards or past the end of the timeline: `400 TIMELINE_RANGE_INVALID`.
5. A `timelineRevision` of null is pinned to the current revision, and a source with no frames gets `[0, document length)`.
6. A step config that names a `TimelineRange` but cannot be read unambiguously (it does not parse, or a property repeats
   ignoring case) is refused with `400 TIMELINE_SOURCE_UNREADABLE`; the same check refuses the save, and the held estimate grows
   by the worst-case render, only when the config text itself names `TimelineRange` (by name, escaped or by number). An
   unreadable config that names none is not a timeline matter: it saves and prices exactly as before the switch existed.

The pins are stored on the run, never on the saved workflow: `workflow_executions.run_brief_json` gains an appended field
`timelinePins`, a list of `{"stepOrder":2,"sourceIndex":0,"timelineId":"<guid>","revision":3,"inFrame":300,"outFrame":900}`
(`StoredRunBrief.TimelinePins`; absent means the column is byte-identical to a run without this feature). The execution
snapshot lays each pin onto its own copy of the step's `TimelineRange` source (`TimelineSourceConfig.ApplyPins`) before
anything resolves it, so the engine reads `timelineRevision`, `timelineInFrame` and `timelineOutFrame` from the snapshot's
source config. The credit preflight prices the steps with the pins laid on, and a range with no frames is priced at the
source-length ceiling, never at nothing.

Retry and Resume read the stored pins, lay them on the run's steps for the check, and never re-pin. The engine reads the
pinned revision from the stored edit-timeline snapshots; a missing snapshot fails the step with `TIMELINE_CHANGED`.

### Engine

The range is rendered once per (timeline, revision, range) through the timeline renderer at master quality, reusing the region
cache, and stored under `agentFiles/` (never `outputFiles/`). The render then goes to `VideoAnalyze` as a normal source.

Cache: the step result cache key of a `TimelineRange` source includes `timelineId`, `revision` and the range.

A timeline with screen inserts (an insert clip carrying an insert intent) renders as a range source exactly as `TimelineRender`
renders it: both build the insert context (analyses, media workspace, resolver) through one shared helper, so nothing is refused
for its inserts. Inserts change only the picture, never the time map.

Hash binding: the mezzanine key hashes the timeline, revision, range, renderer version, the resolved inputs and the project's
quarantine state. Beside every mezzanine the renderer writes a manifest (`{hash}.manifest.json`) holding the SHA-256 of the
bytes it produced and the store's version (ETag) of the uploaded object. Reuse needs the manifest and a match: the store's current
version equals the recorded one, or, when the store gives none, the downloaded bytes hash to the recorded SHA-256. Anything else
(no manifest, a different object planted at the key) discards the object and its manifest and renders again.

Quarantine: the quarantine state is part of the key, so a range rendered before a file was quarantined is never asked for again.
The storage retention sweep also deletes every mezzanine and manifest under `agentFiles/timeline-range/` of a project that has a
quarantined file (CSAM or moderation) or the project's quarantine marker, without a mark or grace period, since the engine
renders them again.

### Time map

`VideoAnalyze` records a time map in its artifact so every offered id (`s{n}`, `e{n}`, `g{n}`, `p{n}`) maps back to a timeline
frame, a clip and a source time:

```json
{
  "version": 1,
  "fps": 30,
  "inFrame": 300,
  "outFrame": 900,
  "segments": [
    {"rangeStartFrame":0,"rangeEndFrame":120,"timelineStartFrame":300,"clipId":"<id>","assetRef":"<ref>","sourceStartSec":12.5,"rate":1.0}
  ]
}
```

`clipId` is always the real clip of the timeline document: a stretch of a speed-ramped clip, or of a clip expanded from a
compound or multicam clip, carries the id of the clip the document holds. When the renderer plans the stretch under another
id (a ramp piece, an expanded clip) that id is added as `pieceId`; the field is omitted when it equals `clipId`. A reversed
clip's `sourceStartSec` is the source frame the render shows first (one source frame before the end of its trim). Segments come from the segment planner and the source-frame lookup the renderer already uses. A range frame `f` lies in the
segment where `rangeStartFrame <= f < rangeEndFrame`; its timeline frame is `timelineStartFrame + (f - rangeStartFrame)`.
A time in seconds is mapped to its frame with a tolerance of half a millisecond below a frame boundary, so a time computed as
`frame / fps` or rounded to the millisecond lands on that frame and the clip that starts there.

## Sink: `TimelineChangeSet`

`StepType.TimelineChangeSet` (appended after `ResolveRunTimeline`): a deterministic, non-LLM step that turns the run's decisions
into timeline operations against the pinned revision and stages them as one change set authored by the run
(`author: run:<executionId>`). It never applies anything automatically; the owner reviews the change set through the existing
change-set routes and tools, and accepting it is one undo step.

Until the sink ships the step is declared and refused with `TIMELINE_SINK_NOT_AVAILABLE`; nothing executes it. No customer-facing surface offers it (the step catalog, the assistant and MCP step cards, the public step catalog and schemas, the knowledge-base step cards, the web add-step list); only the enum member and the named refusal exist, for a stored or hand-written config. It is not
shareable on the marketplace, has no change-request capability, is never step-cached and is free (no credits).

### Step config

`TimelineChangeSetStepConfig`:

```json
{"version":1,"source":{"stepOrder":1},"decisions":[{"kind":"StoryKeepSpans","stepOrder":2}],"label":"Sound effects"}
```

- `source.stepOrder`: the `VideoAnalyze` step whose `TimelineRange` source and time map the operations are placed against.
- `decisions`: the earlier steps whose plans are turned into operations, in order.
- `label`: the change set's title in the review panel.

### Operation mapping

Operations use the same builders the MCP timeline tools use. Every operation is mapped from range time to timeline frames
through the time map.

| Plan | Operations |
| --- | --- |
| Story editor keep spans | Keep the listed spans, ripple-remove the gaps inside the range |
| Sound effects plan | Place each sound at its mapped frame on an audio track |
| Motion plan | Add each move to the mapped clip |
| Grade plan | Set the look on the mapped clips or the range |
| Graphics plan | Add each title or graphic at its mapped frame |
| Voice-over lines | Place each line on a voice track at its mapped frame |
| Generated clips | Place each delivered clip on a video track at its mapped frame |

An operation whose frames fall outside `[inFrame, outFrame)` is refused with `CHANGE_OUTSIDE_RANGE`; the change set is staged
with no operation outside the range, or not at all.

## Refusal codes

| Code | Where | Meaning |
| --- | --- | --- |
| `TIMELINE_SOURCE_DISABLED` | run start, engine | The switch is off |
| `TIMELINE_SOURCE_NOT_AVAILABLE` | run start, engine | The switch is on but the source is not built yet |
| `TIMELINE_NOT_FOUND` | run start | Missing, deleted or foreign timeline |
| `TIMELINE_CHANGED` | run start, engine | The pinned revision is no longer current, or its snapshot is gone |
| `TIMELINE_RANGE_INVALID` | run start | Empty, backwards or out-of-bounds range |
| `TIMELINE_SOURCE_UNREADABLE` | run start, save | The config names a timeline source but cannot be read unambiguously |
| `CHANGE_OUTSIDE_RANGE` | sink | An operation lies outside the selected range |
| `TIMELINE_SINK_NOT_AVAILABLE` | sink | The change-set step is declared but not available yet |

## Billing

The range render is compute priced like a timeline render: the source-footage credit arm covers it, and the run-start hold
includes it. `TimelineChangeSet` itself is free. Retry and Resume charge the render again only when the cache misses.

## Linter

`WL035` (sink without timeline source): a `TimelineChangeSet` step in a workflow with no `VideoAnalyze` step reading a
`TimelineRange` source is an error. The rule is specified here and implemented with the sink. The linter already accepts
`TimelineRange` as a source kind.

## Entry points

Editor: select a range, choose "Run an app on this", pick an app whose manifest declares `acceptsTimeline` (derived from having
a `TimelineChangeSet` sink), review the result in the change-set panel. API: execute a workflow with a `TimelineRange` source in
place of the brief's video files. Assistant and MCP: `ExecuteWorkflow` takes a timeline range. All of them go through the same
run-start check.
