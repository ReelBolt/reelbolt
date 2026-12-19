---
title: "Media"
sidebar_position: 7
description: "Every media operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Media

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## media.analysis.get

`GET /api/public/v1/projects/{projectId}/media/{mediaRef}/analysis/{kind}`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |
| `kind` | path | string | yes |  |
| `fromSec` | query | number (double) | no |  |
| `toSec` | query | number (double) | no |  |
| `cursor` | query | string | no |  |
| `limit` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/analysis/$KIND" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `beatGrid` | MediaAnalysisBeatGrid |  |
| `beatGrid.analysedSec` | number (double) |  |
| `beatGrid.beatSec` | number (double) |  |
| `beatGrid.beatsPerBar` | integer (int32) |  |
| `beatGrid.bpm` | number (double) |  |
| `beatGrid.confidence` | number (double) |  |
| `beatGrid.dropSec` | number (double) | nullable |
| `beatGrid.durationSec` | number (double) |  |
| `beatGrid.outroSec` | number (double) | nullable |
| `beatGrid.steady` | boolean |  |
| `code` | string | nullable |
| `items` | array of any | nullable |
| `kind` | string | nullable |
| `mediaRef` | string | nullable |
| `nextCursor` | string | nullable |
| `nextStep` | MediaAnalysisNextStep |  |
| `nextStep.cost` | string | nullable |
| `nextStep.instruction` | string | nullable |
| `nextStep.kind` | string | nullable |
| `note` | string | nullable |
| `status` | string | nullable |
| `summary` | any |  |
| `truncated` | boolean |  |

```json
{
  "mediaRef": "example",
  "kind": "example",
  "status": "ok",
  "note": "Example text",
  "nextStep": {
    "kind": "example",
    "cost": "example",
    "instruction": "example"
  },
  "items": [
    {}
  ],
  "beatGrid": {
    "bpm": 1.5,
    "beatSec": 1.5,
    "beatsPerBar": 1,
    "confidence": 1.5,
    "steady": true,
    "durationSec": 1.5,
    "analysedSec": 1.5,
    "dropSec": 1.5,
    "outroSec": 1.5
  },
  "summary": {},
  "truncated": true,
  "nextCursor": "eyJ2IjoxfQ"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## media.beats

`GET /api/public/v1/projects/{projectId}/media/{mediaRef}/beats`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/beats" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `analysedSec` | number (double) | nullable |
| `barCount` | integer (int32) | nullable |
| `barTimesSec` | array of number (double) | nullable |
| `beatsPerBar` | integer (int32) | nullable |
| `bpm` | number (double) | nullable |
| `confidence` | number (double) | nullable |
| `dropSec` | number (double) | nullable |
| `durationSec` | number (double) | nullable |
| `fileName` | string | nullable |
| `message` | string | nullable |
| `outroSec` | number (double) | nullable |
| `status` | string | nullable |
| `steady` | boolean | nullable |
| `tempoWord` | string | nullable |
| `truncated` | boolean | nullable |

```json
{
  "status": "ready",
  "fileName": "example",
  "bpm": 1.5,
  "tempoWord": "example",
  "confidence": 1.5,
  "steady": true,
  "beatsPerBar": 1,
  "durationSec": 1.5,
  "analysedSec": 1.5,
  "dropSec": 1.5,
  "outroSec": 1.5,
  "barCount": 1,
  "barTimesSec": [
    1.5
  ],
  "truncated": true,
  "message": "Example text"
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

## media.events.list

`GET /api/public/v1/projects/{projectId}/media/video-events`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `section` | query | string | no |  |
| `types` | query | string | no |  |
| `limit` | query | integer (int32) | no |  |
| `source` | query | integer (int32) | no |  |
| `executionId` | query | string (uuid) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/media/video-events" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `events` | array of PublicVideoEventView | nullable |
| `events[].id` | string | nullable |
| `events[].kind` | string | nullable |
| `events[].region` | string | nullable |
| `events[].seen` | string | nullable |
| `events[].shot` | string | nullable |
| `events[].speech` | string | nullable |
| `events[].strength` | string | nullable |
| `events[].type` | string | nullable |
| `events[].what` | string | nullable |
| `shown` | integer (int32) |  |
| `total` | integer (int32) |  |
| `truncated` | boolean |  |

```json
{
  "total": 1,
  "shown": 1,
  "truncated": true,
  "events": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "type": "example",
      "strength": "example",
      "region": "example",
      "what": "A short description",
      "seen": "example",
      "kind": "example",
      "speech": "example",
      "shot": "example"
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

## media.events.window

`POST /api/public/v1/projects/{projectId}/media/video-events/window`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `executionId` | string (uuid) | nullable |
| `fromEventId` | string | nullable |
| `toEventId` | string | nullable |

```json
{
  "fromEventId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "toEventId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/media/video-events/window" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `eventCount` | integer (int32) |  |
| `events` | array of PublicVideoEventView | nullable |
| `events[].id` | string | nullable |
| `events[].kind` | string | nullable |
| `events[].region` | string | nullable |
| `events[].seen` | string | nullable |
| `events[].shot` | string | nullable |
| `events[].speech` | string | nullable |
| `events[].strength` | string | nullable |
| `events[].type` | string | nullable |
| `events[].what` | string | nullable |
| `from` | string | nullable |
| `motion` | array of string | nullable |
| `speech` | array of PublicVideoSpeechView | nullable |
| `speech[].id` | string | nullable |
| `speech[].text` | string | nullable |
| `suppressed` | integer (int32) | nullable |
| `to` | string | nullable |

```json
{
  "from": "example",
  "to": "example",
  "eventCount": 1,
  "motion": [
    "example"
  ],
  "events": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "type": "example",
      "strength": "example",
      "region": "example",
      "what": "A short description",
      "seen": "example",
      "kind": "example",
      "speech": "example",
      "shot": "example"
    }
  ],
  "suppressed": 1,
  "speech": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "text": "example"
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

## media.transcript.get

`GET /api/public/v1/projects/{projectId}/media/{mediaRef}/transcript`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |
| `from` | query | number (double) | no |  |
| `to` | query | number (double) | no |  |
| `cursor` | query | string | no |  |
| `limit` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/transcript" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `fromSec` | number (double) |  |
| `language` | string | nullable |
| `mediaRef` | string | nullable |
| `nextCursor` | string | nullable |
| `nextStep` | MediaAnalysisNextStep |  |
| `nextStep.cost` | string | nullable |
| `nextStep.instruction` | string | nullable |
| `nextStep.kind` | string | nullable |
| `note` | string | nullable |
| `status` | string | nullable |
| `toSec` | number (double) |  |
| `truncated` | boolean |  |
| `words` | array of TranscriptWord | nullable |
| `words[].confidence` | number (double) | nullable |
| `words[].endSec` | number (double) |  |
| `words[].estimated` | boolean |  |
| `words[].startSec` | number (double) |  |
| `words[].text` | string | nullable |

```json
{
  "mediaRef": "example",
  "status": "ok",
  "fromSec": 1.5,
  "toSec": 1.5,
  "language": "example",
  "words": [
    {
      "text": "example",
      "startSec": 1.5,
      "endSec": 1.5,
      "estimated": true,
      "confidence": 1.5
    }
  ],
  "note": "Example text",
  "nextStep": {
    "kind": "example",
    "cost": "example",
    "instruction": "example"
  },
  "truncated": true,
  "nextCursor": "eyJ2IjoxfQ"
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
