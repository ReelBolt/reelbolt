---
title: "Avatar library"
sidebar_position: 3
description: "Every avatar library operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Avatar library

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## avatarLibrary.list

`GET /api/public/v1/projects/{projectId}/avatar-library`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/avatar-library" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `available` | boolean |  |
| `items` | array of PublicLibraryAvatarView | nullable |
| `items[].description` | string | nullable |
| `items[].inThisProject` | boolean | nullable |
| `items[].keepUntil` | string | nullable |
| `items[].kind` | string | nullable |
| `items[].name` | string | nullable |
| `items[].references` | PublicAvatarReferenceCounts |  |
| `items[].references.audio` | integer (int32) |  |
| `items[].references.images` | integer (int32) |  |
| `items[].references.videos` | integer (int32) |  |
| `items[].unusableReason` | string | nullable |
| `items[].usable` | boolean |  |
| `items[].usedInProjects` | integer (int32) |  |
| `items[].variantDescription` | string | nullable |
| `items[].variantLabel` | string | nullable |
| `items[].variantOf` | string | nullable |
| `items[].variants` | integer (int32) | nullable |

```json
{
  "available": true,
  "items": [
    {
      "name": "Brand mug",
      "kind": "object",
      "description": null,
      "usable": true,
      "unusableReason": null,
      "references": {
        "images": 4,
        "videos": 0,
        "audio": 0
      },
      "keepUntil": null,
      "usedInProjects": 2,
      "inThisProject": false,
      "variantOf": null,
      "variantLabel": null,
      "variantDescription": null,
      "variants": null
    }
  ]
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
