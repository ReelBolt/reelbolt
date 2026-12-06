---
title: Edit timelines
sidebar_position: 4.6
description: Create an edit timeline, read and change it, render it, and fetch the finished film with your API key.
---

# Edit timelines

Use the timeline routes to do what you do in the editor from your own script: create an edit,
make changes, render it and download the film. Every route uses the same rules as the dashboard
— the same validation, the same revision check and the same credits.

The routes need a key with the **timelines.read** and **timelines.write** scopes. Reading needs
`timelines.read`; creating, changing and rendering need `timelines.write`. See
[API keys](./keys.md) for how to create a key and choose scopes.

All routes sit under your API base URL:

```text
https://<your ReelBolt address>/api/public/v1/projects/{projectId}/timelines
```

## Create a timeline

Send a name to start from an empty timeline, or a `stepResultId` to copy a finished run's
timeline:

```bash
curl -X POST "$REELBOLT/projects/$PROJECT_ID/timelines" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Idempotency-Key: 9c1e-1" \
  -H "Content-Type: application/json" \
  -d '{"name": "Launch cut"}'
```

The answer is `201` with the new timeline's `id`, its first `revision` and the `document`. When
you create from a run and some items cannot be placed, the answer lists them in `unplacedItems`,
each with the `track`, `itemId`, `label` and `reason`. Send an `Idempotency-Key` header so a retry
does not create a second timeline.

## Read a timeline

```bash
curl "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

The answer carries the `document`, its `revision`, `canEdit` and `unplacedAnchors`. An item whose
anchor was cut away is listed in `unplacedAnchors`:

```json
{
  "unplacedAnchors": [
    { "itemId": "3f0c...", "anchorId": "shot:1a2b3c4d5e6f7a8b:s3", "reason": "anchor_cut_away" }
  ]
}
```

The item stays where you put it and is never moved. When the anchor is back in the cut, the entry
disappears on the next read.

## Change a timeline

Send the revision your edit was made from, the full document and the operations:

```bash
curl -X PATCH "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '{
    "baseRevision": 7,
    "document": { "schemaVersion": 2, "tracks": [] },
    "ops": [{ "type": "blade", "itemId": "3f0c...", "atFrame": 240, "newItemId": "8a2e..." }]
  }'
```

If the timeline has moved on since the revision you sent, the answer is `409` and
`error.currentRevision` tells you the revision to base the next edit on. If the document breaks a
rule, the answer is `400 invalid_document` and every `{path, message}` names what to fix. The
answer to a successful change is the new revision and document.

## Render the film

```bash
curl -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/render" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '{ "preset": "Hd1080p16x9", "outputFileName": "launch.mp4" }'
```

The answer is `202` with an `executionId`. The render is planned and its credits are held before
it starts, like a dashboard render. Poll it:

```bash
curl "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/renders/$EXECUTION_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

`status` says how it is going; `sizeBytes` and `durationSec` are filled in as they are known. When
the film is ready, ask for a download link:

```bash
curl -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/renders/$EXECUTION_ID/output/link" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

The link is short-lived:

```json
{ "url": "https://…", "expiresAt": "2026-11-02T10:15:00Z" }
```

Ask for a fresh link when the old one expires. The poll answers `202` while the render is not
ready yet (a moderation verdict still pending, for example); a blocked output answers `422` with a
code, and an output held by the project's content hold is refused through the output gate with its
own status. These routes never return a storage key or a storage URL: the link is the only
short-lived, key-free URL, while the poll names the `stepResultId` and the project's own file and
output routes reach the same bytes through the caller's View access.

## Scope, plan and limits

- `timelines.read` reads a timeline and polls a render; `timelines.write` creates, changes and
  renders one.
- The timeline must be in a project your key can reach. Another project answers `404`, as if it
  did not exist.
- A read-only plan can read but not create, change or render.
- Rendering uses the same credits and caps as the dashboard. See
  [Limits and credits](./limits-and-credits.md).
- Errors use the codes in [Errors](./errors.md).

The same `POST` and `PATCH` routes are idempotent when you send an `Idempotency-Key`, so a
retried create does not make a second timeline.
