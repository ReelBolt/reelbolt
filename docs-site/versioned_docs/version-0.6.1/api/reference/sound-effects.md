---
title: "Sound effects"
sidebar_position: 18
description: "Every sound effects operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Sound effects

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## soundEffects.search

`GET /api/public/v1/sound-effects`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `query` | query | string | no |  |
| `category` | query | string | no |  |
| `tag` | query | string | no |  |
| `page` | query | integer (int32) | no |  |
| `pageSize` | query | integer (int32) | no |  |
| `maxDurationMs` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/sound-effects" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `categories` | array of PublicSfxCategoryCount | nullable |
| `categories[].category` | string | nullable |
| `categories[].count` | integer (int32) |  |
| `items` | array of PublicSfxItemView | nullable |
| `items[].author` | string | nullable |
| `items[].category` | string | nullable |
| `items[].durationMs` | integer (int32) |  |
| `items[].id` | string | nullable |
| `items[].licence` | string | nullable |
| `items[].mimeType` | string | nullable |
| `items[].sizeBytes` | integer (int64) |  |
| `items[].slug` | string | nullable |
| `items[].sourceUrl` | string | nullable |
| `items[].tags` | array of string | nullable |
| `items[].title` | string | nullable |
| `page` | integer (int32) |  |
| `pageSize` | integer (int32) |  |
| `total` | integer (int32) |  |

```json
{
  "items": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "slug": "example",
      "title": "Example",
      "category": "example",
      "tags": [
        "example"
      ],
      "durationMs": 1,
      "sizeBytes": 1,
      "mimeType": "example",
      "licence": "example",
      "author": "example",
      "sourceUrl": "https://example.com/file"
    }
  ],
  "total": 1,
  "page": 1,
  "pageSize": 1,
  "categories": [
    {
      "category": "example",
      "count": 1
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
