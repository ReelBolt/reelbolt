---
name: pin-a-screen
description: Put a picture or a video onto a tracked screen in a ReelBolt timeline - pin content into a region the footage analysis found, intent-only, so a curved, reversed or held screen stays correct at render. Use when asked to replace, fill or insert content on a phone, laptop, TV or other screen in a clip.
---

# Pin a screen

`PinScreen` puts content onto one tracked screen inside a clip: a phone, a laptop, a TV. It
writes **intent only** — which screen takes which content, and how — and the engine resolves the
screen's corners, curved mesh, matte and reflections when it renders. A curved screen stays curved;
a reversed or held clip still resolves the right screen.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Prerequisites

1. The clip must play a project file or a rendered step result, and it must have a **video analysis
   that found the screens**. The analysis lists them as `r1`, `r2`… in the editor's analysis panel.
   If the answer is `no_analysis`, run the analysis for that clip first (the editor, or a
   `VideoAnalyze` with `detectInsertRegions`); then read again.
2. `ReadTimeline` gives the clip's item id (`i3`). `PinScreen`'s `anchor` is that **item**, not a
   point in the film.

## The call

`PinScreen` (`region`, `anchor`, `content`, and optional words):

| Argument | Values |
|---|---|
| `region` | the tracked screen id from the clip's analysis, `r1` |
| `anchor` | the clip item id, `i3` |
| `content` | the content that fills the screen: a project file (`f2`, or `ProjectFile:{guid}`) or a rendered step result (`StepResult:{guid}`, or the item id of a clip that plays one) |
| `surface` | `auto`, `flat`, `mesh` (omit for auto) |
| `matte` | `inherit`, `none` (omit for inherit) |
| `reflections` | `inherit`, `none` (omit for inherit) |
| `fit` | `auto`, `contain`, `cover`, `stretch` (omit for the compile's own fit) |
| `overscan` | 0..0.1, default 0.02 |
| `sourceIndex` | the analysed source index the region belongs to; omit to accept any |
| `minConfidence` | 0..1, default 0.5 |
| `maxMeshCells` | 1..64, default 24 |
| `meshTolerancePx` | 0.05..8, default 0.6 |
| `minCurvature` | 0 or more, default 0.01 |
| `reason` | why |

It stages into the change set like every timeline write and answers `{ok, applied, dropped,
revision}`.

**A `Step` content reference is refused.** A timeline has no workflow run behind it, so a step's
output cannot be named directly: the answer is `step_content`. Use the step's rendered file (save it
as a project file, or use the item of a clip that plays it) instead.

## What refuses

- `id_required`, `invalid_argument`: a required id or a word is missing or outside its set.
- `no_analysis`: the clip has no video analysis yet; run one that detects screens.
- `unknown_region`, `region_outside_clip`: that `r` id is not in this clip's analysis, or it
  belongs to another clip's window; use one this clip lists.
- `not_a_clip`, `not_analysed_media`, `unknown_media`: the anchor is not a clip, or it does not play
  analysable media.
- `analysis_unavailable`: the analysis could not be read right now; try again.
- `step_content`: a `Step` content reference; use a file or a rendered result.
- `unknown_id`: a file, item or clip id that is not offered. (A bad subject or segmentation track
  on `FollowSubject`/`ApplyRegionEffect` answers `unknown_track`; see `motion-graphics-and-overlays`.)

## Cost and review

Staging the pin is free. The render that resolves the screen is paid (see `render-and-fetch`). The
pin waits in the change set for the person to accept; show them which screen and which content
before you call it. See `edit-timeline` for the accept/reject path.
