---
title: "Outputs"
sidebar_position: 8
description: "Every outputs operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Outputs

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## outputs.link.create

`POST /api/public/v1/projects/{projectId}/outputs/{stepResultId}/link`

Scopes: `outputs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `stepResultId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/outputs/$STEP_RESULT_ID/link" \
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
