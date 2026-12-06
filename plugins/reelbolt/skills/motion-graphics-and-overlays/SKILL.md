---
name: motion-graphics-and-overlays
description: Add a title, a picture overlay, a screen insert, a camera move, a speed ramp, a flash or an effect on an object in ReelBolt over MCP - which of these work today, which are editor-only, and how to choose the right one. Use when asked for graphics, titles, text on screen, a move or zoom, a speed change, a screen recording on a screen, or an effect on a face or a product.
---

# Motion, graphics, overlays and inserts

Five different things people call "graphics". Pick the right one before you call anything:

| The user wants | It is | Over MCP today |
|---|---|---|
| words on screen | a **title** | `AddTitle` (staged) |
| a still they designed | a **graphic asset** | `AddGraphicAsset` (staged); or `DesignGraphic` for a standalone picture |
| a picture or video over the film | a **media overlay** | `SetMediaOverlay` (saved to a compile step) |
| a video or picture inside a phone/laptop screen | a **screen insert** | `PinScreen` (timeline) or `GreenScreenInsert` (workflow) |
| a zoom, push, shake, slow-mo, flash | a **motion cue** | `AddMove`, `AddRamp`, `AddFlash` (staged) |
| follow one subject through a clip | a **follow** | `FollowSubject` (staged) |
| blur/pixelate/spotlight on a face, plate or product | a **region effect** or an **object effect** | `ApplyRegionEffect` (staged) or `ObjectEffect` |

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Titles (works, staged)

1. `ReadTimeline`; pick an anchor moment (`e12`) — a cut, an appear, a hit.
2. `AddTitle` with `text`, `anchor`, optional `kind` (`LowerThird`, `Title`, `Callout`, `Tag`) and
   `hold` (`Short`, `Medium`, `Hold`). Text is cleaned and capped; say why in `reason`.
3. The title is staged; the person accepts it in the editor. It is not in the film yet.

A titles specialist can do more (a plan with several titles, timing and copy). `AskSpecialist`
with `craft: "graphics"` runs one metered turn; call it without `quote` first to see the cost.

## A picture or video over the film (works)

`SetMediaOverlay` saves an overlay onto a workflow's **VideoCompile step**; it starts no run.

- `mediaFileId` (a project picture or video), `workflowId`, `stepOrder` (the compile step), and
  optional `form` (`FullScreen` for a card filling the frame, or `Inset` for a picture-in-picture
  box, the default), `anchor` (a corner), `size` (`Small`/`Medium`/`Large`), `startSec`/`endSec`,
  `opacity`, `cardAudio` (`Keep`/`Mute`), `audio` (`Muted`/`Mixed`) and `audioLevel`
  (`Quiet`/`Balanced`/`Prominent`).
- It writes the compile step's config, not a timeline. Run the workflow to see it.

For a timeline edit, the person adds the overlay in the editor. Over MCP there is no timeline
overlay tool.

## A video or picture inside a screen (works)

On a **timeline**, `PinScreen` puts a project file or a rendered step result onto one tracked
screen of the clip under an item anchor. It is intent-only: the render resolves the screen's corners,
curved mesh, matte and reflections. It works on a curved, reversed or held screen. See
`pin-a-screen` for the full call and what refuses (including a `Step` content reference).

On a **workflow**, `GreenScreenInsert` (`plateFileId`, `content`, optional `fit`
`cover`/`contain`/`stretch`, `name`) creates a workflow from the green-screen insert recipe with the
content pinned into the tracked screens. It saves the workflow and starts no run; the plate must be
a project file. `content` is an object naming the recording, with a required `from`:
`{ "from": "ProjectFile", "projectFileId": "…" }`, `{ "from": "Step", "stepOrder": n }` or
`{ "from": "StepResult", "stepResultId": "…" }` (a workflow has a run behind it, so `Step` is
allowed there; a timeline has none).

## An effect on an object (works, may cost)

`ObjectEffect` (`objectDescription`, `effect`, optional `timelineName`, `fileName`, `strength`,
`everythingExceptObject`) finds an object in a clip on an **editor timeline** by name and puts
`blur`, `pixelate`, `highlight`, `spotlight`, `colorpop` or `outline` on it.

- It queues an object search; the search is paid the first time and free when the same search was
  done before.
- It needs the project's one-time consent to send video frames to the object-detection service.
  Only the person can give that, in the editor. Without it the call is refused.
- The finished effect is added to the timeline when the search completes; it is not a staged
  change set.

## Motion cues and region effects (staged)

- `AddMove`: `move` (`PunchIn`, `PushIn`, `PullOut`, `PanLeft`, `PanRight`, `PanUp`, `PanDown`,
  `Shake`), `anchor`, optional `intensity` (`Subtle`/`Normal`/`Strong`) and `length`
  (`Short`/`Medium`/`Long`).
- `AddRamp`: `span`, `ramp` (`SlowMo`, `SpeedUp`, `FreezeHit`, `RampIn`, `RampOut`), optional
  `intensity` and `length`.
- `AddFlash`: `anchor`, optional `intensity`, `length` and `colour` (`White`/`Warm`/`Cool`).
- `AddGraphicAsset`: `asset`, `anchor`, optional `kind` and `hold` (same words as a title).
- `FollowSubject`: `subject`, the clip analysis track (`r1` for a tracked object or `g1` for a
  segmentation track), and `anchor`, the clip item; the path is written as position/scale keys on
  the clip.
- `ApplyRegionEffect`: `region`, the segmentation track (`g1`), `anchor`, the clip item, and
  `effect` (`blur`, `pixelate`, `highlight`, `spotlight`, `colorpop`, `outline`, `flash`, `glow`).

Anchors, alignment and the difference between a point anchor and a clip anchor are in
`snapping-points`. Every one of these stages into the change set; nothing is in the film until the
set is accepted. A move, ramp or flash needs a re-encode at render; the render does it.

## Improve or slow a video (works)

`EnhanceVideo` (`op`, `engine`, and the op's inputs; name the source with `fileId` or `outputId`)
finishes one video:

- `Upscale` (2x or 4x, or a target height), `Interpolate` (smooth slow motion, 2x/4x/8x locally,
  2x/4x hosted), `Denoise` and `MotionBlur` (local only), `Extend` (generate new picture past the
  border; hosted only).
- `engine: Local` is free and runs on ReelBolt's servers; `engine: Hosted` is paid and needs the
  project's one-time consent, which only the person gives in the editor. A hosted call without it is
  refused; do not retry.
- The result is a new project file; the original is untouched. Start it and watch with
  `run-and-watch`; the person then switches the clip to the new file in the editor.

## The difference that matters

- A **title** is text; a **graphic asset** is a designed still; an **overlay** is a picture or video
  on top; an **insert** is content mapped onto a surface in the picture; a **motion cue** changes
  how the picture moves; a **region effect** changes what one object looks like.
- A staged title, move, ramp, flash, graphic asset, follow, region effect or timeline screen pin
  lives in a change set the person accepts. An overlay or workflow green-screen insert is saved into
  a workflow the person then runs. An object effect lands on the timeline when its search finishes.
  Say which of the three you did.

## Cost

Staging a title, asset, move, ramp, flash, follow, region effect or screen pin is free. A render
that applies them is paid (`render-and-fetch`). `SetMediaOverlay` and `GreenScreenInsert` are free
to save; a green-screen run's processing time is charged when it executes. `ObjectEffect` may be
paid for the search. `AskSpecialist` is paid. A workflow with motion or effects is paid where it
uses AI; price it with `EstimateWorkflowRun`.
