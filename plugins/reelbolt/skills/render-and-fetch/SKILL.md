---
name: render-and-fetch
description: Render a ReelBolt timeline and fetch the finished film over MCP - start the render at the revision you read, poll it, and hand the person a short-lived download link. Use when asked to render, export, download or deliver a timeline, or to check whether a render is done.
---

# Render and fetch a timeline

Rendering is why the timeline exists. `RenderTimeline` starts one server-side render of the revision
you read; `GetTimelineRender` polls it and, when it is done, returns a download link.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Before you render

1. `ReadTimeline` (and `CheckTimeline` if you have staged changes): note `revision`.
2. **Only accepted changes are in the render.** A staged change set is not part of the document
   until `ApplyTimelineChanges` accepts it. If the person wants their staged edits in the film, apply
   the set first (see `edit-timeline`), or render the last accepted revision.
3. Confirm the shape, the captions and the deliverable with the person.

## Start it

`RenderTimeline`:

| Argument | Values |
|---|---|
| `baseRevision` | **required**: the revision you read. A different revision is refused with the current one and nothing starts. |
| `preset` | `hd1080p16x9` (default), `uhd4k16x9`, `vertical9x16`, `square1x1`, `portrait4x5`, `master`, `audioOnly` |
| `captions` | `none`, `burnIn` (default), `sidecar`, `both` |
| `range` | optional `{inFrame, outFrame}`; omit for the whole timeline |

It checks the plan's output-resolution cap and the credit preflight before anything is written,
then queues one hidden render run. It answers `{ok, executionId}`. This is an explicit render, so
no separate engine switch is needed.

Refusals before anything starts:

- `PLAN_NOT_ENTITLED` (feature `resolution`): the chosen preset is above the plan's short side.
  Offer a lower preset.
- `INSUFFICIENT_CREDITS`: the hold is bigger than the balance; relay the message. Do not retry.
- a `429` `CONCURRENCY_LIMIT_REACHED` when the plan's concurrency limit is reached: the answer asks
  you to wait for one run to finish or upgrade the plan, not a duration. Do not retry in a loop.
- a stale `baseRevision`: the answer names the current revision; re-read and ask again.

## Poll it

`GetTimelineRender` with the `executionId` `RenderTimeline` answered. It returns:

- `state` (the run's status);
- when done: `outputFileId`, `durationSec`, `sizeBytes`, `downloadUrl`, `expiresAt`;
- on failure: `failureCode` and `message`.

The `downloadUrl` is a **short-lived link** (about 15 minutes). Hand it to the person; do not store
it. The answer **never carries a storage key, bucket or URL to the object store**; only the
capability link. A render of a timeline under an output hold is not listed.

Poll between other work, not in a tight loop. If the run takes minutes, wait with the person
watching rather than repeating the call.

## Report it

Say the deliverable (preset, captions), the duration and size, and the link with when it expires.
If it failed, give the `failureCode` and `message` verbatim; do not guess a cause. If the link
expired, ask for a fresh `GetTimelineRender`.

## What it costs

A render is a paid run: encode time is metered and the credit preflight holds before it starts.
Over MCP there is **no pre-spend estimate tool** for a timeline render; the editor's Render dialog
shows the estimate, and the 402 carries the required figure. `GetCreditBalance` before a large
one. `GetTimelineRender` and the analysis reads are free.

## What is not available here

Live collaboration and team steering stay in the app. Everything else on the render path works over
MCP.
