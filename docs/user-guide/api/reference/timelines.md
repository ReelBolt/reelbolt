---
title: "Timelines"
sidebar_position: 22
description: "Every timelines operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Timelines

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## timelines.changes.apply

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/apply`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) | nullable |
| `changeSetId` | string (uuid) | nullable |
| `changeSetSeen` | integer (int32) | nullable |

```json
{
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "baseRevision": 1,
  "changeSetSeen": 1
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/changes/apply" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.changes.list

`GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |
| `sinceRevision` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/changes" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `changes` | array of PublicChangeEntryView | nullable |
| `changes[].actions` | array of string | nullable |
| `changes[].author` | string | nullable |
| `changes[].revision` | integer (int32) |  |
| `diff` | PublicRevisionDiffView |  |
| `diff.added` | array of PublicDiffEntryView | nullable |
| `diff.added[].fields` | array of string | nullable |
| `diff.added[].id` | string | nullable |
| `diff.added[].item` | string | nullable |
| `diff.added[].kind` | string | nullable |
| `diff.added[].track` | string | nullable |
| `diff.changed` | array of PublicDiffEntryView | nullable |
| `diff.changed[].fields` | array of string | nullable |
| `diff.changed[].id` | string | nullable |
| `diff.changed[].item` | string | nullable |
| `diff.changed[].kind` | string | nullable |
| `diff.changed[].track` | string | nullable |
| `diff.fromRevision` | integer (int32) |  |
| `diff.removed` | array of PublicDiffEntryView | nullable |
| `diff.removed[].fields` | array of string | nullable |
| `diff.removed[].id` | string | nullable |
| `diff.removed[].item` | string | nullable |
| `diff.removed[].kind` | string | nullable |
| `diff.removed[].track` | string | nullable |
| `diff.toRevision` | integer (int32) |  |
| `pending` | array of PublicPendingChangeView | nullable |
| `pending[].change` | string | nullable |
| `pending[].items` | array of string | nullable |
| `revision` | integer (int32) |  |
| `unplacedAnchors` | array of PublicUnplacedAnchorView | nullable |
| `unplacedAnchors[].anchorId` | string | nullable |
| `unplacedAnchors[].itemId` | string | nullable |
| `unplacedAnchors[].reason` | string | nullable |

```json
{
  "revision": 1,
  "changes": [
    {
      "revision": 1,
      "author": "example",
      "actions": [
        "example"
      ]
    }
  ],
  "diff": {
    "fromRevision": 1,
    "toRevision": 1,
    "added": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "track": "example",
        "item": "example",
        "kind": "example",
        "fields": [
          "example"
        ]
      }
    ],
    "removed": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "track": "example",
        "item": "example",
        "kind": "example",
        "fields": [
          "example"
        ]
      }
    ],
    "changed": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "track": "example",
        "item": "example",
        "kind": "example",
        "fields": [
          "example"
        ]
      }
    ]
  },
  "unplacedAnchors": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "anchorId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "reason": "example"
    }
  ],
  "pending": [
    {
      "change": "example",
      "items": [
        "example"
      ]
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.changes.reject

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/changes/reject`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `changeSetId` | string (uuid) | nullable |

```json
{
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/changes/reject" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `already` | boolean |  |
| `changeSetId` | string | nullable |
| `state` | string | nullable |

```json
{
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "state": "example",
  "already": true
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.check

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/check`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/check" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `items` | integer (int32) |  |
| `lanes` | map of integer (int32) | nullable |
| `pending` | array of PublicPendingChangeView | nullable |
| `pending[].change` | string | nullable |
| `pending[].items` | array of string | nullable |
| `pendingOverlaps` | array of string | nullable |
| `revision` | integer (int32) |  |
| `stagedItems` | integer (int32) | nullable |
| `writable` | array of string | nullable |

```json
{
  "revision": 1,
  "items": 1,
  "lanes": {
    "key": 1
  },
  "writable": [
    "example"
  ],
  "stagedItems": 1,
  "pending": [
    {
      "change": "example",
      "items": [
        "example"
      ]
    }
  ],
  "pendingOverlaps": [
    "example"
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.create

`POST /api/public/v1/projects/{projectId}/timelines`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `settings` | EditTimelineSettings |  |
| `settings.aspectPolicy` | string: "fit", "fill", "stretch" |  |
| `settings.height` | integer (int32) |  |
| `settings.pixelAspect` | Rational |  |
| `settings.pixelAspect.den` | integer (int32) |  |
| `settings.pixelAspect.num` | integer (int32) |  |
| `settings.program` | ProgramIntent |  |
| `settings.program.audioLayout` | string | nullable |
| `settings.program.duckDepth` | string | nullable |
| `settings.program.duckRamp` | string | nullable |
| `settings.program.fades` | ProgramFades |  |
| `settings.program.grade` | ProgramGrade |  |
| `settings.program.loudness` | string | nullable |
| `settings.program.seamAudio` | string | nullable |
| `settings.program.transition` | string | nullable |
| `settings.program.transitionFrames` | integer (int32) | nullable |
| `settings.program.voiceOverMode` | string | nullable |
| `settings.rate` | Rational |  |
| `settings.rate.den` | integer (int32) |  |
| `settings.rate.num` | integer (int32) |  |
| `settings.sampleRate` | integer (int32) |  |
| `settings.startTimecodeFrames` | integer (int64) |  |
| `settings.width` | integer (int32) |  |
| `stepResultId` | string (uuid) | nullable |

```json
{
  "name": "Example",
  "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "settings": {
    "width": 1,
    "height": 1,
    "rate": {
      "num": 1,
      "den": 1
    },
    "sampleRate": 1,
    "pixelAspect": {
      "num": 1,
      "den": 1
    },
    "aspectPolicy": "fit",
    "startTimecodeFrames": 1,
    "program": {
      "audioLayout": "example",
      "fades": {
        "videoInMs": 1.5,
        "videoOutMs": 1.5,
        "audioInMs": 1.5,
        "audioOutMs": 1.5,
        "color": "example"
      },
      "grade": {
        "look": "example",
        "strength": "example",
        "shadowTone": "example",
        "highlightTone": "example"
      },
      "voiceOverMode": "example",
      "duckDepth": "example",
      "duckRamp": "example",
      "transitionFrames": 1,
      "seamAudio": "example",
      "loudness": "example",
      "transition": "example"
    }
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `ambiguous` | array of EditTimelineAmbiguousMedia | nullable |
| `ambiguous[].candidates` | array of EditTimelineMediaCandidate | nullable |
| `ambiguous[].candidates[].durationSec` | number (double) | nullable |
| `ambiguous[].candidates[].fileId` | string (uuid) |  |
| `ambiguous[].candidates[].name` | string | nullable |
| `ambiguous[].candidates[].sizeBytes` | integer (int64) |  |
| `ambiguous[].name` | string | nullable |
| `canEdit` | boolean | nullable |
| `createdAt` | string (date-time) |  |
| `document` | EditTimeline |  |
| `document.annotations` | array of EditAnnotation | nullable |
| `document.annotations[].anchor` | AnnotationAnchor |  |
| `document.annotations[].byRole` | string | nullable |
| `document.annotations[].id` | string (uuid) |  |
| `document.annotations[].kind` | string | nullable |
| `document.annotations[].text` | string | nullable |
| `document.buses` | array of AudioBus | nullable |
| `document.buses[].denoise` | AudioDenoise |  |
| `document.buses[].dynamics` | AudioDynamics |  |
| `document.buses[].eq` | TrackEq |  |
| `document.buses[].gainDb` | DoubleKeyframed |  |
| `document.buses[].id` | string (uuid) |  |
| `document.buses[].leveler` | AudioLeveler |  |
| `document.buses[].name` | string | nullable |
| `document.buses[].outputBusId` | string (uuid) | nullable |
| `document.buses[].pan` | number (double) |  |
| `document.colorGroups` | array of ColorGroup | nullable |
| `document.colorGroups[].clipIds` | array of string (uuid) | nullable |
| `document.colorGroups[].grade` | GradeStack |  |
| `document.colorGroups[].id` | string (uuid) |  |
| `document.colorGroups[].lookGroupId` | string | nullable |
| `document.colorGroups[].name` | string | nullable |
| `document.id` | string (uuid) |  |
| `document.inOut` | EditRange |  |
| `document.inOut.inFrame` | integer (int64) |  |
| `document.inOut.outFrame` | integer (int64) |  |
| `document.markers` | array of Marker | nullable |
| `document.markers[].color` | string | nullable |
| `document.markers[].durationFrames` | integer (int64) | nullable |
| `document.markers[].frame` | integer (int64) |  |
| `document.markers[].id` | string (uuid) |  |
| `document.markers[].name` | string | nullable |
| `document.markers[].note` | string | nullable |
| `document.name` | string | nullable |
| `document.projectId` | string (uuid) |  |
| `document.schemaVersion` | integer (int32) |  |
| `document.seed` | EditTimelineSeed |  |
| `document.seed.executionId` | string (uuid) |  |
| `document.seed.version` | integer (int32) |  |
| `document.seed.warning` | string | nullable |
| `document.sequences` | array of EditSequence | nullable |
| `document.sequences[].id` | string (uuid) |  |
| `document.sequences[].name` | string | nullable |
| `document.sequences[].tracks` | array of Track | nullable |
| `document.settings` | EditTimelineSettings |  |
| `document.settings.aspectPolicy` | string: "fit", "fill", "stretch" |  |
| `document.settings.height` | integer (int32) |  |
| `document.settings.pixelAspect` | Rational |  |
| `document.settings.program` | ProgramIntent |  |
| `document.settings.rate` | Rational |  |
| `document.settings.sampleRate` | integer (int32) |  |
| `document.settings.startTimecodeFrames` | integer (int64) |  |
| `document.settings.width` | integer (int32) |  |
| `document.tracks` | array of Track | nullable |
| `document.tracks[].busId` | string (uuid) | nullable |
| `document.tracks[].color` | string | nullable |
| `document.tracks[].denoise` | AudioDenoise |  |
| `document.tracks[].duck` | DoubleKeyframed |  |
| `document.tracks[].dynamics` | AudioDynamics |  |
| `document.tracks[].enabled` | boolean |  |
| `document.tracks[].eq` | TrackEq |  |
| `document.tracks[].gainDb` | DoubleKeyframed |  |
| `document.tracks[].height` | number (double) |  |
| `document.tracks[].id` | string (uuid) |  |
| `document.tracks[].items` | array of Item | nullable |
| `document.tracks[].kind` | string: "video", "audio" |  |
| `document.tracks[].leveler` | AudioLeveler |  |
| `document.tracks[].locked` | boolean |  |
| `document.tracks[].mute` | boolean |  |
| `document.tracks[].mutedSpans` | array of MutedSpan | nullable |
| `document.tracks[].name` | string | nullable |
| `document.tracks[].pan` | number (double) |  |
| `document.tracks[].solo` | boolean |  |
| `id` | string (uuid) |  |
| `matched` | array of EditTimelineMatchedMedia | nullable |
| `matched[].fileId` | string (uuid) | nullable |
| `matched[].how` | string | nullable |
| `matched[].name` | string | nullable |
| `matched[].stepResultId` | string (uuid) | nullable |
| `name` | string | nullable |
| `offline` | array of EditTimelineOfflineClip | nullable |
| `offline[].itemId` | string (uuid) |  |
| `offline[].message` | string | nullable |
| `offline[].name` | string | nullable |
| `offline[].reason` | string | nullable |
| `projectId` | string (uuid) |  |
| `revision` | integer (int32) |  |
| `seedStepResultId` | string (uuid) | nullable |
| `seedWarning` | string | nullable |
| `sourceRevision` | integer (int32) | nullable |
| `sourceVersion` | string | nullable |
| `unplacedAnchors` | array of UnplacedAnchorResponse | nullable |
| `unplacedAnchors[].anchorId` | string | nullable |
| `unplacedAnchors[].itemId` | string (uuid) |  |
| `unplacedAnchors[].reason` | string | nullable |
| `unplacedItems` | array of UnplacedTimelineItemResponse | nullable |
| `unplacedItems[].itemId` | string | nullable |
| `unplacedItems[].label` | string | nullable |
| `unplacedItems[].reason` | string | nullable |
| `unplacedItems[].track` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "revision": 1,
  "document": {
    "schemaVersion": 1,
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "settings": {
      "width": 1,
      "height": 1,
      "rate": {
        "num": 1,
        "den": 1
      },
      "sampleRate": 1,
      "pixelAspect": {
        "num": 1,
        "den": 1
      },
      "aspectPolicy": "fit",
      "startTimecodeFrames": 1,
      "program": {
        "audioLayout": "example",
        "fades": {
          "videoInMs": 1.5,
          "videoOutMs": 1.5,
          "audioInMs": 1.5,
          "audioOutMs": 1.5,
          "color": "example"
        },
        "grade": {
          "look": "example",
          "strength": "example",
          "shadowTone": "example",
          "highlightTone": "example"
        },
        "voiceOverMode": "example",
        "duckDepth": "example",
        "duckRamp": "example",
        "transitionFrames": 1,
        "seamAudio": "example",
        "loudness": "example",
        "transition": "example"
      }
    },
    "tracks": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "video",
        "name": "Example",
        "color": "example",
        "height": 1.5,
        "locked": true,
        "enabled": true,
        "mute": true,
        "solo": true,
        "busId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "items": [
          {
            "id": null,
            "name": null,
            "recordIn": null,
            "recordOut": null,
            "provenance": null,
            "intent": null
          }
        ],
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "duck": {
          "value": 1.5,
          "keys": []
        },
        "mutedSpans": [
          {
            "startFrame": null,
            "endFrame": null
          }
        ]
      }
    ],
    "markers": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "frame": 1,
        "name": "Example",
        "color": "example",
        "note": "Example text",
        "durationFrames": 1
      }
    ],
    "inOut": {
      "inFrame": 1,
      "outFrame": 1
    },
    "seed": {
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "version": 1,
      "warning": "example"
    },
    "colorGroups": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "clipIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ],
        "grade": {
          "enabled": true,
          "nodes": []
        },
        "lookGroupId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "sequences": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "tracks": [
          {
            "id": null,
            "kind": null,
            "name": null,
            "color": null,
            "height": null,
            "locked": null,
            "enabled": null,
            "mute": null,
            "solo": null,
            "busId": null,
            "items": null,
            "gainDb": null,
            "pan": null,
            "eq": null,
            "dynamics": null,
            "denoise": null,
            "leveler": null,
            "duck": null,
            "mutedSpans": null
          }
        ]
      }
    ],
    "buses": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "outputBusId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "annotations": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "example",
        "anchor": {
          "offeredId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "sourceIndex": 1,
          "sourceInFrame": 1,
          "sourceOutFrame": 1
        },
        "text": "example",
        "byRole": "example"
      }
    ]
  },
  "seedStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z",
  "unplacedItems": [
    {
      "track": "example",
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "reason": "example"
    }
  ],
  "canEdit": true,
  "unplacedAnchors": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "anchorId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "reason": "example"
    }
  ],
  "offline": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "reason": "example",
      "message": "Example text"
    }
  ],
  "matched": [
    {
      "name": "Example",
      "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "how": "example",
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    }
  ],
  "ambiguous": [
    {
      "name": "Example",
      "candidates": [
        {
          "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "name": "Example",
          "durationSec": 1.5,
          "sizeBytes": 1
        }
      ]
    }
  ],
  "sourceRevision": 1,
  "sourceVersion": "example",
  "seedWarning": "example"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.createFromRun

`POST /api/public/v1/projects/{projectId}/timelines/from-run`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `source` | PublicTimelineRunSource |  |
| `source.runId` | string (uuid) | nullable |
| `source.stepResultId` | string (uuid) | nullable |

```json
{
  "source": {
    "runId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  },
  "name": "Example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/from-run" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `editTimelineId` | string | nullable |
| `revision` | integer (int32) |  |
| `unplacedItems` | array of PublicUnplacedItemView | nullable |
| `unplacedItems[].itemId` | string | nullable |
| `unplacedItems[].label` | string | nullable |
| `unplacedItems[].reason` | string | nullable |
| `unplacedItems[].track` | string | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "unplacedItems": [
    {
      "track": "example",
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "reason": "example"
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.follow

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/follow`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `anchor` | string | nullable |
| `reason` | string | nullable |
| `subject` | string | nullable |

```json
{
  "subject": "example",
  "anchor": "example",
  "reason": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/follow" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.get

`GET /api/public/v1/projects/{projectId}/timelines/{timelineId}`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `ambiguous` | array of EditTimelineAmbiguousMedia | nullable |
| `ambiguous[].candidates` | array of EditTimelineMediaCandidate | nullable |
| `ambiguous[].candidates[].durationSec` | number (double) | nullable |
| `ambiguous[].candidates[].fileId` | string (uuid) |  |
| `ambiguous[].candidates[].name` | string | nullable |
| `ambiguous[].candidates[].sizeBytes` | integer (int64) |  |
| `ambiguous[].name` | string | nullable |
| `canEdit` | boolean | nullable |
| `createdAt` | string (date-time) |  |
| `document` | EditTimeline |  |
| `document.annotations` | array of EditAnnotation | nullable |
| `document.annotations[].anchor` | AnnotationAnchor |  |
| `document.annotations[].byRole` | string | nullable |
| `document.annotations[].id` | string (uuid) |  |
| `document.annotations[].kind` | string | nullable |
| `document.annotations[].text` | string | nullable |
| `document.buses` | array of AudioBus | nullable |
| `document.buses[].denoise` | AudioDenoise |  |
| `document.buses[].dynamics` | AudioDynamics |  |
| `document.buses[].eq` | TrackEq |  |
| `document.buses[].gainDb` | DoubleKeyframed |  |
| `document.buses[].id` | string (uuid) |  |
| `document.buses[].leveler` | AudioLeveler |  |
| `document.buses[].name` | string | nullable |
| `document.buses[].outputBusId` | string (uuid) | nullable |
| `document.buses[].pan` | number (double) |  |
| `document.colorGroups` | array of ColorGroup | nullable |
| `document.colorGroups[].clipIds` | array of string (uuid) | nullable |
| `document.colorGroups[].grade` | GradeStack |  |
| `document.colorGroups[].id` | string (uuid) |  |
| `document.colorGroups[].lookGroupId` | string | nullable |
| `document.colorGroups[].name` | string | nullable |
| `document.id` | string (uuid) |  |
| `document.inOut` | EditRange |  |
| `document.inOut.inFrame` | integer (int64) |  |
| `document.inOut.outFrame` | integer (int64) |  |
| `document.markers` | array of Marker | nullable |
| `document.markers[].color` | string | nullable |
| `document.markers[].durationFrames` | integer (int64) | nullable |
| `document.markers[].frame` | integer (int64) |  |
| `document.markers[].id` | string (uuid) |  |
| `document.markers[].name` | string | nullable |
| `document.markers[].note` | string | nullable |
| `document.name` | string | nullable |
| `document.projectId` | string (uuid) |  |
| `document.schemaVersion` | integer (int32) |  |
| `document.seed` | EditTimelineSeed |  |
| `document.seed.executionId` | string (uuid) |  |
| `document.seed.version` | integer (int32) |  |
| `document.seed.warning` | string | nullable |
| `document.sequences` | array of EditSequence | nullable |
| `document.sequences[].id` | string (uuid) |  |
| `document.sequences[].name` | string | nullable |
| `document.sequences[].tracks` | array of Track | nullable |
| `document.settings` | EditTimelineSettings |  |
| `document.settings.aspectPolicy` | string: "fit", "fill", "stretch" |  |
| `document.settings.height` | integer (int32) |  |
| `document.settings.pixelAspect` | Rational |  |
| `document.settings.program` | ProgramIntent |  |
| `document.settings.rate` | Rational |  |
| `document.settings.sampleRate` | integer (int32) |  |
| `document.settings.startTimecodeFrames` | integer (int64) |  |
| `document.settings.width` | integer (int32) |  |
| `document.tracks` | array of Track | nullable |
| `document.tracks[].busId` | string (uuid) | nullable |
| `document.tracks[].color` | string | nullable |
| `document.tracks[].denoise` | AudioDenoise |  |
| `document.tracks[].duck` | DoubleKeyframed |  |
| `document.tracks[].dynamics` | AudioDynamics |  |
| `document.tracks[].enabled` | boolean |  |
| `document.tracks[].eq` | TrackEq |  |
| `document.tracks[].gainDb` | DoubleKeyframed |  |
| `document.tracks[].height` | number (double) |  |
| `document.tracks[].id` | string (uuid) |  |
| `document.tracks[].items` | array of Item | nullable |
| `document.tracks[].kind` | string: "video", "audio" |  |
| `document.tracks[].leveler` | AudioLeveler |  |
| `document.tracks[].locked` | boolean |  |
| `document.tracks[].mute` | boolean |  |
| `document.tracks[].mutedSpans` | array of MutedSpan | nullable |
| `document.tracks[].name` | string | nullable |
| `document.tracks[].pan` | number (double) |  |
| `document.tracks[].solo` | boolean |  |
| `id` | string (uuid) |  |
| `matched` | array of EditTimelineMatchedMedia | nullable |
| `matched[].fileId` | string (uuid) | nullable |
| `matched[].how` | string | nullable |
| `matched[].name` | string | nullable |
| `matched[].stepResultId` | string (uuid) | nullable |
| `name` | string | nullable |
| `offline` | array of EditTimelineOfflineClip | nullable |
| `offline[].itemId` | string (uuid) |  |
| `offline[].message` | string | nullable |
| `offline[].name` | string | nullable |
| `offline[].reason` | string | nullable |
| `projectId` | string (uuid) |  |
| `revision` | integer (int32) |  |
| `seedStepResultId` | string (uuid) | nullable |
| `seedWarning` | string | nullable |
| `sourceRevision` | integer (int32) | nullable |
| `sourceVersion` | string | nullable |
| `unplacedAnchors` | array of UnplacedAnchorResponse | nullable |
| `unplacedAnchors[].anchorId` | string | nullable |
| `unplacedAnchors[].itemId` | string (uuid) |  |
| `unplacedAnchors[].reason` | string | nullable |
| `unplacedItems` | array of UnplacedTimelineItemResponse | nullable |
| `unplacedItems[].itemId` | string | nullable |
| `unplacedItems[].label` | string | nullable |
| `unplacedItems[].reason` | string | nullable |
| `unplacedItems[].track` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "revision": 1,
  "document": {
    "schemaVersion": 1,
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "settings": {
      "width": 1,
      "height": 1,
      "rate": {
        "num": 1,
        "den": 1
      },
      "sampleRate": 1,
      "pixelAspect": {
        "num": 1,
        "den": 1
      },
      "aspectPolicy": "fit",
      "startTimecodeFrames": 1,
      "program": {
        "audioLayout": "example",
        "fades": {
          "videoInMs": 1.5,
          "videoOutMs": 1.5,
          "audioInMs": 1.5,
          "audioOutMs": 1.5,
          "color": "example"
        },
        "grade": {
          "look": "example",
          "strength": "example",
          "shadowTone": "example",
          "highlightTone": "example"
        },
        "voiceOverMode": "example",
        "duckDepth": "example",
        "duckRamp": "example",
        "transitionFrames": 1,
        "seamAudio": "example",
        "loudness": "example",
        "transition": "example"
      }
    },
    "tracks": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "video",
        "name": "Example",
        "color": "example",
        "height": 1.5,
        "locked": true,
        "enabled": true,
        "mute": true,
        "solo": true,
        "busId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "items": [
          {
            "id": null,
            "name": null,
            "recordIn": null,
            "recordOut": null,
            "provenance": null,
            "intent": null
          }
        ],
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "duck": {
          "value": 1.5,
          "keys": []
        },
        "mutedSpans": [
          {
            "startFrame": null,
            "endFrame": null
          }
        ]
      }
    ],
    "markers": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "frame": 1,
        "name": "Example",
        "color": "example",
        "note": "Example text",
        "durationFrames": 1
      }
    ],
    "inOut": {
      "inFrame": 1,
      "outFrame": 1
    },
    "seed": {
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "version": 1,
      "warning": "example"
    },
    "colorGroups": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "clipIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ],
        "grade": {
          "enabled": true,
          "nodes": []
        },
        "lookGroupId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "sequences": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "tracks": [
          {
            "id": null,
            "kind": null,
            "name": null,
            "color": null,
            "height": null,
            "locked": null,
            "enabled": null,
            "mute": null,
            "solo": null,
            "busId": null,
            "items": null,
            "gainDb": null,
            "pan": null,
            "eq": null,
            "dynamics": null,
            "denoise": null,
            "leveler": null,
            "duck": null,
            "mutedSpans": null
          }
        ]
      }
    ],
    "buses": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "outputBusId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "annotations": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "example",
        "anchor": {
          "offeredId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "sourceIndex": 1,
          "sourceInFrame": 1,
          "sourceOutFrame": 1
        },
        "text": "example",
        "byRole": "example"
      }
    ]
  },
  "seedStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z",
  "unplacedItems": [
    {
      "track": "example",
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "reason": "example"
    }
  ],
  "canEdit": true,
  "unplacedAnchors": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "anchorId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "reason": "example"
    }
  ],
  "offline": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "reason": "example",
      "message": "Example text"
    }
  ],
  "matched": [
    {
      "name": "Example",
      "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "how": "example",
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    }
  ],
  "ambiguous": [
    {
      "name": "Example",
      "candidates": [
        {
          "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "name": "Example",
          "durationSec": 1.5,
          "sizeBytes": 1
        }
      ]
    }
  ],
  "sourceRevision": 1,
  "sourceVersion": "example",
  "seedWarning": "example"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.items.get

`GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/items/{itemId}`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |
| `itemId` | path | string | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/items/$ITEM_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `author` | string | nullable |
| `ids` | array of string | nullable |
| `item` | string | nullable |
| `kind` | string | nullable |
| `lane` | string | nullable |
| `name` | string | nullable |
| `pending` | array of PublicPendingChangeView | nullable |
| `pending[].change` | string | nullable |
| `pending[].items` | array of string | nullable |
| `reason` | string | nullable |
| `source` | string | nullable |
| `text` | string | nullable |
| `track` | string | nullable |
| `words` | map of string | nullable |

```json
{
  "item": "example",
  "kind": "example",
  "lane": "example",
  "ids": [
    "example"
  ],
  "words": {
    "key": "example"
  },
  "text": "example",
  "author": "example",
  "reason": "example",
  "source": "example",
  "track": "example",
  "name": "Example",
  "pending": [
    {
      "change": "example",
      "items": [
        "example"
      ]
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.objectEffects.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/object-effects`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `effect` | string | nullable |
| `everythingExceptObject` | boolean | nullable |
| `fileName` | string | nullable |
| `objectDescription` | string | nullable |
| `strength` | number (double) | nullable |

```json
{
  "objectDescription": "the license plate",
  "effect": "Blur",
  "fileName": "street.mp4",
  "confirmationToken": "<token>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/object-effects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | number (double) | nullable |
| `executionId` | string | nullable |
| `hosted` | boolean | nullable |
| `source` | string | nullable |
| `state` | string | nullable |
| `status` | string | nullable |
| `summary` | string | nullable |
| `target` | string | nullable |

```json
{
  "executionId": null,
  "state": null,
  "status": "queued",
  "summary": "Started looking for the license plate in street.mp4.",
  "hosted": null,
  "credits": null,
  "target": null,
  "source": null
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.objectEffects.estimate

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/object-effects/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `effect` | string | nullable |
| `everythingExceptObject` | boolean | nullable |
| `fileName` | string | nullable |
| `objectDescription` | string | nullable |
| `strength` | number (double) | nullable |

```json
{
  "objectDescription": "the license plate",
  "effect": "Blur",
  "fileName": "street.mp4"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/object-effects/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `credits` | number (double) | nullable |
| `free` | boolean |  |
| `hosted` | boolean | nullable |
| `seconds` | number (double) | nullable |
| `source` | string | nullable |
| `summary` | string | nullable |

```json
{
  "confirmationToken": "<token>",
  "summary": "Blur the license plate in 2 clips of Main cut; about 0.6 credits.",
  "free": false,
  "credits": 0.6,
  "hosted": null,
  "source": "street.mp4",
  "seconds": null
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.ops.apply

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/ops`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) | nullable |
| `changeSetId` | string (uuid) | nullable |
| `ops` | array of any | nullable |
| `undo` | boolean | nullable |

```json
{
  "baseRevision": 1,
  "ops": [
    {}
  ],
  "undo": true,
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/ops" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 413 | `payload_too_large` | The request is too large. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.pins.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/pins`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `anchor` | string | nullable |
| `content` | string | nullable |
| `fit` | string | nullable |
| `matte` | string | nullable |
| `maxMeshCells` | integer (int32) | nullable |
| `meshTolerancePx` | number (double) | nullable |
| `minConfidence` | number (double) | nullable |
| `minCurvature` | number (double) | nullable |
| `overscan` | number (double) | nullable |
| `reason` | string | nullable |
| `reflections` | string | nullable |
| `region` | string | nullable |
| `sourceIndex` | integer (int32) | nullable |
| `surface` | string | nullable |

```json
{
  "region": "example",
  "anchor": "example",
  "content": "example",
  "surface": "example",
  "matte": "example",
  "reflections": "example",
  "fit": "example",
  "overscan": 1.5,
  "sourceIndex": 1,
  "minConfidence": 1.5,
  "maxMeshCells": 1,
  "meshTolerancePx": 1.5,
  "minCurvature": 1.5,
  "reason": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/pins" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.proposals.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/proposals`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `craft` | string | nullable |
| `instruction` | string | nullable |
| `quote` | string | nullable |
| `scope` | array of string | nullable |

```json
{
  "craft": "example",
  "instruction": "example",
  "scope": [
    "example"
  ],
  "quote": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/proposals" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `creditsUsed` | number (double) | nullable |
| `estimatedCredits` | number (double) | nullable |
| `message` | string | nullable |
| `quote` | string | nullable |
| `reasons` | array of string | nullable |
| `staged` | integer (int32) | nullable |
| `status` | string | nullable |
| `summary` | string | nullable |

```json
{
  "status": "ok",
  "message": "Example text",
  "estimatedCredits": 1.5,
  "creditsUsed": 1.5,
  "summary": "example",
  "staged": 1,
  "quote": "example",
  "reasons": [
    "example"
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 424 | `invalid_request` | The request could not be completed. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 503 | `internal_error` | An unexpected error occurred. |

## timelines.regionEffects.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/region-effects`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `anchor` | string | nullable |
| `effect` | string | nullable |
| `reason` | string | nullable |
| `region` | string | nullable |

```json
{
  "region": "example",
  "anchor": "example",
  "effect": "example",
  "reason": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/region-effects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.render

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/render`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `captions` | string: "None", "BurnIn", "Sidecar", "Both" |  |
| `encode` | TimelineRenderEncodeSettings |  |
| `encode.audioBitrateKbps` | integer (int32) |  |
| `encode.audioCodec` | string: "Aac", "Mp3", "Copy" |  |
| `encode.codec` | string: "H264", "H265", "Vp9" |  |
| `encode.crf` | integer (int32) |  |
| `encode.height` | integer (int32) | nullable |
| `encode.rateControl` | string: "Quality", "Capped", "Average" |  |
| `encode.speed` | string: "Fast", "Medium", "Slow" |  |
| `encode.stage` | string: "Final", "Plan" |  |
| `encode.videoBitrateKbps` | integer (int32) | nullable |
| `encode.width` | integer (int32) | nullable |
| `loudness` | TimelineRenderLoudness |  |
| `loudness.loudnessRange` | number (double) |  |
| `loudness.targetLufs` | number (double) |  |
| `loudness.truePeakDbtp` | number (double) |  |
| `outputFileName` | string | nullable |
| `preset` | string: "Hd1080p16x9", "Uhd4k16x9", "Vertical9x16", "Square1x1", "Portrait4x5", "Master", "AudioOnly", "Preview" |  |
| `preview` | PreviewRenderRequest |  |
| `preview.atFrame` | integer (int64) |  |
| `preview.seconds` | number (double) | nullable |
| `range` | TimelineRenderRange |  |
| `range.inFrame` | integer (int64) |  |
| `range.outFrame` | integer (int64) |  |
| `registerProjectFile` | boolean | nullable |
| `revision` | integer (int32) | nullable |

```json
{
  "revision": 1,
  "range": {
    "inFrame": 1,
    "outFrame": 1
  },
  "preset": "Hd1080p16x9",
  "encode": {
    "width": 1,
    "height": 1,
    "codec": "H264",
    "crf": 1,
    "speed": "Fast",
    "audioBitrateKbps": 1,
    "rateControl": "Quality",
    "videoBitrateKbps": 1,
    "audioCodec": "Aac",
    "stage": "Final"
  },
  "outputFileName": "example",
  "registerProjectFile": true,
  "loudness": {
    "targetLufs": 1.5,
    "truePeakDbtp": 1.5,
    "loudnessRange": 1.5
  },
  "captions": "None",
  "preview": {
    "atFrame": 1,
    "seconds": 1.5
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/render" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `executionId` | string (uuid) |  |
| `outputFileName` | string | nullable |
| `preset` | string | nullable |
| `revision` | integer (int32) |  |
| `timelineId` | string (uuid) |  |
| `workflowId` | string (uuid) |  |

```json
{
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "timelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "preset": "example",
  "outputFileName": "example"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.renders.get

`GET /api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |
| `executionId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/renders/$EXECUTION_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `completedAt` | string (date-time) | nullable |
| `durationSec` | number (double) | nullable |
| `errorMessage` | string | nullable |
| `executionId` | string (uuid) |  |
| `hasOutput` | boolean |  |
| `outputFileId` | string (uuid) | nullable |
| `outputFileName` | string | nullable |
| `preset` | string | nullable |
| `revision` | integer (int32) | nullable |
| `sizeBytes` | integer (int64) | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `stepResultId` | string (uuid) | nullable |
| `timelineId` | string (uuid) |  |
| `workflowId` | string (uuid) |  |

```json
{
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "timelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "revision": 1,
  "preset": "example",
  "outputFileName": "example",
  "errorMessage": "Example text",
  "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "hasOutput": true,
  "outputFileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "sizeBytes": 1,
  "durationSec": 1.5,
  "startedAt": "2026-12-06T10:00:00Z",
  "completedAt": "2026-12-06T10:00:00Z"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.renders.outputLink.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/renders/{executionId}/output/link`

Scopes: `timelines.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |
| `executionId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/renders/$EXECUTION_ID/output/link" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `expiresAt` | string (date-time) |  |
| `url` | string | nullable |

```json
{
  "url": "https://example.com/file",
  "expiresAt": "2026-12-06T10:00:00Z"
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `error` | PublicApiErrorBody |  |
| `error.bucket` | string | nullable |
| `error.busy` | boolean | nullable |
| `error.capCredits` | number (double) | nullable |
| `error.code` | string | nullable |
| `error.details` | map of array of string | nullable |
| `error.limit` | integer (int32) | nullable |
| `error.message` | string | nullable |
| `error.requiredCredits` | number (double) | nullable |
| `error.requiredScopes` | array of string | nullable |
| `error.resetsAt` | string (date-time) | nullable |
| `error.retryAfterSeconds` | integer (int32) | nullable |
| `error.used` | integer (int32) | nullable |
| `error.usedCredits` | number (double) | nullable |
| `error.window` | string | nullable |
| `error.windowMinutes` | integer (int32) | nullable |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.silenceTrim.create

`POST /api/public/v1/projects/{projectId}/timelines/{timelineId}/silence-trim`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) | nullable |
| `policy` | any |  |
| `scope` | any |  |

```json
{
  "baseRevision": 1,
  "policy": {},
  "scope": {}
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/silence-trim" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `applied` | boolean | nullable |
| `appliedCount` | integer (int32) | nullable |
| `appliedIds` | array of string | nullable |
| `changeSetId` | string | nullable |
| `dropped` | array of string | nullable |
| `editTimelineId` | string | nullable |
| `inverse` | PublicUndoView |  |
| `inverse.changeSetId` | string | nullable |
| `inverse.note` | string | nullable |
| `inverse.ops` | integer (int32) |  |
| `inverse.stored` | boolean |  |
| `landsAtRevision` | integer (int32) | nullable |
| `report` | PublicSilenceReportView |  |
| `report.gapsConsidered` | integer (int32) |  |
| `report.gapsTouched` | integer (int32) |  |
| `report.leftAlone` | array of PublicSilenceGapView | nullable |
| `report.leftAlone[].endSec` | number (double) |  |
| `report.leftAlone[].reason` | string | nullable |
| `report.leftAlone[].startSec` | number (double) |  |
| `report.secondsMuted` | number (double) |  |
| `report.secondsRemoved` | number (double) |  |
| `report.source` | string | nullable |
| `revision` | integer (int32) | nullable |
| `staged` | integer (int32) | nullable |

```json
{
  "editTimelineId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "revision": 1,
  "staged": 1,
  "landsAtRevision": 1,
  "applied": true,
  "appliedCount": 1,
  "appliedIds": [
    "example"
  ],
  "dropped": [
    "example"
  ],
  "inverse": {
    "stored": true,
    "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "ops": 1,
    "note": "Example text"
  },
  "report": {
    "source": "example",
    "gapsConsidered": 1,
    "gapsTouched": 1,
    "secondsRemoved": 1.5,
    "secondsMuted": 1.5,
    "leftAlone": [
      {
        "startSec": 1.5,
        "endSec": 1.5,
        "reason": "example"
      }
    ]
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## timelines.update

`PATCH /api/public/v1/projects/{projectId}/timelines/{timelineId}`

Scopes: `timelines.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `timelineId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) |  |
| `changeSetId` | string (uuid) | nullable |
| `changeSetSeen` | integer (int32) | nullable |
| `document` | EditTimeline |  |
| `document.annotations` | array of EditAnnotation | nullable |
| `document.annotations[].anchor` | AnnotationAnchor |  |
| `document.annotations[].byRole` | string | nullable |
| `document.annotations[].id` | string (uuid) |  |
| `document.annotations[].kind` | string | nullable |
| `document.annotations[].text` | string | nullable |
| `document.buses` | array of AudioBus | nullable |
| `document.buses[].denoise` | AudioDenoise |  |
| `document.buses[].dynamics` | AudioDynamics |  |
| `document.buses[].eq` | TrackEq |  |
| `document.buses[].gainDb` | DoubleKeyframed |  |
| `document.buses[].id` | string (uuid) |  |
| `document.buses[].leveler` | AudioLeveler |  |
| `document.buses[].name` | string | nullable |
| `document.buses[].outputBusId` | string (uuid) | nullable |
| `document.buses[].pan` | number (double) |  |
| `document.colorGroups` | array of ColorGroup | nullable |
| `document.colorGroups[].clipIds` | array of string (uuid) | nullable |
| `document.colorGroups[].grade` | GradeStack |  |
| `document.colorGroups[].id` | string (uuid) |  |
| `document.colorGroups[].lookGroupId` | string | nullable |
| `document.colorGroups[].name` | string | nullable |
| `document.id` | string (uuid) |  |
| `document.inOut` | EditRange |  |
| `document.inOut.inFrame` | integer (int64) |  |
| `document.inOut.outFrame` | integer (int64) |  |
| `document.markers` | array of Marker | nullable |
| `document.markers[].color` | string | nullable |
| `document.markers[].durationFrames` | integer (int64) | nullable |
| `document.markers[].frame` | integer (int64) |  |
| `document.markers[].id` | string (uuid) |  |
| `document.markers[].name` | string | nullable |
| `document.markers[].note` | string | nullable |
| `document.name` | string | nullable |
| `document.projectId` | string (uuid) |  |
| `document.schemaVersion` | integer (int32) |  |
| `document.seed` | EditTimelineSeed |  |
| `document.seed.executionId` | string (uuid) |  |
| `document.seed.version` | integer (int32) |  |
| `document.seed.warning` | string | nullable |
| `document.sequences` | array of EditSequence | nullable |
| `document.sequences[].id` | string (uuid) |  |
| `document.sequences[].name` | string | nullable |
| `document.sequences[].tracks` | array of Track | nullable |
| `document.settings` | EditTimelineSettings |  |
| `document.settings.aspectPolicy` | string: "fit", "fill", "stretch" |  |
| `document.settings.height` | integer (int32) |  |
| `document.settings.pixelAspect` | Rational |  |
| `document.settings.program` | ProgramIntent |  |
| `document.settings.rate` | Rational |  |
| `document.settings.sampleRate` | integer (int32) |  |
| `document.settings.startTimecodeFrames` | integer (int64) |  |
| `document.settings.width` | integer (int32) |  |
| `document.tracks` | array of Track | nullable |
| `document.tracks[].busId` | string (uuid) | nullable |
| `document.tracks[].color` | string | nullable |
| `document.tracks[].denoise` | AudioDenoise |  |
| `document.tracks[].duck` | DoubleKeyframed |  |
| `document.tracks[].dynamics` | AudioDynamics |  |
| `document.tracks[].enabled` | boolean |  |
| `document.tracks[].eq` | TrackEq |  |
| `document.tracks[].gainDb` | DoubleKeyframed |  |
| `document.tracks[].height` | number (double) |  |
| `document.tracks[].id` | string (uuid) |  |
| `document.tracks[].items` | array of Item | nullable |
| `document.tracks[].kind` | string: "video", "audio" |  |
| `document.tracks[].leveler` | AudioLeveler |  |
| `document.tracks[].locked` | boolean |  |
| `document.tracks[].mute` | boolean |  |
| `document.tracks[].mutedSpans` | array of MutedSpan | nullable |
| `document.tracks[].name` | string | nullable |
| `document.tracks[].pan` | number (double) |  |
| `document.tracks[].solo` | boolean |  |
| `ops` | any |  |

```json
{
  "baseRevision": 1,
  "ops": {},
  "document": {
    "schemaVersion": 1,
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "settings": {
      "width": 1,
      "height": 1,
      "rate": {
        "num": 1,
        "den": 1
      },
      "sampleRate": 1,
      "pixelAspect": {
        "num": 1,
        "den": 1
      },
      "aspectPolicy": "fit",
      "startTimecodeFrames": 1,
      "program": {
        "audioLayout": "example",
        "fades": {
          "videoInMs": 1.5,
          "videoOutMs": 1.5,
          "audioInMs": 1.5,
          "audioOutMs": 1.5,
          "color": "example"
        },
        "grade": {
          "look": "example",
          "strength": "example",
          "shadowTone": "example",
          "highlightTone": "example"
        },
        "voiceOverMode": "example",
        "duckDepth": "example",
        "duckRamp": "example",
        "transitionFrames": 1,
        "seamAudio": "example",
        "loudness": "example",
        "transition": "example"
      }
    },
    "tracks": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "video",
        "name": "Example",
        "color": "example",
        "height": 1.5,
        "locked": true,
        "enabled": true,
        "mute": true,
        "solo": true,
        "busId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "items": [
          {
            "id": null,
            "name": null,
            "recordIn": null,
            "recordOut": null,
            "provenance": null,
            "intent": null
          }
        ],
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "duck": {
          "value": 1.5,
          "keys": []
        },
        "mutedSpans": [
          {
            "startFrame": null,
            "endFrame": null
          }
        ]
      }
    ],
    "markers": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "frame": 1,
        "name": "Example",
        "color": "example",
        "note": "Example text",
        "durationFrames": 1
      }
    ],
    "inOut": {
      "inFrame": 1,
      "outFrame": 1
    },
    "seed": {
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "version": 1,
      "warning": "example"
    },
    "colorGroups": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "clipIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ],
        "grade": {
          "enabled": true,
          "nodes": []
        },
        "lookGroupId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "sequences": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "tracks": [
          {
            "id": null,
            "kind": null,
            "name": null,
            "color": null,
            "height": null,
            "locked": null,
            "enabled": null,
            "mute": null,
            "solo": null,
            "busId": null,
            "items": null,
            "gainDb": null,
            "pan": null,
            "eq": null,
            "dynamics": null,
            "denoise": null,
            "leveler": null,
            "duck": null,
            "mutedSpans": null
          }
        ]
      }
    ],
    "buses": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "outputBusId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "annotations": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "example",
        "anchor": {
          "offeredId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "sourceIndex": 1,
          "sourceInFrame": 1,
          "sourceOutFrame": 1
        },
        "text": "example",
        "byRole": "example"
      }
    ]
  },
  "changeSetId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "changeSetSeen": 1
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `ambiguous` | array of EditTimelineAmbiguousMedia | nullable |
| `ambiguous[].candidates` | array of EditTimelineMediaCandidate | nullable |
| `ambiguous[].candidates[].durationSec` | number (double) | nullable |
| `ambiguous[].candidates[].fileId` | string (uuid) |  |
| `ambiguous[].candidates[].name` | string | nullable |
| `ambiguous[].candidates[].sizeBytes` | integer (int64) |  |
| `ambiguous[].name` | string | nullable |
| `canEdit` | boolean | nullable |
| `createdAt` | string (date-time) |  |
| `document` | EditTimeline |  |
| `document.annotations` | array of EditAnnotation | nullable |
| `document.annotations[].anchor` | AnnotationAnchor |  |
| `document.annotations[].byRole` | string | nullable |
| `document.annotations[].id` | string (uuid) |  |
| `document.annotations[].kind` | string | nullable |
| `document.annotations[].text` | string | nullable |
| `document.buses` | array of AudioBus | nullable |
| `document.buses[].denoise` | AudioDenoise |  |
| `document.buses[].dynamics` | AudioDynamics |  |
| `document.buses[].eq` | TrackEq |  |
| `document.buses[].gainDb` | DoubleKeyframed |  |
| `document.buses[].id` | string (uuid) |  |
| `document.buses[].leveler` | AudioLeveler |  |
| `document.buses[].name` | string | nullable |
| `document.buses[].outputBusId` | string (uuid) | nullable |
| `document.buses[].pan` | number (double) |  |
| `document.colorGroups` | array of ColorGroup | nullable |
| `document.colorGroups[].clipIds` | array of string (uuid) | nullable |
| `document.colorGroups[].grade` | GradeStack |  |
| `document.colorGroups[].id` | string (uuid) |  |
| `document.colorGroups[].lookGroupId` | string | nullable |
| `document.colorGroups[].name` | string | nullable |
| `document.id` | string (uuid) |  |
| `document.inOut` | EditRange |  |
| `document.inOut.inFrame` | integer (int64) |  |
| `document.inOut.outFrame` | integer (int64) |  |
| `document.markers` | array of Marker | nullable |
| `document.markers[].color` | string | nullable |
| `document.markers[].durationFrames` | integer (int64) | nullable |
| `document.markers[].frame` | integer (int64) |  |
| `document.markers[].id` | string (uuid) |  |
| `document.markers[].name` | string | nullable |
| `document.markers[].note` | string | nullable |
| `document.name` | string | nullable |
| `document.projectId` | string (uuid) |  |
| `document.schemaVersion` | integer (int32) |  |
| `document.seed` | EditTimelineSeed |  |
| `document.seed.executionId` | string (uuid) |  |
| `document.seed.version` | integer (int32) |  |
| `document.seed.warning` | string | nullable |
| `document.sequences` | array of EditSequence | nullable |
| `document.sequences[].id` | string (uuid) |  |
| `document.sequences[].name` | string | nullable |
| `document.sequences[].tracks` | array of Track | nullable |
| `document.settings` | EditTimelineSettings |  |
| `document.settings.aspectPolicy` | string: "fit", "fill", "stretch" |  |
| `document.settings.height` | integer (int32) |  |
| `document.settings.pixelAspect` | Rational |  |
| `document.settings.program` | ProgramIntent |  |
| `document.settings.rate` | Rational |  |
| `document.settings.sampleRate` | integer (int32) |  |
| `document.settings.startTimecodeFrames` | integer (int64) |  |
| `document.settings.width` | integer (int32) |  |
| `document.tracks` | array of Track | nullable |
| `document.tracks[].busId` | string (uuid) | nullable |
| `document.tracks[].color` | string | nullable |
| `document.tracks[].denoise` | AudioDenoise |  |
| `document.tracks[].duck` | DoubleKeyframed |  |
| `document.tracks[].dynamics` | AudioDynamics |  |
| `document.tracks[].enabled` | boolean |  |
| `document.tracks[].eq` | TrackEq |  |
| `document.tracks[].gainDb` | DoubleKeyframed |  |
| `document.tracks[].height` | number (double) |  |
| `document.tracks[].id` | string (uuid) |  |
| `document.tracks[].items` | array of Item | nullable |
| `document.tracks[].kind` | string: "video", "audio" |  |
| `document.tracks[].leveler` | AudioLeveler |  |
| `document.tracks[].locked` | boolean |  |
| `document.tracks[].mute` | boolean |  |
| `document.tracks[].mutedSpans` | array of MutedSpan | nullable |
| `document.tracks[].name` | string | nullable |
| `document.tracks[].pan` | number (double) |  |
| `document.tracks[].solo` | boolean |  |
| `id` | string (uuid) |  |
| `matched` | array of EditTimelineMatchedMedia | nullable |
| `matched[].fileId` | string (uuid) | nullable |
| `matched[].how` | string | nullable |
| `matched[].name` | string | nullable |
| `matched[].stepResultId` | string (uuid) | nullable |
| `name` | string | nullable |
| `offline` | array of EditTimelineOfflineClip | nullable |
| `offline[].itemId` | string (uuid) |  |
| `offline[].message` | string | nullable |
| `offline[].name` | string | nullable |
| `offline[].reason` | string | nullable |
| `projectId` | string (uuid) |  |
| `revision` | integer (int32) |  |
| `seedStepResultId` | string (uuid) | nullable |
| `seedWarning` | string | nullable |
| `sourceRevision` | integer (int32) | nullable |
| `sourceVersion` | string | nullable |
| `unplacedAnchors` | array of UnplacedAnchorResponse | nullable |
| `unplacedAnchors[].anchorId` | string | nullable |
| `unplacedAnchors[].itemId` | string (uuid) |  |
| `unplacedAnchors[].reason` | string | nullable |
| `unplacedItems` | array of UnplacedTimelineItemResponse | nullable |
| `unplacedItems[].itemId` | string | nullable |
| `unplacedItems[].label` | string | nullable |
| `unplacedItems[].reason` | string | nullable |
| `unplacedItems[].track` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "revision": 1,
  "document": {
    "schemaVersion": 1,
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "settings": {
      "width": 1,
      "height": 1,
      "rate": {
        "num": 1,
        "den": 1
      },
      "sampleRate": 1,
      "pixelAspect": {
        "num": 1,
        "den": 1
      },
      "aspectPolicy": "fit",
      "startTimecodeFrames": 1,
      "program": {
        "audioLayout": "example",
        "fades": {
          "videoInMs": 1.5,
          "videoOutMs": 1.5,
          "audioInMs": 1.5,
          "audioOutMs": 1.5,
          "color": "example"
        },
        "grade": {
          "look": "example",
          "strength": "example",
          "shadowTone": "example",
          "highlightTone": "example"
        },
        "voiceOverMode": "example",
        "duckDepth": "example",
        "duckRamp": "example",
        "transitionFrames": 1,
        "seamAudio": "example",
        "loudness": "example",
        "transition": "example"
      }
    },
    "tracks": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "video",
        "name": "Example",
        "color": "example",
        "height": 1.5,
        "locked": true,
        "enabled": true,
        "mute": true,
        "solo": true,
        "busId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "items": [
          {
            "id": null,
            "name": null,
            "recordIn": null,
            "recordOut": null,
            "provenance": null,
            "intent": null
          }
        ],
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "duck": {
          "value": 1.5,
          "keys": []
        },
        "mutedSpans": [
          {
            "startFrame": null,
            "endFrame": null
          }
        ]
      }
    ],
    "markers": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "frame": 1,
        "name": "Example",
        "color": "example",
        "note": "Example text",
        "durationFrames": 1
      }
    ],
    "inOut": {
      "inFrame": 1,
      "outFrame": 1
    },
    "seed": {
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "version": 1,
      "warning": "example"
    },
    "colorGroups": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "clipIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ],
        "grade": {
          "enabled": true,
          "nodes": []
        },
        "lookGroupId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "sequences": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "tracks": [
          {
            "id": null,
            "kind": null,
            "name": null,
            "color": null,
            "height": null,
            "locked": null,
            "enabled": null,
            "mute": null,
            "solo": null,
            "busId": null,
            "items": null,
            "gainDb": null,
            "pan": null,
            "eq": null,
            "dynamics": null,
            "denoise": null,
            "leveler": null,
            "duck": null,
            "mutedSpans": null
          }
        ]
      }
    ],
    "buses": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "name": "Example",
        "gainDb": {
          "value": 1.5,
          "keys": []
        },
        "pan": 1.5,
        "eq": {
          "lowCutHz": 1.5,
          "highCutHz": 1.5,
          "bands": []
        },
        "dynamics": {
          "compressor": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null,
            "makeupDb": null
          },
          "limiter": {
            "ceilingDb": null
          },
          "gate": {
            "thresholdDb": null,
            "ratio": null,
            "attackMs": null,
            "releaseMs": null
          },
          "deesser": {
            "intensity": null
          }
        },
        "denoise": {
          "kind": "example",
          "strength": 1.5
        },
        "leveler": {
          "kind": "example",
          "targetDb": 1.5
        },
        "outputBusId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "annotations": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "kind": "example",
        "anchor": {
          "offeredId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "sourceIndex": 1,
          "sourceInFrame": 1,
          "sourceOutFrame": 1
        },
        "text": "example",
        "byRole": "example"
      }
    ]
  },
  "seedStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z",
  "unplacedItems": [
    {
      "track": "example",
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "reason": "example"
    }
  ],
  "canEdit": true,
  "unplacedAnchors": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "anchorId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "reason": "example"
    }
  ],
  "offline": [
    {
      "itemId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "reason": "example",
      "message": "Example text"
    }
  ],
  "matched": [
    {
      "name": "Example",
      "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "how": "example",
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    }
  ],
  "ambiguous": [
    {
      "name": "Example",
      "candidates": [
        {
          "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "name": "Example",
          "durationSec": 1.5,
          "sizeBytes": 1
        }
      ]
    }
  ],
  "sourceRevision": 1,
  "sourceVersion": "example",
  "seedWarning": "example"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
