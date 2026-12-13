---
title: "Run requests"
sidebar_position: 13
description: "Every run requests operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Run requests

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## runRequests.cancel

`POST /api/public/v1/projects/{projectId}/run-requests/{requestId}/cancel`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `requestId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/run-requests/$REQUEST_ID/cancel" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `error` | PublicRunRequestError |  |
| `error.code` | string | nullable |
| `error.message` | string | nullable |
| `estimatedStartAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `runId` | string (uuid) | nullable |
| `status` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "estimatedStartAt": "2026-12-06T10:00:00Z",
  "runId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "error": {
    "code": "example",
    "message": "Example text"
  },
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z"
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

## runRequests.get

`GET /api/public/v1/projects/{projectId}/run-requests/{requestId}`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `requestId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/run-requests/$REQUEST_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `error` | PublicRunRequestError |  |
| `error.code` | string | nullable |
| `error.message` | string | nullable |
| `estimatedStartAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `runId` | string (uuid) | nullable |
| `status` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "estimatedStartAt": "2026-12-06T10:00:00Z",
  "runId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "error": {
    "code": "example",
    "message": "Example text"
  },
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z"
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

## runRequests.list

`GET /api/public/v1/projects/{projectId}/run-requests`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/run-requests" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicRunRequestView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].error` | PublicRunRequestError |  |
| `data[].error.code` | string | nullable |
| `data[].error.message` | string | nullable |
| `data[].estimatedStartAt` | string (date-time) | nullable |
| `data[].id` | string (uuid) |  |
| `data[].runId` | string (uuid) | nullable |
| `data[].status` | string | nullable |
| `data[].updatedAt` | string (date-time) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "status": "ok",
      "estimatedStartAt": "2026-12-06T10:00:00Z",
      "runId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "error": {
        "code": "example",
        "message": "Example text"
      },
      "createdAt": "2026-12-06T10:00:00Z",
      "updatedAt": "2026-12-06T10:00:00Z"
    }
  ],
  "nextCursor": "eyJ2IjoxfQ"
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
