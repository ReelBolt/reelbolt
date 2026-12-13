---
title: "Current key"
sidebar_position: 4
description: "Every current key operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Current key

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## me.get

`GET /api/public/v1/me`

Scopes: none

Request

```bash
curl -s -X GET "$REELBOLT/me" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `actingAs` | PublicApiActingAsView |  |
| `actingAs.name` | string | nullable |
| `actingAs.type` | string | nullable |
| `budget` | PublicApiBudgetView |  |
| `budget.dailyCapMillis` | integer (int64) | nullable |
| `budget.dailyUsedMillis` | integer (int64) |  |
| `budget.monthlyCapMillis` | integer (int64) | nullable |
| `budget.monthlyUsedMillis` | integer (int64) |  |
| `budget.weeklyCapMillis` | integer (int64) | nullable |
| `budget.weeklyUsedMillis` | integer (int64) |  |
| `key` | PublicApiKeyView |  |
| `key.createdAt` | string (date-time) |  |
| `key.expiresAt` | string (date-time) | nullable |
| `key.id` | string (uuid) |  |
| `key.name` | string | nullable |
| `key.prefix` | string | nullable |
| `key.projectIds` | array of string (uuid) | nullable |
| `key.scopes` | array of string | nullable |
| `limits` | PublicApiLimitsView |  |
| `limits.requestsPerMinute` | integer (int32) |  |
| `limits.writesPerMinute` | integer (int32) |  |
| `organization` | PublicApiOrganizationView |  |
| `organization.id` | string (uuid) |  |
| `organization.name` | string | nullable |

```json
{
  "key": {
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "prefix": "example",
    "scopes": [
      "example"
    ],
    "projectIds": [
      "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    ],
    "expiresAt": "2026-12-06T10:00:00Z",
    "createdAt": "2026-12-06T10:00:00Z"
  },
  "organization": {
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example"
  },
  "actingAs": {
    "type": "example",
    "name": "Example"
  },
  "limits": {
    "requestsPerMinute": 1,
    "writesPerMinute": 1
  },
  "budget": {
    "dailyCapMillis": 1,
    "dailyUsedMillis": 1,
    "weeklyCapMillis": 1,
    "weeklyUsedMillis": 1,
    "monthlyCapMillis": 1,
    "monthlyUsedMillis": 1
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | The public API requires an API key (Authorization: Bearer rbk_...). |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
