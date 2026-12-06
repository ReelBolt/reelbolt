---
title: "Projects"
sidebar_position: 12
description: "Every projects operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Projects

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## projects.avatars.createObject

`POST /api/public/v1/projects/{projectId}/avatars/objects`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `files` | array of PublicAvatarFileRef | nullable |
| `files[].path` | string | nullable |
| `files[].role` | string | nullable |
| `locale` | string | nullable |
| `name` | string | nullable |
| `statement` | string | nullable |

```json
{
  "name": "Kettle",
  "files": [
    {
      "path": "photos/kettle-front.png",
      "role": "Front"
    }
  ],
  "locale": "en",
  "statement": "<the object statement of the locale, verbatim>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/objects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyImported` | boolean |  |
| `created` | boolean |  |
| `fromLibrary` | boolean | nullable |
| `imported` | boolean |  |
| `kind` | string | nullable |
| `name` | string | nullable |
| `pictures` | integer (int32) | nullable |
| `started` | boolean |  |
| `state` | string | nullable |
| `variantLabel` | string | nullable |
| `variantOf` | string | nullable |
| `videos` | integer (int32) | nullable |

```json
{
  "created": true,
  "imported": false,
  "alreadyImported": false,
  "started": false,
  "name": "Kettle",
  "kind": "object",
  "variantOf": null,
  "variantLabel": null,
  "state": null,
  "pictures": 3,
  "videos": 1,
  "fromLibrary": null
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

## projects.avatars.extractObject

`POST /api/public/v1/projects/{projectId}/avatars/extract-object`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `atSeconds` | array of number (double) | nullable |
| `confirmationToken` | string | nullable |
| `description` | string | nullable |
| `locale` | string | nullable |
| `name` | string | nullable |
| `objectDescription` | string | nullable |
| `statement` | string | nullable |
| `video` | string | nullable |

```json
{
  "video": "clips/kitchen.mp4",
  "objectDescription": "the red kettle",
  "name": "Kettle",
  "locale": "en",
  "statement": "<verbatim>",
  "confirmationToken": "<token>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/extract-object" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyImported` | boolean |  |
| `created` | boolean |  |
| `fromLibrary` | boolean | nullable |
| `imported` | boolean |  |
| `kind` | string | nullable |
| `name` | string | nullable |
| `pictures` | integer (int32) | nullable |
| `started` | boolean |  |
| `state` | string | nullable |
| `variantLabel` | string | nullable |
| `variantOf` | string | nullable |
| `videos` | integer (int32) | nullable |

```json
{
  "created": false,
  "imported": false,
  "alreadyImported": false,
  "started": true,
  "name": "Kettle",
  "kind": "object",
  "variantOf": null,
  "variantLabel": null,
  "state": "queued",
  "pictures": null,
  "videos": null,
  "fromLibrary": null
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

## projects.avatars.extractObject.estimate

`POST /api/public/v1/projects/{projectId}/avatars/extract-object/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `atSeconds` | array of number (double) | nullable |
| `confirmationToken` | string | nullable |
| `description` | string | nullable |
| `locale` | string | nullable |
| `name` | string | nullable |
| `objectDescription` | string | nullable |
| `statement` | string | nullable |
| `video` | string | nullable |

```json
{
  "video": "clips/kitchen.mp4",
  "objectDescription": "the red kettle",
  "name": "Kettle",
  "locale": "en",
  "statement": "<verbatim>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/extract-object/estimate" \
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
| `kind` | string | nullable |
| `name` | string | nullable |
| `summary` | string | nullable |

```json
{
  "confirmationToken": "<token>",
  "summary": "Up to 4 frames are shown to the object-finding model; about 0.4 credits.",
  "free": false,
  "credits": 0.4,
  "name": "Kettle",
  "kind": null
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

## projects.avatars.import

`POST /api/public/v1/projects/{projectId}/avatars/import`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |

```json
{
  "name": "Brand mug"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/import" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyImported` | boolean |  |
| `created` | boolean |  |
| `fromLibrary` | boolean | nullable |
| `imported` | boolean |  |
| `kind` | string | nullable |
| `name` | string | nullable |
| `pictures` | integer (int32) | nullable |
| `started` | boolean |  |
| `state` | string | nullable |
| `variantLabel` | string | nullable |
| `variantOf` | string | nullable |
| `videos` | integer (int32) | nullable |

```json
{
  "created": false,
  "imported": true,
  "alreadyImported": false,
  "started": false,
  "name": "Brand mug",
  "kind": "object",
  "variantOf": null,
  "variantLabel": null,
  "state": null,
  "pictures": null,
  "videos": null,
  "fromLibrary": true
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

## projects.avatars.list

`GET /api/public/v1/projects/{projectId}/avatars`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/avatars" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `available` | boolean |  |
| `builds` | array of PublicAvatarBuildView | nullable |
| `builds[].kind` | string | nullable |
| `builds[].message` | string | nullable |
| `builds[].name` | string | nullable |
| `builds[].stage` | string | nullable |
| `builds[].state` | string | nullable |
| `items` | array of PublicAvatarView | nullable |
| `items[].coversPictures` | boolean | nullable |
| `items[].description` | string | nullable |
| `items[].fromLibrary` | boolean |  |
| `items[].id` | string | nullable |
| `items[].keepUntil` | string | nullable |
| `items[].kind` | string | nullable |
| `items[].name` | string | nullable |
| `items[].references` | PublicAvatarReferenceCounts |  |
| `items[].references.audio` | integer (int32) |  |
| `items[].references.images` | integer (int32) |  |
| `items[].references.videos` | integer (int32) |  |
| `items[].selectable` | boolean |  |
| `items[].unselectableReason` | string | nullable |
| `items[].variantDescription` | string | nullable |
| `items[].variantLabel` | string | nullable |
| `items[].variantOf` | string | nullable |
| `mediaConsentRecorded` | boolean |  |

```json
{
  "available": true,
  "items": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Kettle",
      "kind": "object",
      "description": "Red kettle",
      "selectable": true,
      "unselectableReason": null,
      "coversPictures": true,
      "references": {
        "images": 3,
        "videos": 1,
        "audio": 0
      },
      "variantOf": null,
      "variantLabel": null,
      "variantDescription": null,
      "fromLibrary": false,
      "keepUntil": null
    }
  ],
  "builds": [],
  "mediaConsentRecorded": false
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

## projects.avatars.variants.create

`POST /api/public/v1/projects/{projectId}/avatars/{avatarId}/variants`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `avatarId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `confirmationToken` | string | nullable |
| `description` | string | nullable |
| `files` | array of PublicAvatarFileRef | nullable |
| `files[].path` | string | nullable |
| `files[].role` | string | nullable |
| `includeVideos` | boolean | nullable |
| `instruction` | string | nullable |
| `label` | string | nullable |
| `locale` | string | nullable |
| `statement` | string | nullable |

```json
{
  "label": "Red",
  "description": "the same kettle in red",
  "instruction": "paint it red",
  "locale": "en",
  "statement": "<verbatim>",
  "confirmationToken": "<token>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/$AVATAR_ID/variants" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyImported` | boolean |  |
| `created` | boolean |  |
| `fromLibrary` | boolean | nullable |
| `imported` | boolean |  |
| `kind` | string | nullable |
| `name` | string | nullable |
| `pictures` | integer (int32) | nullable |
| `started` | boolean |  |
| `state` | string | nullable |
| `variantLabel` | string | nullable |
| `variantOf` | string | nullable |
| `videos` | integer (int32) | nullable |

```json
{
  "created": true,
  "imported": false,
  "alreadyImported": false,
  "started": false,
  "name": "Kettle Red",
  "kind": "object",
  "variantOf": "Kettle",
  "variantLabel": "Red",
  "state": null,
  "pictures": 2,
  "videos": 0,
  "fromLibrary": null
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyImported` | boolean |  |
| `created` | boolean |  |
| `fromLibrary` | boolean | nullable |
| `imported` | boolean |  |
| `kind` | string | nullable |
| `name` | string | nullable |
| `pictures` | integer (int32) | nullable |
| `started` | boolean |  |
| `state` | string | nullable |
| `variantLabel` | string | nullable |
| `variantOf` | string | nullable |
| `videos` | integer (int32) | nullable |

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

## projects.avatars.variants.estimate

`POST /api/public/v1/projects/{projectId}/avatars/{avatarId}/variants/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `avatarId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `confirmationToken` | string | nullable |
| `description` | string | nullable |
| `files` | array of PublicAvatarFileRef | nullable |
| `files[].path` | string | nullable |
| `files[].role` | string | nullable |
| `includeVideos` | boolean | nullable |
| `instruction` | string | nullable |
| `label` | string | nullable |
| `locale` | string | nullable |
| `statement` | string | nullable |

```json
{
  "label": "Red",
  "description": "the same kettle in red",
  "instruction": "paint it red",
  "locale": "en",
  "statement": "<verbatim>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/avatars/$AVATAR_ID/variants/estimate" \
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
| `kind` | string | nullable |
| `name` | string | nullable |
| `summary` | string | nullable |

```json
{
  "confirmationToken": "<token>",
  "summary": "Make the variant Red of the object Kettle.",
  "free": false,
  "credits": 0.8,
  "name": "Kettle Red",
  "kind": null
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

## projects.changes.get

`GET /api/public/v1/projects/{projectId}/versions/{fromVersion}/changes`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fromVersion` | path | integer (int32) | yes |  |
| `toVersion` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/versions/$FROM_VERSION/changes" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `changes` | array of PublicProjectChangeView | nullable |
| `changes[].change` | string | nullable |
| `changes[].kind` | string | nullable |
| `changes[].name` | string | nullable |
| `changes[].previousName` | string | nullable |
| `from` | PublicProjectVersionView |  |
| `from.cause` | string | nullable |
| `from.createdAt` | string (date-time) |  |
| `from.createdBy` | string | nullable |
| `from.expiresAt` | string (date-time) | nullable |
| `from.itemCount` | integer (int32) |  |
| `from.name` | string | nullable |
| `from.number` | integer (int32) |  |
| `from.totalBytes` | integer (int64) |  |
| `to` | string | nullable |
| `truncated` | boolean |  |
| `unchangedCount` | integer (int32) |  |

```json
{
  "from": {
    "number": 1,
    "name": "Example",
    "cause": "example",
    "createdAt": "2026-12-06T10:00:00Z",
    "expiresAt": "2026-12-06T10:00:00Z",
    "createdBy": "example",
    "itemCount": 1,
    "totalBytes": 1
  },
  "to": "example",
  "changes": [
    {
      "kind": "example",
      "name": "Example",
      "previousName": "example",
      "change": "example"
    }
  ],
  "unchangedCount": 1,
  "truncated": true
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

## projects.create

`POST /api/public/v1/projects`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `name` | string | nullable |

```json
{
  "name": "Example",
  "description": "Example text"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `name` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.delete

`DELETE /api/public/v1/projects/{projectId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 204 No Content

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.designSystem.changes.decide

`POST /api/public/v1/projects/{projectId}/design-system/changes/{changeId}/decision`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `changeId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `decision` | string | nullable |
| `note` | string | nullable |

```json
{
  "decision": "reject",
  "note": "Not on brand"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/design-system/changes/$CHANGE_ID/decision" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `decidedAt` | string (date-time) | nullable |
| `id` | string | nullable |
| `status` | string | nullable |

```json
{
  "id": "7a4c2d10-3e55-4d3a-9b9e-5c1f0d2a8b66",
  "status": "rejected",
  "decidedAt": "2026-01-01T11:00:00Z"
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

## projects.designSystem.changes.list

`GET /api/public/v1/projects/{projectId}/design-system/changes`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `kind` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/design-system/changes" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `changes` | array of PublicDesignChangeView | nullable |
| `changes[].changedPaths` | array of string | nullable |
| `changes[].driftScore` | number (double) |  |
| `changes[].id` | string | nullable |
| `changes[].kind` | string | nullable |
| `changes[].raisedAt` | string (date-time) |  |
| `changes[].status` | string | nullable |
| `changes[].trigger` | string | nullable |

```json
{
  "changes": [
    {
      "id": "7a4c2d10-3e55-4d3a-9b9e-5c1f0d2a8b66",
      "kind": "design",
      "trigger": "import",
      "driftScore": 0.2,
      "changedPaths": [
        "color.brand.primary"
      ],
      "status": "pending",
      "raisedAt": "2026-01-01T10:00:00Z"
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

## projects.designSystem.get

`GET /api/public/v1/projects/{projectId}/design-system`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `kind` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/design-system" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `systems` | array of PublicDesignSystemView | nullable |
| `systems[].brand` | PublicDesignBrandView |  |
| `systems[].brand.backgroundColor` | string | nullable |
| `systems[].brand.bodyFont` | string | nullable |
| `systems[].brand.headingFont` | string | nullable |
| `systems[].brand.primaryColor` | string | nullable |
| `systems[].brand.secondaryColor` | string | nullable |
| `systems[].brand.taglines` | array of string | nullable |
| `systems[].brand.textColor` | string | nullable |
| `systems[].brand.versionNumber` | integer (int32) |  |
| `systems[].currentApprovedAt` | string (date-time) | nullable |
| `systems[].currentVersionNumber` | integer (int32) | nullable |
| `systems[].kind` | string | nullable |
| `systems[].latestDraftVersionNumber` | integer (int32) | nullable |
| `systems[].name` | string | nullable |
| `systems[].pendingChanges` | integer (int32) |  |
| `systems[].versions` | array of PublicDesignVersionView | nullable |
| `systems[].versions[].approvedAt` | string (date-time) | nullable |
| `systems[].versions[].createdAt` | string (date-time) |  |
| `systems[].versions[].origin` | string | nullable |
| `systems[].versions[].state` | string | nullable |
| `systems[].versions[].versionNumber` | integer (int32) |  |

```json
{
  "systems": [
    {
      "kind": "design",
      "name": "Brand",
      "currentVersionNumber": 2,
      "currentApprovedAt": "2026-01-01T10:00:00Z",
      "latestDraftVersionNumber": null,
      "pendingChanges": 0,
      "versions": [
        {
          "versionNumber": 2,
          "state": "approved",
          "origin": "manual",
          "createdAt": "2026-01-01T09:00:00Z",
          "approvedAt": "2026-01-01T10:00:00Z"
        }
      ],
      "brand": {
        "versionNumber": 2,
        "primaryColor": "#ff5a1f",
        "secondaryColor": null,
        "backgroundColor": "#101820",
        "textColor": "#ffffff",
        "headingFont": "Chakra Petch",
        "bodyFont": "Inter",
        "taglines": [
          "Make it move"
        ]
      }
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

## projects.designSystem.save

`POST /api/public/v1/projects/{projectId}/design-system/drafts`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `bodyFont` | string | nullable |
| `donts` | array of string | nullable |
| `dos` | array of string | nullable |
| `guidanceSummary` | string | nullable |
| `headingFont` | string | nullable |
| `iconFileIds` | array of string | nullable |
| `logoFileIds` | array of string | nullable |
| `previewFileIds` | array of string | nullable |
| `primaryColor` | string | nullable |
| `secondaryColor` | string | nullable |
| `tagline` | string | nullable |
| `textColor` | string | nullable |
| `tone` | array of string | nullable |
| `vocabulary` | array of string | nullable |

```json
{
  "primaryColor": "#ff5a1f",
  "headingFont": "Chakra Petch"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/design-system/drafts" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyCurrent` | boolean |  |
| `saved` | boolean |  |
| `state` | string | nullable |
| `summary` | string | nullable |
| `versionNumber` | integer (int32) | nullable |

```json
{
  "saved": true,
  "summary": "Save a new draft",
  "versionNumber": 3,
  "state": "draft",
  "alreadyCurrent": false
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

## projects.get

`GET /api/public/v1/projects/{projectId}`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `name` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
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

## projects.list

`GET /api/public/v1/projects`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicProjectView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].description` | string | nullable |
| `data[].id` | string | nullable |
| `data[].name` | string | nullable |
| `data[].updatedAt` | string (date-time) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "description": "Example text",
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

## projects.marketplaceCopies.create

`POST /api/public/v1/projects/{projectId}/marketplace-copies`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `recipeId` | string (uuid) | nullable |

```json
{
  "recipeId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/marketplace-copies" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyCopied` | boolean |  |
| `needs` | array of PublicMarketplaceNeedView | nullable |
| `needs[].action` | string | nullable |
| `needs[].message` | string | nullable |
| `needs[].need` | string | nullable |
| `needs[].stepOrder` | integer (int32) | nullable |
| `untrustedNote` | string | nullable |
| `workflowId` | string | nullable |
| `workflowName` | string | nullable |

```json
{
  "untrustedNote": "example",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowName": "example",
  "alreadyCopied": true,
  "needs": [
    {
      "need": "example",
      "message": "Example text",
      "action": "example",
      "stepOrder": 1
    }
  ]
}
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `alreadyCopied` | boolean |  |
| `needs` | array of PublicMarketplaceNeedView | nullable |
| `needs[].action` | string | nullable |
| `needs[].message` | string | nullable |
| `needs[].need` | string | nullable |
| `needs[].stepOrder` | integer (int32) | nullable |
| `untrustedNote` | string | nullable |
| `workflowId` | string | nullable |
| `workflowName` | string | nullable |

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

## projects.media.cleanup

`POST /api/public/v1/projects/{projectId}/media/{mediaRef}/audio-cleanup`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `outputKind` | string | nullable |
| `target` | string | nullable |

```json
{
  "target": "Hum",
  "confirmationToken": "<token>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/audio-cleanup" \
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
  "executionId": "7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02",
  "state": "queued",
  "status": null,
  "summary": null,
  "hosted": null,
  "credits": null,
  "target": "Hum",
  "source": "interview.mp4"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.media.cleanup.estimate

`POST /api/public/v1/projects/{projectId}/media/{mediaRef}/audio-cleanup/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `outputKind` | string | nullable |
| `target` | string | nullable |

```json
{
  "target": "Hum"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/audio-cleanup/estimate" \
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
  "summary": "Clean the audio of interview.mp4 (remove hum). It is free.",
  "free": true,
  "credits": null,
  "hosted": null,
  "source": "interview.mp4",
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

## projects.media.enhance

`POST /api/public/v1/projects/{projectId}/media/{mediaRef}/video-enhance`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `denoiseStrength` | string | nullable |
| `engine` | string | nullable |
| `frameMultiplier` | integer (int32) | nullable |
| `keepGrain` | boolean | nullable |
| `marginBottom` | number (double) | nullable |
| `marginLeft` | number (double) | nullable |
| `marginRight` | number (double) | nullable |
| `marginTop` | number (double) | nullable |
| `op` | string | nullable |
| `prompt` | string | nullable |
| `shutterAngle` | integer (int32) | nullable |
| `targetAspect` | string | nullable |
| `targetHeight` | integer (int32) | nullable |
| `upscaleFactor` | integer (int32) | nullable |

```json
{
  "op": "Upscale",
  "engine": "Hosted",
  "upscaleFactor": 2,
  "confirmationToken": "<token>"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/video-enhance" \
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
  "executionId": "7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02",
  "state": "queued",
  "status": null,
  "summary": null,
  "hosted": true,
  "credits": 1.2,
  "target": "Upscale",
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

## projects.media.enhance.estimate

`POST /api/public/v1/projects/{projectId}/media/{mediaRef}/video-enhance/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `mediaRef` | path | string | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `confirmationToken` | string | nullable |
| `denoiseStrength` | string | nullable |
| `engine` | string | nullable |
| `frameMultiplier` | integer (int32) | nullable |
| `keepGrain` | boolean | nullable |
| `marginBottom` | number (double) | nullable |
| `marginLeft` | number (double) | nullable |
| `marginRight` | number (double) | nullable |
| `marginTop` | number (double) | nullable |
| `op` | string | nullable |
| `prompt` | string | nullable |
| `shutterAngle` | integer (int32) | nullable |
| `targetAspect` | string | nullable |
| `targetHeight` | integer (int32) | nullable |
| `upscaleFactor` | integer (int32) | nullable |

```json
{
  "op": "Upscale",
  "engine": "Hosted",
  "upscaleFactor": 2
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/media/$MEDIA_REF/video-enhance/estimate" \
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
  "summary": "Upscale of clip.mp4 (12 s long). About 1.2 credits.",
  "free": false,
  "credits": 1.2,
  "hosted": true,
  "source": "clip.mp4",
  "seconds": 12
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

## projects.organization.set

`PUT /api/public/v1/projects/{projectId}/organization`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `folderId` | string (uuid) | nullable |
| `tagIds` | array of string (uuid) | nullable |

```json
{
  "tagIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ],
  "folderId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X PUT "$REELBOLT/projects/$PROJECT_ID/organization" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `name` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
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

## projects.postText.estimate

`POST /api/public/v1/projects/{projectId}/post-text/estimate`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `about` | string | nullable |
| `hashtagSource` | string | nullable |
| `language` | string | nullable |
| `outputId` | string (uuid) | nullable |
| `platforms` | array of string | nullable |
| `tone` | string | nullable |

```json
{
  "outputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "platforms": [
    "example"
  ],
  "tone": "example",
  "language": "example",
  "about": "example",
  "hashtagSource": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/post-text/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `affordable` | boolean |  |
| `balance` | number (double) | nullable |
| `billingEnabled` | boolean |  |
| `credits` | number (double) | nullable |
| `disclosure` | string | nullable |
| `included` | boolean |  |
| `language` | string | nullable |
| `lineItems` | array of PostTextLineItem | nullable |
| `lineItems[].credits` | number (double) | nullable |
| `lineItems[].heldSeparately` | boolean |  |
| `lineItems[].kind` | string | nullable |
| `lineItems[].note` | string | nullable |
| `lineItems[].state` | string | nullable |
| `model` | string | nullable |
| `platforms` | PostTextPlatformsResponse |  |
| `platforms.items` | array of PostTextPlatformResponse | nullable |
| `platforms.items[].hasTitle` | boolean |  |
| `platforms.items[].hashtagsInBody` | boolean |  |
| `platforms.items[].id` | string | nullable |
| `platforms.items[].label` | string | nullable |
| `platforms.items[].maxBodyChars` | integer (int32) |  |
| `platforms.items[].maxHashtags` | integer (int32) |  |
| `platforms.items[].maxTitleChars` | integer (int32) |  |
| `platforms.items[].suggestedHashtags` | integer (int32) |  |
| `platforms.lastChecked` | string | nullable |
| `platforms.version` | integer (int32) |  |
| `rateLimit` | integer (int32) |  |
| `rateUsed` | integer (int32) |  |
| `retryAfterSeconds` | integer (int32) |  |
| `totalCredits` | number (double) | nullable |
| `used` | PostTextUsedResponse |  |
| `used.about` | boolean |  |
| `used.brief` | boolean |  |
| `used.frames` | boolean |  |
| `used.narration` | boolean |  |
| `used.projectDetails` | boolean |  |
| `used.script` | boolean |  |
| `used.transcript` | boolean |  |
| `used.videoTranscript` | boolean |  |
| `video` | PostTextVideoState |  |
| `video.frames` | string | nullable |
| `video.framesNote` | string | nullable |
| `video.mediaRef` | string | nullable |
| `video.startTranscript` | PostTextStartTranscript |  |
| `video.startTranscript.kinds` | array of string | nullable |
| `video.startTranscript.method` | string | nullable |
| `video.startTranscript.path` | string | nullable |
| `video.transcript` | string | nullable |
| `video.transcriptNote` | string | nullable |

```json
{
  "billingEnabled": true,
  "credits": 1.5,
  "balance": 1.5,
  "affordable": true,
  "included": true,
  "model": "example",
  "language": "example",
  "used": {
    "projectDetails": true,
    "brief": true,
    "script": true,
    "narration": true,
    "transcript": true,
    "about": true,
    "videoTranscript": true,
    "frames": true
  },
  "rateUsed": 1,
  "rateLimit": 1,
  "retryAfterSeconds": 1,
  "platforms": {
    "version": 1,
    "lastChecked": "example",
    "items": [
      {
        "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "label": "example",
        "hasTitle": true,
        "maxTitleChars": 1,
        "maxBodyChars": 1,
        "maxHashtags": 1,
        "suggestedHashtags": 1,
        "hashtagsInBody": true
      }
    ]
  },
  "lineItems": [
    {
      "kind": "example",
      "credits": 1.5,
      "state": "example",
      "note": "Example text",
      "heldSeparately": true
    }
  ],
  "disclosure": "example",
  "video": {
    "mediaRef": "example",
    "transcript": "example",
    "frames": "example",
    "transcriptNote": "example",
    "framesNote": "example",
    "startTranscript": {
      "method": "example",
      "path": "folder/example.txt",
      "kinds": [
        "example"
      ]
    }
  },
  "totalCredits": 1.5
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

## projects.postText.write

`POST /api/public/v1/projects/{projectId}/post-text`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `about` | string | nullable |
| `hashtagSource` | string | nullable |
| `language` | string | nullable |
| `outputId` | string (uuid) | nullable |
| `platforms` | array of string | nullable |
| `tone` | string | nullable |

```json
{
  "outputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "platforms": [
    "example"
  ],
  "tone": "example",
  "language": "example",
  "about": "example",
  "hashtagSource": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/post-text" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `creditsUsed` | number (double) | nullable |
| `drafts` | array of PostTextDraftResponse | nullable |
| `drafts[].body` | string | nullable |
| `drafts[].characters` | integer (int32) |  |
| `drafts[].hashtags` | array of string | nullable |
| `drafts[].label` | string | nullable |
| `drafts[].limit` | integer (int32) |  |
| `drafts[].platform` | string | nullable |
| `drafts[].text` | string | nullable |
| `drafts[].title` | string | nullable |
| `drafts[].titleLimit` | integer (int32) | nullable |
| `drafts[].trimmed` | boolean |  |
| `hashtagBasis` | HashtagBasis |  |
| `hashtagBasis.kind` | string | nullable |
| `hashtagBasis.label` | string | nullable |
| `hashtagBasis.note` | string | nullable |
| `hashtagBasis.source` | string | nullable |
| `hashtagBasis.sources` | array of HashtagCitation | nullable |
| `hashtagBasis.sources[].host` | string | nullable |
| `hashtagBasis.sources[].title` | string | nullable |
| `hashtagBasis.sources[].url` | string | nullable |
| `language` | string | nullable |
| `outputId` | string (uuid) |  |
| `tone` | string | nullable |
| `used` | PostTextUsedResponse |  |
| `used.about` | boolean |  |
| `used.brief` | boolean |  |
| `used.frames` | boolean |  |
| `used.narration` | boolean |  |
| `used.projectDetails` | boolean |  |
| `used.script` | boolean |  |
| `used.transcript` | boolean |  |
| `used.videoTranscript` | boolean |  |
| `video` | PostTextVideoState |  |
| `video.frames` | string | nullable |
| `video.framesNote` | string | nullable |
| `video.mediaRef` | string | nullable |
| `video.startTranscript` | PostTextStartTranscript |  |
| `video.startTranscript.kinds` | array of string | nullable |
| `video.startTranscript.method` | string | nullable |
| `video.startTranscript.path` | string | nullable |
| `video.transcript` | string | nullable |
| `video.transcriptNote` | string | nullable |

```json
{
  "outputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "language": "example",
  "tone": "example",
  "creditsUsed": 1.5,
  "drafts": [
    {
      "platform": "example",
      "label": "example",
      "title": "Example",
      "body": "example",
      "hashtags": [
        "example"
      ],
      "text": "example",
      "characters": 1,
      "limit": 1,
      "titleLimit": 1,
      "trimmed": true
    }
  ],
  "used": {
    "projectDetails": true,
    "brief": true,
    "script": true,
    "narration": true,
    "transcript": true,
    "about": true,
    "videoTranscript": true,
    "frames": true
  },
  "hashtagBasis": {
    "kind": "example",
    "source": "example",
    "label": "example",
    "sources": [
      {
        "title": "Example",
        "host": "example",
        "url": "https://example.com/file"
      }
    ],
    "note": "Example text"
  },
  "video": {
    "mediaRef": "example",
    "transcript": "example",
    "frames": "example",
    "transcriptNote": "example",
    "framesNote": "example",
    "startTranscript": {
      "method": "example",
      "path": "folder/example.txt",
      "kinds": [
        "example"
      ]
    }
  }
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
| 422 | `unprocessable` | The request cannot be processed. |
| 424 | `invalid_request` | The request could not be completed. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 503 | `internal_error` | An unexpected error occurred. |

## projects.pronunciations.save

`PUT /api/public/v1/projects/{projectId}/pronunciations/{term}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `term` | path | string | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `caseSensitive` | boolean | nullable |
| `spelling` | string | nullable |
| `term` | string | nullable |

```json
{
  "term": "example",
  "spelling": "example",
  "caseSensitive": true
}
```

Request

```bash
curl -s -X PUT "$REELBOLT/projects/$PROJECT_ID/pronunciations/$TERM" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `caseSensitive` | boolean |  |
| `id` | string | nullable |
| `spelling` | string | nullable |
| `term` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "term": "example",
  "spelling": "example",
  "caseSensitive": true,
  "updatedAt": "2026-12-06T10:00:00Z"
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

## projects.readiness

`GET /api/public/v1/projects/{projectId}/readiness`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/readiness" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `archiveFiles` | integer (int32) |  |
| `audioFiles` | integer (int32) |  |
| `codeFiles` | integer (int32) |  |
| `hasDesignProfile` | boolean |  |
| `hasSelectableVoice` | boolean |  |
| `imageFiles` | integer (int32) |  |
| `projectId` | string | nullable |
| `projectName` | string | nullable |
| `providerCapabilities` | array of string | nullable |
| `unpackingArchives` | integer (int32) |  |
| `videoFiles` | integer (int32) |  |

```json
{
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectName": "example",
  "videoFiles": 1,
  "audioFiles": 1,
  "imageFiles": 1,
  "codeFiles": 1,
  "archiveFiles": 1,
  "unpackingArchives": 1,
  "hasDesignProfile": true,
  "hasSelectableVoice": true,
  "providerCapabilities": [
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

## projects.soundEffects.add

`POST /api/public/v1/projects/{projectId}/sound-effects`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `soundId` | string (uuid) | nullable |

```json
{
  "soundId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/sound-effects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `fileId` | string | nullable |
| `mediaRef` | string | nullable |
| `name` | string | nullable |

```json
{
  "mediaRef": "example",
  "fileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example"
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
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.subjectClips.create

`POST /api/public/v1/projects/{projectId}/subject-clips`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `capabilityId` | string (uuid) | nullable |
| `durationSeconds` | integer (int32) | nullable |
| `prompt` | string | nullable |
| `ratio` | string | nullable |
| `resolution` | string | nullable |
| `speechFileId` | string (uuid) | nullable |
| `subjectMode` | string | nullable |
| `subjects` | array of PublicSubjectClipSubject | nullable |
| `subjects[].avatarId` | string | nullable |
| `takes` | integer (int32) | nullable |

```json
{
  "subjects": [
    {
      "avatarId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    }
  ],
  "prompt": "the kettle steams on a stove",
  "durationSeconds": 5,
  "takes": 1
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/subject-clips" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | number (double) | nullable |
| `executionId` | string | nullable |
| `state` | string | nullable |

```json
{
  "executionId": "7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02",
  "state": "queued",
  "credits": 1.5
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
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.subjectClips.estimate

`POST /api/public/v1/projects/{projectId}/subject-clips/estimate`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `capabilityId` | string (uuid) | nullable |
| `durationSeconds` | integer (int32) | nullable |
| `prompt` | string | nullable |
| `ratio` | string | nullable |
| `resolution` | string | nullable |
| `speechFileId` | string (uuid) | nullable |
| `subjectMode` | string | nullable |
| `subjects` | array of PublicSubjectClipSubject | nullable |
| `subjects[].avatarId` | string | nullable |
| `takes` | integer (int32) | nullable |

```json
{
  "subjects": [
    {
      "avatarId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    }
  ],
  "prompt": "the kettle steams on a stove",
  "durationSeconds": 5,
  "takes": 1
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/subject-clips/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `affordable` | boolean |  |
| `balanceCredits` | number (double) | nullable |
| `billingEnabled` | boolean |  |
| `credits` | number (double) | nullable |
| `creditsHigh` | number (double) | nullable |
| `path` | string | nullable |
| `stillIncluded` | boolean |  |
| `unavailableCode` | string | nullable |
| `unavailableReason` | string | nullable |

```json
{
  "billingEnabled": true,
  "credits": 1.5,
  "creditsHigh": 2,
  "balanceCredits": 40,
  "affordable": true,
  "path": "References",
  "stillIncluded": false,
  "unavailableReason": null,
  "unavailableCode": null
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

## projects.subjectClips.get

`GET /api/public/v1/projects/{projectId}/subject-clips/{executionId}`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `executionId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/subject-clips/$EXECUTION_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `executionId` | string | nullable |
| `failureCode` | string | nullable |
| `message` | string | nullable |
| `outputFileIds` | array of string | nullable |
| `state` | string | nullable |
| `subjects` | array of PublicSubjectClipSubjectView | nullable |
| `subjects[].kind` | string | nullable |
| `subjects[].name` | string | nullable |

```json
{
  "executionId": "7a1c4d9e-0b2f-4c63-8e15-9d3a5b7c1e02",
  "state": "ready",
  "outputFileIds": [
    "9b8a7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d"
  ],
  "message": null,
  "failureCode": null,
  "subjects": [
    {
      "name": "Kettle",
      "kind": "Object"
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

## projects.update

`PATCH /api/public/v1/projects/{projectId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `analyzeOnUpload` | boolean | nullable |
| `description` | string | nullable |
| `name` | string | nullable |

```json
{
  "name": "Example",
  "description": "Example text",
  "analyzeOnUpload": true
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `name` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z"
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

## projects.versions.create

`POST /api/public/v1/projects/{projectId}/versions`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |

```json
{
  "name": "Example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/versions" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `cause` | string | nullable |
| `createdAt` | string (date-time) |  |
| `createdBy` | string | nullable |
| `expiresAt` | string (date-time) | nullable |
| `itemCount` | integer (int32) |  |
| `name` | string | nullable |
| `number` | integer (int32) |  |
| `totalBytes` | integer (int64) |  |

```json
{
  "number": 1,
  "name": "Example",
  "cause": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "expiresAt": "2026-12-06T10:00:00Z",
  "createdBy": "example",
  "itemCount": 1,
  "totalBytes": 1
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
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.versions.list

`GET /api/public/v1/projects/{projectId}/versions`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `before` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/versions" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `historyBytes` | integer (int64) |  |
| `retentionDays` | integer (int32) |  |
| `versions` | array of PublicProjectVersionView | nullable |
| `versions[].cause` | string | nullable |
| `versions[].createdAt` | string (date-time) |  |
| `versions[].createdBy` | string | nullable |
| `versions[].expiresAt` | string (date-time) | nullable |
| `versions[].itemCount` | integer (int32) |  |
| `versions[].name` | string | nullable |
| `versions[].number` | integer (int32) |  |
| `versions[].totalBytes` | integer (int64) |  |

```json
{
  "versions": [
    {
      "number": 1,
      "name": "Example",
      "cause": "example",
      "createdAt": "2026-12-06T10:00:00Z",
      "expiresAt": "2026-12-06T10:00:00Z",
      "createdBy": "example",
      "itemCount": 1,
      "totalBytes": 1
    }
  ],
  "retentionDays": 1,
  "historyBytes": 1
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

## projects.versions.restore

`POST /api/public/v1/projects/{projectId}/versions/{versionNumber}/restore`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `versionNumber` | path | integer (int32) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `items` | array of string | nullable |
| `scope` | string | nullable |

```json
{
  "scope": "example",
  "items": [
    "example"
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/versions/$VERSION_NUMBER/restore" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `notices` | array of PublicRestoreNoticeView | nullable |
| `notices[].code` | string | nullable |
| `notices[].kind` | string | nullable |
| `notices[].name` | string | nullable |
| `removed` | array of PublicRestoredItemView | nullable |
| `removed[].kind` | string | nullable |
| `removed[].name` | string | nullable |
| `restored` | array of PublicRestoredItemView | nullable |
| `restored[].kind` | string | nullable |
| `restored[].name` | string | nullable |
| `safetyVersionNumber` | integer (int32) | nullable |
| `skipped` | array of PublicSkippedItemView | nullable |
| `skipped[].kind` | string | nullable |
| `skipped[].name` | string | nullable |
| `skipped[].reason` | string | nullable |
| `versionName` | string | nullable |
| `versionNumber` | integer (int32) |  |

```json
{
  "versionNumber": 1,
  "versionName": "example",
  "safetyVersionNumber": 1,
  "restored": [
    {
      "kind": "example",
      "name": "Example"
    }
  ],
  "removed": [
    {
      "kind": "example",
      "name": "Example"
    }
  ],
  "skipped": [
    {
      "kind": "example",
      "name": "Example",
      "reason": "example"
    }
  ],
  "notices": [
    {
      "kind": "example",
      "name": "Example",
      "code": "example"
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
| 409 | `conflict` | The request conflicts with the current state. |
| 413 | `payload_too_large` | The request is too large. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## projects.voices.addLibrary

`POST /api/public/v1/projects/{projectId}/voices`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `voiceId` | string | nullable |

```json
{
  "voiceId": "fish-aria",
  "name": "Aria"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/voices" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `kind` | string | nullable |
| `name` | string | nullable |
| `retentionUntil` | string (date-time) | nullable |
| `selectable` | boolean |  |
| `unselectableReason` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Aria",
  "description": "warm",
  "kind": "library",
  "selectable": true,
  "unselectableReason": null,
  "retentionUntil": null,
  "createdAt": "2026-12-05T10:00:00Z"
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
| 502 | `internal_error` | An unexpected error occurred. |

## projects.voices.list

`GET /api/public/v1/projects/{projectId}/voices`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/voices" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `items` | array of PublicVoiceView | nullable |
| `items[].createdAt` | string (date-time) |  |
| `items[].description` | string | nullable |
| `items[].id` | string | nullable |
| `items[].kind` | string | nullable |
| `items[].name` | string | nullable |
| `items[].retentionUntil` | string (date-time) | nullable |
| `items[].selectable` | boolean |  |
| `items[].unselectableReason` | string | nullable |

```json
{
  "items": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Aria",
      "description": "warm, female",
      "kind": "library",
      "selectable": true,
      "unselectableReason": null,
      "retentionUntil": null,
      "createdAt": "2026-12-05T10:00:00Z"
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
