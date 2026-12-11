---
title: "Project tags"
sidebar_position: 11
description: "Every project tags operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Project tags

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## projectTags.create

`POST /api/public/v1/project-tags`

Scopes: `projects.write`

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `color` | string | nullable |
| `name` | string | nullable |

```json
{
  "name": "Example",
  "color": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/project-tags" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `color` | string | nullable |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `name` | string | nullable |
| `projectCount` | integer (int32) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "color": "example",
  "projectCount": 1,
  "createdAt": "2026-12-06T10:00:00Z"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projectTags.list

`GET /api/public/v1/project-tags`

Scopes: `projects.read`

Request

```bash
curl -s -X GET "$REELBOLT/project-tags" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `[].color` | string | nullable |
| `[].createdAt` | string (date-time) |  |
| `[].id` | string | nullable |
| `[].name` | string | nullable |
| `[].projectCount` | integer (int32) |  |

```json
[
  {
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "color": "example",
    "projectCount": 1,
    "createdAt": "2026-12-06T10:00:00Z"
  }
]
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
