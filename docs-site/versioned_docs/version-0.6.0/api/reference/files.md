---
title: "Files"
sidebar_position: 5
description: "Every files operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Files

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## files.content

`GET /api/public/v1/projects/{projectId}/files/{fileId}/content`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/content" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `content` | string | nullable |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |
| `truncated` | boolean |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "content": "example",
  "truncated": true
}
```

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

## files.delete

`DELETE /api/public/v1/projects/{projectId}/files/{fileId}`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID" \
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

## files.downloadLink.get

`GET /api/public/v1/projects/{projectId}/files/{fileId}/download-link`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/download-link" \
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

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 501 | `internal_error` | An unexpected error occurred. |

## files.edit

`PATCH /api/public/v1/projects/{projectId}/files/{fileId}/content`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `edits` | array of PublicFileEdit | nullable |
| `edits[].newText` | string | nullable |
| `edits[].oldText` | string | nullable |
| `edits[].replaceAll` | boolean |  |

```json
{
  "edits": [
    {
      "oldText": "example",
      "newText": "example",
      "replaceAll": true
    }
  ]
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/content" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `overwritten` | boolean |  |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "overwritten": true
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
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## files.get

`GET /api/public/v1/projects/{projectId}/files/{fileId}`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |
| `status` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "createdAt": "2026-12-06T10:00:00Z",
  "status": "ok"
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

## files.import

`POST /api/public/v1/projects/{projectId}/files/import`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `directoryPath` | string | nullable |
| `fileName` | string | nullable |
| `url` | string | nullable |

```json
{
  "url": "https://example.com/file",
  "fileName": "example",
  "directoryPath": "folder/example.txt"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/import" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |
| `status` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "createdAt": "2026-12-06T10:00:00Z",
  "status": "ok"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 501 | `internal_error` | An unexpected error occurred. |

## files.insert

`POST /api/public/v1/projects/{projectId}/files/{fileId}/lines`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `afterLine` | integer (int32) |  |
| `text` | string | nullable |

```json
{
  "afterLine": 1,
  "text": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/lines" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `overwritten` | boolean |  |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "overwritten": true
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
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## files.lines

`GET /api/public/v1/projects/{projectId}/files/{fileId}/lines`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |
| `startLine` | query | integer (int32) | no |  |
| `lineCount` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/lines" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `content` | string | nullable |
| `endLine` | integer (int32) |  |
| `id` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `startLine` | integer (int32) |  |
| `totalChars` | integer (int32) |  |
| `totalLines` | integer (int32) |  |
| `truncated` | boolean |  |
| `truncatedBy` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "startLine": 1,
  "endLine": 1,
  "totalLines": 1,
  "totalChars": 1,
  "truncated": true,
  "content": "example",
  "truncatedBy": "example"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## files.list

`GET /api/public/v1/projects/{projectId}/files`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |
| `pathPrefix` | query | string | no |  |
| `mimePrefix` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicFileView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].id` | string | nullable |
| `data[].mimeType` | string | nullable |
| `data[].name` | string | nullable |
| `data[].path` | string | nullable |
| `data[].sizeBytes` | integer (int64) |  |
| `data[].status` | string | nullable |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "path": "folder/example.txt",
      "mimeType": "example",
      "sizeBytes": 1,
      "createdAt": "2026-12-06T10:00:00Z",
      "status": "ok"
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

## files.outline

`GET /api/public/v1/projects/{projectId}/files/{fileId}/outline`

Scopes: `files.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/outline" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `headings` | array of PublicFileOutlineHeading | nullable |
| `headings[].level` | integer (int32) |  |
| `headings[].line` | integer (int32) |  |
| `headings[].text` | string | nullable |
| `kind` | string | nullable |
| `note` | string | nullable |
| `totalChars` | integer (int32) |  |
| `totalLines` | integer (int32) |  |
| `truncated` | boolean | nullable |

```json
{
  "kind": "example",
  "totalLines": 1,
  "totalChars": 1,
  "note": "Example text",
  "headings": [
    {
      "line": 1,
      "level": 1,
      "text": "example"
    }
  ],
  "truncated": true
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## files.pictureUsage

`GET /api/public/v1/projects/{projectId}/files/{fileId}/picture-usage`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/picture-usage" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `fileId` | string | nullable |
| `pictures` | integer (int32) |  |

```json
{
  "fileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22",
  "pictures": 2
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

## files.replace

`PUT /api/public/v1/projects/{projectId}/files/{fileId}/content`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `fileId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `content` | string | nullable |
| `directoryPath` | string | nullable |
| `fileName` | string | nullable |
| `mimeType` | string | nullable |

```json
{
  "content": "example",
  "fileName": "example",
  "directoryPath": "folder/example.txt",
  "mimeType": "example"
}
```

Request

```bash
curl -s -X PUT "$REELBOLT/projects/$PROJECT_ID/files/$FILE_ID/content" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `overwritten` | boolean |  |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "overwritten": true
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

## files.upload.begin

`POST /api/public/v1/projects/{projectId}/files/uploads`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `directoryPath` | string | nullable |
| `fileName` | string | nullable |
| `mimeType` | string | nullable |
| `sizeBytes` | integer (int64) | nullable |

```json
{
  "fileName": "example",
  "directoryPath": "folder/example.txt",
  "sizeBytes": 1,
  "mimeType": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/uploads" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `headers` | map of string | nullable |
| `mode` | string | nullable |
| `partSizeBytes` | integer (int64) |  |
| `parts` | array of PublicUploadPartView | nullable |
| `parts[].expiresAt` | string (date-time) |  |
| `parts[].partNumber` | integer (int32) |  |
| `parts[].url` | string | nullable |
| `uploadId` | string | nullable |

```json
{
  "uploadId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "mode": "example",
  "parts": [
    {
      "partNumber": 1,
      "url": "https://example.com/file",
      "expiresAt": "2026-12-06T10:00:00Z"
    }
  ],
  "partSizeBytes": 1,
  "headers": {
    "key": "example"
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
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 501 | `internal_error` | An unexpected error occurred. |

## files.upload.complete

`POST /api/public/v1/projects/{projectId}/files/uploads/{uploadId}/complete`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `uploadId` | path | string | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `parts` | array of PublicCompletedPart | nullable |
| `parts[].etag` | string | nullable |
| `parts[].partNumber` | integer (int32) |  |

```json
{
  "parts": [
    {
      "partNumber": 1,
      "etag": "example"
    }
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/uploads/$UPLOAD_ID/complete" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |
| `status` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "createdAt": "2026-12-06T10:00:00Z",
  "status": "ok"
}
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |
| `status` | string | nullable |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
| 501 | `internal_error` | An unexpected error occurred. |

## files.write

`POST /api/public/v1/projects/{projectId}/files/text`

Scopes: `files.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `content` | string | nullable |
| `directoryPath` | string | nullable |
| `fileName` | string | nullable |
| `mimeType` | string | nullable |

```json
{
  "content": "example",
  "fileName": "example",
  "directoryPath": "folder/example.txt",
  "mimeType": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/text" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `id` | string | nullable |
| `mimeType` | string | nullable |
| `name` | string | nullable |
| `overwritten` | boolean |  |
| `path` | string | nullable |
| `sizeBytes` | integer (int64) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "path": "folder/example.txt",
  "mimeType": "example",
  "sizeBytes": 1,
  "overwritten": true
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 409 | `conflict` | The request conflicts with the current state. |
| 413 | `payload_too_large` | The request is too large. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
