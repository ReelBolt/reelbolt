---
title: "Voices"
sidebar_position: 24
description: "Every voices operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Voices

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## voices.library.search

`GET /api/public/v1/projects/{projectId}/voices/library`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `q` | query | string | no |  |
| `language` | query | string | no |  |
| `page` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/voices/library" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `items` | array of PublicLibraryVoiceView | nullable |
| `items[].languages` | array of string | nullable |
| `items[].name` | string | nullable |
| `items[].previewAvailable` | boolean |  |
| `items[].tags` | array of string | nullable |
| `items[].voiceId` | string | nullable |
| `page` | integer (int32) |  |
| `pageSize` | integer (int32) |  |
| `total` | integer (int32) |  |

```json
{
  "items": [
    {
      "voiceId": "fish-aria",
      "name": "Aria",
      "languages": [
        "en",
        "it"
      ],
      "tags": [
        "warm"
      ],
      "previewAvailable": true
    }
  ],
  "total": 1,
  "page": 1,
  "pageSize": 24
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
| 502 | `internal_error` | An unexpected error occurred. |
