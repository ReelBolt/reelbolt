---
title: "Pictures"
sidebar_position: 9
description: "Every pictures operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Pictures

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## pictureDocuments.canvas.update

`PATCH /api/public/v1/projects/{projectId}/picture-documents/{documentId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `baseRevision` | integer (int32) | nullable |
| `canvasHeight` | integer (int32) | nullable |
| `canvasWidth` | integer (int32) | nullable |
| `name` | string | nullable |

```json
{
  "canvasWidth": 1920,
  "canvasHeight": 1080,
  "backgroundColor": "#000000"
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `canvasHeight` | integer (int32) | nullable |
| `canvasWidth` | integer (int32) | nullable |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `layers` | array of PublicPictureLayerView | nullable |
| `layers[].blendMode` | string | nullable |
| `layers[].createdAt` | string (date-time) |  |
| `layers[].crop` | PublicPictureCrop |  |
| `layers[].crop.h` | number (double) |  |
| `layers[].crop.w` | number (double) |  |
| `layers[].crop.x` | number (double) |  |
| `layers[].crop.y` | number (double) |  |
| `layers[].hasMatte` | boolean |  |
| `layers[].height` | integer (int32) | nullable |
| `layers[].id` | string | nullable |
| `layers[].kind` | string | nullable |
| `layers[].label` | string | nullable |
| `layers[].locked` | boolean |  |
| `layers[].mimeType` | string | nullable |
| `layers[].opacity` | number (double) |  |
| `layers[].role` | string | nullable |
| `layers[].sourceFileId` | string | nullable |
| `layers[].text` | PublicPictureText |  |
| `layers[].text.align` | string | nullable |
| `layers[].text.color` | string | nullable |
| `layers[].text.fontFamily` | string | nullable |
| `layers[].text.fontSize` | number (double) |  |
| `layers[].text.fontWeight` | integer (int32) |  |
| `layers[].text.letterSpacing` | number (double) |  |
| `layers[].text.lineHeight` | number (double) |  |
| `layers[].text.maxWidth` | number (double) | nullable |
| `layers[].text.shadow` | PublicPictureShadow |  |
| `layers[].text.stroke` | PublicPictureStroke |  |
| `layers[].text.text` | string | nullable |
| `layers[].text.uppercase` | boolean |  |
| `layers[].transform` | PublicPictureTransform |  |
| `layers[].transform.flipX` | boolean |  |
| `layers[].transform.flipY` | boolean |  |
| `layers[].transform.rotation` | number (double) |  |
| `layers[].transform.scale` | number (double) |  |
| `layers[].transform.x` | number (double) |  |
| `layers[].transform.y` | number (double) |  |
| `layers[].visible` | boolean |  |
| `layers[].width` | integer (int32) | nullable |
| `layers[].zOrder` | integer (int32) |  |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `revision` | integer (int32) |  |
| `sourceFileId` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "projectId": "8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55",
  "name": "Thumbnail",
  "sourceFileId": null,
  "revision": 1,
  "canvasWidth": 1280,
  "canvasHeight": 720,
  "backgroundColor": "#101820",
  "layers": [],
  "createdAt": "2026-01-01T10:00:00Z",
  "updatedAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.check

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/check`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/check" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `canvas` | PublicPictureCheckCanvas |  |
| `canvas.background` | string | nullable |
| `canvas.height` | integer (int32) |  |
| `canvas.width` | integer (int32) |  |
| `clean` | boolean |  |
| `findings` | array of PublicPictureFinding | nullable |
| `findings[].detail` | string | nullable |
| `findings[].issue` | string | nullable |
| `findings[].layer` | string | nullable |
| `findingsNotShown` | integer (int32) |  |
| `layerCount` | integer (int32) |  |
| `revision` | integer (int32) |  |
| `visibleLayerCount` | integer (int32) |  |

```json
{
  "revision": 4,
  "canvas": {
    "width": 1280,
    "height": 720,
    "background": "#101820"
  },
  "layerCount": 3,
  "visibleLayerCount": 3,
  "clean": false,
  "findings": [
    {
      "layer": "Title",
      "issue": "partlyOffCanvas",
      "detail": "The layer is partly off the canvas: about 80% of it shows."
    }
  ],
  "findingsNotShown": 0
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

## pictureDocuments.create

`POST /api/public/v1/projects/{projectId}/picture-documents`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `height` | integer (int32) | nullable |
| `name` | string | nullable |
| `sourceFileId` | string | nullable |
| `width` | integer (int32) | nullable |

```json
{
  "name": "Thumbnail",
  "width": 1280,
  "height": 720,
  "backgroundColor": "#101820"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `canvasHeight` | integer (int32) | nullable |
| `canvasWidth` | integer (int32) | nullable |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `layers` | array of PublicPictureLayerView | nullable |
| `layers[].blendMode` | string | nullable |
| `layers[].createdAt` | string (date-time) |  |
| `layers[].crop` | PublicPictureCrop |  |
| `layers[].crop.h` | number (double) |  |
| `layers[].crop.w` | number (double) |  |
| `layers[].crop.x` | number (double) |  |
| `layers[].crop.y` | number (double) |  |
| `layers[].hasMatte` | boolean |  |
| `layers[].height` | integer (int32) | nullable |
| `layers[].id` | string | nullable |
| `layers[].kind` | string | nullable |
| `layers[].label` | string | nullable |
| `layers[].locked` | boolean |  |
| `layers[].mimeType` | string | nullable |
| `layers[].opacity` | number (double) |  |
| `layers[].role` | string | nullable |
| `layers[].sourceFileId` | string | nullable |
| `layers[].text` | PublicPictureText |  |
| `layers[].text.align` | string | nullable |
| `layers[].text.color` | string | nullable |
| `layers[].text.fontFamily` | string | nullable |
| `layers[].text.fontSize` | number (double) |  |
| `layers[].text.fontWeight` | integer (int32) |  |
| `layers[].text.letterSpacing` | number (double) |  |
| `layers[].text.lineHeight` | number (double) |  |
| `layers[].text.maxWidth` | number (double) | nullable |
| `layers[].text.shadow` | PublicPictureShadow |  |
| `layers[].text.stroke` | PublicPictureStroke |  |
| `layers[].text.text` | string | nullable |
| `layers[].text.uppercase` | boolean |  |
| `layers[].transform` | PublicPictureTransform |  |
| `layers[].transform.flipX` | boolean |  |
| `layers[].transform.flipY` | boolean |  |
| `layers[].transform.rotation` | number (double) |  |
| `layers[].transform.scale` | number (double) |  |
| `layers[].transform.x` | number (double) |  |
| `layers[].transform.y` | number (double) |  |
| `layers[].visible` | boolean |  |
| `layers[].width` | integer (int32) | nullable |
| `layers[].zOrder` | integer (int32) |  |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `revision` | integer (int32) |  |
| `sourceFileId` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "projectId": "8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55",
  "name": "Thumbnail",
  "sourceFileId": null,
  "revision": 1,
  "canvasWidth": 1280,
  "canvasHeight": 720,
  "backgroundColor": "#101820",
  "layers": [],
  "createdAt": "2026-01-01T10:00:00Z",
  "updatedAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.delete

`DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `deleted` | boolean |  |
| `documentId` | string | nullable |

```json
{
  "documentId": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "deleted": true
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

## pictureDocuments.duplicate

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/duplicate`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/duplicate" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `canvasHeight` | integer (int32) | nullable |
| `canvasWidth` | integer (int32) | nullable |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `layers` | array of PublicPictureLayerView | nullable |
| `layers[].blendMode` | string | nullable |
| `layers[].createdAt` | string (date-time) |  |
| `layers[].crop` | PublicPictureCrop |  |
| `layers[].crop.h` | number (double) |  |
| `layers[].crop.w` | number (double) |  |
| `layers[].crop.x` | number (double) |  |
| `layers[].crop.y` | number (double) |  |
| `layers[].hasMatte` | boolean |  |
| `layers[].height` | integer (int32) | nullable |
| `layers[].id` | string | nullable |
| `layers[].kind` | string | nullable |
| `layers[].label` | string | nullable |
| `layers[].locked` | boolean |  |
| `layers[].mimeType` | string | nullable |
| `layers[].opacity` | number (double) |  |
| `layers[].role` | string | nullable |
| `layers[].sourceFileId` | string | nullable |
| `layers[].text` | PublicPictureText |  |
| `layers[].text.align` | string | nullable |
| `layers[].text.color` | string | nullable |
| `layers[].text.fontFamily` | string | nullable |
| `layers[].text.fontSize` | number (double) |  |
| `layers[].text.fontWeight` | integer (int32) |  |
| `layers[].text.letterSpacing` | number (double) |  |
| `layers[].text.lineHeight` | number (double) |  |
| `layers[].text.maxWidth` | number (double) | nullable |
| `layers[].text.shadow` | PublicPictureShadow |  |
| `layers[].text.stroke` | PublicPictureStroke |  |
| `layers[].text.text` | string | nullable |
| `layers[].text.uppercase` | boolean |  |
| `layers[].transform` | PublicPictureTransform |  |
| `layers[].transform.flipX` | boolean |  |
| `layers[].transform.flipY` | boolean |  |
| `layers[].transform.rotation` | number (double) |  |
| `layers[].transform.scale` | number (double) |  |
| `layers[].transform.x` | number (double) |  |
| `layers[].transform.y` | number (double) |  |
| `layers[].visible` | boolean |  |
| `layers[].width` | integer (int32) | nullable |
| `layers[].zOrder` | integer (int32) |  |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `revision` | integer (int32) |  |
| `sourceFileId` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "projectId": "8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55",
  "name": "Copy of Thumbnail",
  "sourceFileId": null,
  "revision": 1,
  "canvasWidth": 1280,
  "canvasHeight": 720,
  "backgroundColor": "#101820",
  "layers": [],
  "createdAt": "2026-01-01T10:00:00Z",
  "updatedAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.exports.create

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/exports`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `fileId` | string | nullable |
| `fileName` | string | nullable |

```json
{
  "fileId": "9e2c7b40-1d3a-4f5e-8a6b-7c8d9e0f1a2b",
  "fileName": "thumbnail.png"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/exports" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `file` | string | nullable |
| `fileId` | string | nullable |
| `height` | integer (int32) |  |
| `summary` | string | nullable |
| `width` | integer (int32) |  |

```json
{
  "fileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22",
  "file": "thumbnail.png",
  "width": 1280,
  "height": 720,
  "summary": "recorded an export of \"Thumbnail\""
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

## pictureDocuments.exports.list

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/exports`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/exports" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicPictureExportView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].fileId` | string | nullable |
| `data[].height` | integer (int32) |  |
| `data[].id` | string | nullable |
| `data[].revision` | integer (int32) |  |
| `data[].width` | integer (int32) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3d9c8f10-6e0a-4f6b-9a0c-6a1e2d3b4c5d",
      "fileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22",
      "width": 1280,
      "height": 720,
      "revision": 4,
      "createdAt": "2026-01-02T09:30:00Z"
    }
  ],
  "nextCursor": null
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

## pictureDocuments.get

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `backgroundColor` | string | nullable |
| `canvasHeight` | integer (int32) | nullable |
| `canvasWidth` | integer (int32) | nullable |
| `createdAt` | string (date-time) |  |
| `id` | string | nullable |
| `layers` | array of PublicPictureLayerView | nullable |
| `layers[].blendMode` | string | nullable |
| `layers[].createdAt` | string (date-time) |  |
| `layers[].crop` | PublicPictureCrop |  |
| `layers[].crop.h` | number (double) |  |
| `layers[].crop.w` | number (double) |  |
| `layers[].crop.x` | number (double) |  |
| `layers[].crop.y` | number (double) |  |
| `layers[].hasMatte` | boolean |  |
| `layers[].height` | integer (int32) | nullable |
| `layers[].id` | string | nullable |
| `layers[].kind` | string | nullable |
| `layers[].label` | string | nullable |
| `layers[].locked` | boolean |  |
| `layers[].mimeType` | string | nullable |
| `layers[].opacity` | number (double) |  |
| `layers[].role` | string | nullable |
| `layers[].sourceFileId` | string | nullable |
| `layers[].text` | PublicPictureText |  |
| `layers[].text.align` | string | nullable |
| `layers[].text.color` | string | nullable |
| `layers[].text.fontFamily` | string | nullable |
| `layers[].text.fontSize` | number (double) |  |
| `layers[].text.fontWeight` | integer (int32) |  |
| `layers[].text.letterSpacing` | number (double) |  |
| `layers[].text.lineHeight` | number (double) |  |
| `layers[].text.maxWidth` | number (double) | nullable |
| `layers[].text.shadow` | PublicPictureShadow |  |
| `layers[].text.stroke` | PublicPictureStroke |  |
| `layers[].text.text` | string | nullable |
| `layers[].text.uppercase` | boolean |  |
| `layers[].transform` | PublicPictureTransform |  |
| `layers[].transform.flipX` | boolean |  |
| `layers[].transform.flipY` | boolean |  |
| `layers[].transform.rotation` | number (double) |  |
| `layers[].transform.scale` | number (double) |  |
| `layers[].transform.x` | number (double) |  |
| `layers[].transform.y` | number (double) |  |
| `layers[].visible` | boolean |  |
| `layers[].width` | integer (int32) | nullable |
| `layers[].zOrder` | integer (int32) |  |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `revision` | integer (int32) |  |
| `sourceFileId` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "projectId": "8c9c6b0a-7b0e-4f0a-b1a4-3a6c1d2e4f55",
  "name": "Thumbnail",
  "sourceFileId": null,
  "revision": 1,
  "canvasWidth": 1280,
  "canvasHeight": 720,
  "backgroundColor": "#101820",
  "layers": [],
  "createdAt": "2026-01-01T10:00:00Z",
  "updatedAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.graphics.create

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `estimateToken` | string | nullable |
| `height` | integer (int32) | nullable |
| `placement` | string | nullable |
| `revisesLayerId` | string | nullable |
| `width` | integer (int32) | nullable |

```json
{
  "description": "SALE 50%",
  "placement": "top-right",
  "estimateToken": "8f1c0e2a"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/graphics" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `graphicId` | string | nullable |
| `status` | string | nullable |
| `summary` | string | nullable |

```json
{
  "graphicId": "3e8a1f40-2b5c-4d77-8a10-9c4f2b6d7e01",
  "status": "queued",
  "summary": "started designing a graphic"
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

## pictureDocuments.graphics.get

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics/{graphicId}`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `graphicId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/graphics/$GRAPHIC_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `documentId` | string | nullable |
| `frameHeight` | integer (int32) |  |
| `frameWidth` | integer (int32) |  |
| `id` | string | nullable |
| `layerId` | string | nullable |
| `placement` | string | nullable |
| `revisesLayerId` | string | nullable |
| `status` | string | nullable |
| `summary` | string | nullable |

```json
{
  "id": "3e8a1f40-2b5c-4d77-8a10-9c4f2b6d7e01",
  "documentId": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
  "status": "completed",
  "description": "SALE 50%",
  "frameWidth": 512,
  "frameHeight": 256,
  "placement": "top-right",
  "revisesLayerId": null,
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "summary": "Designed a sale badge"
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

## pictureDocuments.graphics.quote

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/graphics/quote`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `estimateToken` | string | nullable |
| `height` | integer (int32) | nullable |
| `placement` | string | nullable |
| `revisesLayerId` | string | nullable |
| `width` | integer (int32) | nullable |

```json
{
  "description": "SALE 50%",
  "placement": "top-right"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/graphics/quote" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `estimateToken` | string | nullable |
| `estimatedCost` | PublicCreditEstimate |  |
| `estimatedCost.credits` | number (double) | nullable |
| `estimatedCost.highCredits` | number (double) | nullable |
| `estimatedCost.lowCredits` | number (double) | nullable |
| `estimatedCost.note` | string | nullable |
| `estimatedCost.requiredCredits` | number (double) | nullable |
| `needsVerifiedEmail` | boolean | nullable |
| `paid` | boolean |  |
| `summary` | string | nullable |

```json
{
  "summary": "Run erase on \"Photo\".",
  "estimatedCost": {
    "credits": 0.5,
    "lowCredits": null,
    "highCredits": null,
    "requiredCredits": null,
    "note": "About 0.5 credits per run."
  },
  "estimateToken": "8f1c0e2a",
  "paid": true,
  "needsVerifiedEmail": null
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

## pictureDocuments.layers.addFromFile

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/from-file`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `fileId` | string | nullable |
| `label` | string | nullable |
| `role` | string | nullable |

```json
{
  "fileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22",
  "role": "overlay",
  "label": "logo.png"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/from-file" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `blendMode` | string | nullable |
| `createdAt` | string (date-time) |  |
| `crop` | PublicPictureCrop |  |
| `crop.h` | number (double) |  |
| `crop.w` | number (double) |  |
| `crop.x` | number (double) |  |
| `crop.y` | number (double) |  |
| `hasMatte` | boolean |  |
| `height` | integer (int32) | nullable |
| `id` | string | nullable |
| `kind` | string | nullable |
| `label` | string | nullable |
| `locked` | boolean |  |
| `mimeType` | string | nullable |
| `opacity` | number (double) |  |
| `role` | string | nullable |
| `sourceFileId` | string | nullable |
| `text` | PublicPictureText |  |
| `text.align` | string | nullable |
| `text.color` | string | nullable |
| `text.fontFamily` | string | nullable |
| `text.fontSize` | number (double) |  |
| `text.fontWeight` | integer (int32) |  |
| `text.letterSpacing` | number (double) |  |
| `text.lineHeight` | number (double) |  |
| `text.maxWidth` | number (double) | nullable |
| `text.shadow` | PublicPictureShadow |  |
| `text.shadow.blur` | number (double) |  |
| `text.shadow.color` | string | nullable |
| `text.shadow.offsetX` | number (double) |  |
| `text.shadow.offsetY` | number (double) |  |
| `text.stroke` | PublicPictureStroke |  |
| `text.stroke.color` | string | nullable |
| `text.stroke.width` | number (double) |  |
| `text.text` | string | nullable |
| `text.uppercase` | boolean |  |
| `transform` | PublicPictureTransform |  |
| `transform.flipX` | boolean |  |
| `transform.flipY` | boolean |  |
| `transform.rotation` | number (double) |  |
| `transform.scale` | number (double) |  |
| `transform.x` | number (double) |  |
| `transform.y` | number (double) |  |
| `visible` | boolean |  |
| `width` | integer (int32) | nullable |
| `zOrder` | integer (int32) |  |

```json
{
  "id": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "zOrder": 4,
  "role": "overlay",
  "kind": "image",
  "label": "logo.png",
  "sourceFileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22",
  "mimeType": "image/png",
  "width": 200,
  "height": 100,
  "opacity": 1,
  "transform": {
    "x": 0,
    "y": 0,
    "scale": 1,
    "rotation": 0,
    "flipX": false,
    "flipY": false
  },
  "visible": true,
  "locked": false,
  "blendMode": "normal",
  "text": null,
  "hasMatte": false,
  "crop": null,
  "createdAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.layers.addText

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/text`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `label` | string | nullable |
| `role` | string | nullable |
| `text` | PublicPictureText |  |
| `text.align` | string | nullable |
| `text.color` | string | nullable |
| `text.fontFamily` | string | nullable |
| `text.fontSize` | number (double) |  |
| `text.fontWeight` | integer (int32) |  |
| `text.letterSpacing` | number (double) |  |
| `text.lineHeight` | number (double) |  |
| `text.maxWidth` | number (double) | nullable |
| `text.shadow` | PublicPictureShadow |  |
| `text.shadow.blur` | number (double) |  |
| `text.shadow.color` | string | nullable |
| `text.shadow.offsetX` | number (double) |  |
| `text.shadow.offsetY` | number (double) |  |
| `text.stroke` | PublicPictureStroke |  |
| `text.stroke.color` | string | nullable |
| `text.stroke.width` | number (double) |  |
| `text.text` | string | nullable |
| `text.uppercase` | boolean |  |
| `transform` | PublicPictureTransform |  |
| `transform.flipX` | boolean |  |
| `transform.flipY` | boolean |  |
| `transform.rotation` | number (double) |  |
| `transform.scale` | number (double) |  |
| `transform.x` | number (double) |  |
| `transform.y` | number (double) |  |

```json
{
  "text": {
    "text": "Launch day",
    "fontSize": 96,
    "color": "#ffffff"
  },
  "role": "overlay"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/text" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `blendMode` | string | nullable |
| `createdAt` | string (date-time) |  |
| `crop` | PublicPictureCrop |  |
| `crop.h` | number (double) |  |
| `crop.w` | number (double) |  |
| `crop.x` | number (double) |  |
| `crop.y` | number (double) |  |
| `hasMatte` | boolean |  |
| `height` | integer (int32) | nullable |
| `id` | string | nullable |
| `kind` | string | nullable |
| `label` | string | nullable |
| `locked` | boolean |  |
| `mimeType` | string | nullable |
| `opacity` | number (double) |  |
| `role` | string | nullable |
| `sourceFileId` | string | nullable |
| `text` | PublicPictureText |  |
| `text.align` | string | nullable |
| `text.color` | string | nullable |
| `text.fontFamily` | string | nullable |
| `text.fontSize` | number (double) |  |
| `text.fontWeight` | integer (int32) |  |
| `text.letterSpacing` | number (double) |  |
| `text.lineHeight` | number (double) |  |
| `text.maxWidth` | number (double) | nullable |
| `text.shadow` | PublicPictureShadow |  |
| `text.shadow.blur` | number (double) |  |
| `text.shadow.color` | string | nullable |
| `text.shadow.offsetX` | number (double) |  |
| `text.shadow.offsetY` | number (double) |  |
| `text.stroke` | PublicPictureStroke |  |
| `text.stroke.color` | string | nullable |
| `text.stroke.width` | number (double) |  |
| `text.text` | string | nullable |
| `text.uppercase` | boolean |  |
| `transform` | PublicPictureTransform |  |
| `transform.flipX` | boolean |  |
| `transform.flipY` | boolean |  |
| `transform.rotation` | number (double) |  |
| `transform.scale` | number (double) |  |
| `transform.x` | number (double) |  |
| `transform.y` | number (double) |  |
| `visible` | boolean |  |
| `width` | integer (int32) | nullable |
| `zOrder` | integer (int32) |  |

```json
{
  "id": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "zOrder": 2,
  "role": "overlay",
  "kind": "text",
  "label": "Title",
  "sourceFileId": null,
  "mimeType": "image/png",
  "width": null,
  "height": null,
  "opacity": 1,
  "transform": {
    "x": 0,
    "y": 0,
    "scale": 1,
    "rotation": 0,
    "flipX": false,
    "flipY": false
  },
  "visible": true,
  "locked": false,
  "blendMode": "normal",
  "text": {
    "text": "Launch day",
    "fontFamily": "Chakra Petch",
    "fontWeight": 700,
    "fontSize": 96,
    "lineHeight": 1.05,
    "letterSpacing": 0,
    "align": "left",
    "color": "#ffffff",
    "stroke": null,
    "shadow": null,
    "maxWidth": null,
    "uppercase": false
  },
  "hasMatte": false,
  "crop": null,
  "createdAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.layers.delete

`DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `layerId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/$LAYER_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `deleted` | boolean |  |
| `layerId` | string | nullable |

```json
{
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "deleted": true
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

## pictureDocuments.layers.deleteMany

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/delete`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `layerIds` | array of string | nullable |

```json
{
  "layerIds": [
    "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/delete" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `deleted` | array of string | nullable |

```json
{
  "deleted": [
    "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"
  ]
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

## pictureDocuments.layers.edit

`PATCH /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `layerId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) | nullable |
| `blendMode` | string | nullable |
| `crop` | PublicPictureCrop |  |
| `crop.h` | number (double) |  |
| `crop.w` | number (double) |  |
| `crop.x` | number (double) |  |
| `crop.y` | number (double) |  |
| `label` | string | nullable |
| `locked` | boolean | nullable |
| `opacity` | number (double) | nullable |
| `role` | string | nullable |
| `text` | PublicPictureText |  |
| `text.align` | string | nullable |
| `text.color` | string | nullable |
| `text.fontFamily` | string | nullable |
| `text.fontSize` | number (double) |  |
| `text.fontWeight` | integer (int32) |  |
| `text.letterSpacing` | number (double) |  |
| `text.lineHeight` | number (double) |  |
| `text.maxWidth` | number (double) | nullable |
| `text.shadow` | PublicPictureShadow |  |
| `text.shadow.blur` | number (double) |  |
| `text.shadow.color` | string | nullable |
| `text.shadow.offsetX` | number (double) |  |
| `text.shadow.offsetY` | number (double) |  |
| `text.stroke` | PublicPictureStroke |  |
| `text.stroke.color` | string | nullable |
| `text.stroke.width` | number (double) |  |
| `text.text` | string | nullable |
| `text.uppercase` | boolean |  |
| `transform` | PublicPictureTransform |  |
| `transform.flipX` | boolean |  |
| `transform.flipY` | boolean |  |
| `transform.rotation` | number (double) |  |
| `transform.scale` | number (double) |  |
| `transform.x` | number (double) |  |
| `transform.y` | number (double) |  |
| `visible` | boolean | nullable |
| `zOrder` | integer (int32) | nullable |

```json
{
  "opacity": 0.8,
  "visible": true
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/$LAYER_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `blendMode` | string | nullable |
| `createdAt` | string (date-time) |  |
| `crop` | PublicPictureCrop |  |
| `crop.h` | number (double) |  |
| `crop.w` | number (double) |  |
| `crop.x` | number (double) |  |
| `crop.y` | number (double) |  |
| `hasMatte` | boolean |  |
| `height` | integer (int32) | nullable |
| `id` | string | nullable |
| `kind` | string | nullable |
| `label` | string | nullable |
| `locked` | boolean |  |
| `mimeType` | string | nullable |
| `opacity` | number (double) |  |
| `role` | string | nullable |
| `sourceFileId` | string | nullable |
| `text` | PublicPictureText |  |
| `text.align` | string | nullable |
| `text.color` | string | nullable |
| `text.fontFamily` | string | nullable |
| `text.fontSize` | number (double) |  |
| `text.fontWeight` | integer (int32) |  |
| `text.letterSpacing` | number (double) |  |
| `text.lineHeight` | number (double) |  |
| `text.maxWidth` | number (double) | nullable |
| `text.shadow` | PublicPictureShadow |  |
| `text.shadow.blur` | number (double) |  |
| `text.shadow.color` | string | nullable |
| `text.shadow.offsetX` | number (double) |  |
| `text.shadow.offsetY` | number (double) |  |
| `text.stroke` | PublicPictureStroke |  |
| `text.stroke.color` | string | nullable |
| `text.stroke.width` | number (double) |  |
| `text.text` | string | nullable |
| `text.uppercase` | boolean |  |
| `transform` | PublicPictureTransform |  |
| `transform.flipX` | boolean |  |
| `transform.flipY` | boolean |  |
| `transform.rotation` | number (double) |  |
| `transform.scale` | number (double) |  |
| `transform.x` | number (double) |  |
| `transform.y` | number (double) |  |
| `visible` | boolean |  |
| `width` | integer (int32) | nullable |
| `zOrder` | integer (int32) |  |

```json
{
  "id": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "zOrder": 2,
  "role": "overlay",
  "kind": "text",
  "label": "Title",
  "sourceFileId": null,
  "mimeType": "image/png",
  "width": null,
  "height": null,
  "opacity": 1,
  "transform": {
    "x": 0,
    "y": 0,
    "scale": 1,
    "rotation": 0,
    "flipX": false,
    "flipY": false
  },
  "visible": true,
  "locked": false,
  "blendMode": "normal",
  "text": {
    "text": "Launch day",
    "fontFamily": "Chakra Petch",
    "fontWeight": 700,
    "fontSize": 96,
    "lineHeight": 1.05,
    "letterSpacing": 0,
    "align": "left",
    "color": "#ffffff",
    "stroke": null,
    "shadow": null,
    "maxWidth": null,
    "uppercase": false
  },
  "hasMatte": false,
  "crop": null,
  "createdAt": "2026-01-01T10:00:00Z"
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

## pictureDocuments.layers.image

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/image`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `layerId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/$LAYER_ID/image" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## pictureDocuments.layers.matte.delete

`DELETE /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `layerId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/$LAYER_ID/matte" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `hasMatte` | boolean |  |
| `layerId` | string | nullable |
| `summary` | string | nullable |

```json
{
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "hasMatte": false,
  "summary": "removed the mask of \"Photo\""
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

## pictureDocuments.layers.matte.set

`PUT /api/public/v1/projects/{projectId}/picture-documents/{documentId}/layers/{layerId}/matte`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |
| `layerId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `fileId` | string | nullable |

```json
{
  "fileId": "0a7d4a1e-39a8-4c44-8d6f-5a0d5b1c9e22"
}
```

Request

```bash
curl -s -X PUT "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/layers/$LAYER_ID/matte" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `hasMatte` | boolean |  |
| `layerId` | string | nullable |
| `summary` | string | nullable |

```json
{
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "hasMatte": true,
  "summary": "masked \"Photo\" with \"mask.png\""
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

## pictureDocuments.list

`GET /api/public/v1/projects/{projectId}/picture-documents`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicPictureSummaryView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].id` | string | nullable |
| `data[].layerCount` | integer (int32) |  |
| `data[].name` | string | nullable |
| `data[].revision` | integer (int32) |  |
| `data[].sourceFileId` | string | nullable |
| `data[].updatedAt` | string (date-time) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "5b0f3d1e-2f6e-4f54-9a43-0d6f6c2f0a11",
      "name": "Thumbnail",
      "sourceFileId": null,
      "revision": 4,
      "layerCount": 3,
      "createdAt": "2026-01-01T10:00:00Z",
      "updatedAt": "2026-01-02T09:30:00Z"
    }
  ],
  "nextCursor": null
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

## pictureDocuments.look

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/look`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `layerId` | string | nullable |
| `question` | string | nullable |

```json
{
  "question": "What is in this picture?"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/look" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `answer` | string | nullable |
| `layer` | string | nullable |
| `layerId` | string | nullable |
| `model` | string | nullable |
| `truncated` | boolean |  |

```json
{
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "layer": "Photo",
  "model": "vision",
  "answer": "A person at a desk.",
  "truncated": false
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
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## pictureDocuments.operations.quote

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/operations/quote`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `area` | PublicPictureArea |  |
| `area.bottom` | number (double) |  |
| `area.left` | number (double) |  |
| `area.right` | number (double) |  |
| `area.top` | number (double) |  |
| `bottom` | integer (int32) | nullable |
| `estimateToken` | string | nullable |
| `factor` | integer (int32) | nullable |
| `height` | integer (int32) | nullable |
| `layerId` | string | nullable |
| `left` | integer (int32) | nullable |
| `prompt` | string | nullable |
| `referenceFileIds` | array of string | nullable |
| `right` | integer (int32) | nullable |
| `subjects` | array of string | nullable |
| `tool` | string | nullable |
| `top` | integer (int32) | nullable |
| `width` | integer (int32) | nullable |

```json
{
  "tool": "erase",
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "area": {
    "left": 0.1,
    "top": 0.1,
    "right": 0.4,
    "bottom": 0.4
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/operations/quote" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `estimateToken` | string | nullable |
| `estimatedCost` | PublicCreditEstimate |  |
| `estimatedCost.credits` | number (double) | nullable |
| `estimatedCost.highCredits` | number (double) | nullable |
| `estimatedCost.lowCredits` | number (double) | nullable |
| `estimatedCost.note` | string | nullable |
| `estimatedCost.requiredCredits` | number (double) | nullable |
| `needsVerifiedEmail` | boolean | nullable |
| `paid` | boolean |  |
| `summary` | string | nullable |

```json
{
  "summary": "Run erase on \"Photo\".",
  "estimatedCost": {
    "credits": 0.5,
    "lowCredits": null,
    "highCredits": null,
    "requiredCredits": null,
    "note": "About 0.5 credits per run."
  },
  "estimateToken": "8f1c0e2a",
  "paid": true,
  "needsVerifiedEmail": null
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

## pictureDocuments.operations.run

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/operations`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `allowMediaEgress` | boolean | nullable |
| `area` | PublicPictureArea |  |
| `area.bottom` | number (double) |  |
| `area.left` | number (double) |  |
| `area.right` | number (double) |  |
| `area.top` | number (double) |  |
| `bottom` | integer (int32) | nullable |
| `estimateToken` | string | nullable |
| `factor` | integer (int32) | nullable |
| `height` | integer (int32) | nullable |
| `layerId` | string | nullable |
| `left` | integer (int32) | nullable |
| `prompt` | string | nullable |
| `referenceFileIds` | array of string | nullable |
| `right` | integer (int32) | nullable |
| `subjects` | array of string | nullable |
| `tool` | string | nullable |
| `top` | integer (int32) | nullable |
| `width` | integer (int32) | nullable |

```json
{
  "tool": "erase",
  "layerId": "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10",
  "area": {
    "left": 0.1,
    "top": 0.1,
    "right": 0.4,
    "bottom": 0.4
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/operations" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `layerIds` | array of string | nullable |
| `notice` | string | nullable |
| `summary` | string | nullable |

```json
{
  "summary": "ran erase on \"Photo\"",
  "layerIds": [
    "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"
  ],
  "notice": null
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

## pictureDocuments.ops.apply

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/ops`

Scopes: `projects.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `baseRevision` | integer (int32) | nullable |
| `ops` | array of PictureOp | nullable |
| `ops[].align` | string | nullable. Text only: left, center or right. |
| `ops[].backgroundColor` | string | nullable. setCanvas: a CSS colour, or an empty string to clear it. |
| `ops[].blendMode` | string | nullable. normal, multiply, screen, overlay, darken, lighten, soft-light, hard-light or difference. |
| `ops[].color` | string | nullable. Text only: a CSS colour. |
| `ops[].crop` | PictureOpCrop |  |
| `ops[].crop.h` | number (double) |  |
| `ops[].crop.w` | number (double) |  |
| `ops[].crop.x` | number (double) |  |
| `ops[].crop.y` | number (double) |  |
| `ops[].flipX` | boolean | nullable |
| `ops[].flipY` | boolean | nullable |
| `ops[].fontFamily` | string | nullable |
| `ops[].fontSize` | number (double) | nullable. Text only: 8 to 600. |
| `ops[].fontWeight` | integer (int32) | nullable. Text only: 100 to 900. |
| `ops[].height` | number (double) | nullable. setCanvas only: the canvas height, with width. |
| `ops[].layer` | string | nullable. The layer's name as DescribePictureDocument shows it. For addText it is the NEW layer's name (default: its first words). Must name exactly one layer. |
| `ops[].letterSpacing` | number (double) | nullable. Text only: extra space between letters in pixels. |
| `ops[].lineHeight` | number (double) | nullable. Text only: line height as a multiple of the font size. |
| `ops[].locked` | boolean | nullable |
| `ops[].maxWidth` | number (double) | nullable. addText only: the width in pixels at which the words wrap. |
| `ops[].name` | string | nullable. setCanvas: the picture's new name. |
| `ops[].op` | string | nullable. setCanvas, addText, editLayer, deleteLayer or reorder. |
| `ops[].opacity` | number (double) | nullable. 0 to 1. |
| `ops[].position` | integer (int32) | nullable. Stacking position, 1 = at the very back. Used by editLayer, addText and reorder. |
| `ops[].rename` | string | nullable. editLayer only: the layer's new name. |
| `ops[].role` | string | nullable. background, subject or overlay. |
| `ops[].rotation` | number (double) | nullable. Degrees clockwise about the layer's centre. |
| `ops[].scale` | number (double) | nullable. Uniform size multiplier of the layer's own pixels (1 = natural size). |
| `ops[].shadow` | PictureOpShadow |  |
| `ops[].shadow.blur` | number (double) |  |
| `ops[].shadow.color` | string | nullable |
| `ops[].shadow.offsetX` | number (double) |  |
| `ops[].shadow.offsetY` | number (double) |  |
| `ops[].strokeColor` | string | nullable |
| `ops[].strokeWidth` | number (double) | nullable. Text only: outline width 0 to 64 (0 removes it). |
| `ops[].text` | string | nullable. addText: the words (required). editLayer on a text layer: the new words. |
| `ops[].uppercase` | boolean | nullable. Text only: show the words in capitals. |
| `ops[].visible` | boolean | nullable |
| `ops[].width` | number (double) | nullable. editLayer: width on the canvas in pixels (picture layers); setCanvas: the canvas width, with height. |
| `ops[].x` | number (double) | nullable. Canvas pixels of the layer's left edge. |
| `ops[].y` | number (double) | nullable. Canvas pixels of the layer's top edge. |

```json
{
  "baseRevision": 3,
  "ops": [
    {
      "op": "addText",
      "layer": "Title",
      "text": "Launch day",
      "fontSize": 96,
      "x": 80,
      "y": 120
    },
    {
      "op": "editLayer",
      "layer": "Photo",
      "opacity": 0.9,
      "crop": {
        "x": 0,
        "y": 0,
        "w": 1,
        "h": 0.8
      }
    },
    {
      "op": "reorder",
      "layer": "Title",
      "position": 5
    }
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/ops" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `inverse` | array of PictureOp | nullable |
| `inverse[].align` | string | nullable. Text only: left, center or right. |
| `inverse[].backgroundColor` | string | nullable. setCanvas: a CSS colour, or an empty string to clear it. |
| `inverse[].blendMode` | string | nullable. normal, multiply, screen, overlay, darken, lighten, soft-light, hard-light or difference. |
| `inverse[].color` | string | nullable. Text only: a CSS colour. |
| `inverse[].crop` | PictureOpCrop |  |
| `inverse[].crop.h` | number (double) |  |
| `inverse[].crop.w` | number (double) |  |
| `inverse[].crop.x` | number (double) |  |
| `inverse[].crop.y` | number (double) |  |
| `inverse[].flipX` | boolean | nullable |
| `inverse[].flipY` | boolean | nullable |
| `inverse[].fontFamily` | string | nullable |
| `inverse[].fontSize` | number (double) | nullable. Text only: 8 to 600. |
| `inverse[].fontWeight` | integer (int32) | nullable. Text only: 100 to 900. |
| `inverse[].height` | number (double) | nullable. setCanvas only: the canvas height, with width. |
| `inverse[].layer` | string | nullable. The layer's name as DescribePictureDocument shows it. For addText it is the NEW layer's name (default: its first words). Must name exactly one layer. |
| `inverse[].letterSpacing` | number (double) | nullable. Text only: extra space between letters in pixels. |
| `inverse[].lineHeight` | number (double) | nullable. Text only: line height as a multiple of the font size. |
| `inverse[].locked` | boolean | nullable |
| `inverse[].maxWidth` | number (double) | nullable. addText only: the width in pixels at which the words wrap. |
| `inverse[].name` | string | nullable. setCanvas: the picture's new name. |
| `inverse[].op` | string | nullable. setCanvas, addText, editLayer, deleteLayer or reorder. |
| `inverse[].opacity` | number (double) | nullable. 0 to 1. |
| `inverse[].position` | integer (int32) | nullable. Stacking position, 1 = at the very back. Used by editLayer, addText and reorder. |
| `inverse[].rename` | string | nullable. editLayer only: the layer's new name. |
| `inverse[].role` | string | nullable. background, subject or overlay. |
| `inverse[].rotation` | number (double) | nullable. Degrees clockwise about the layer's centre. |
| `inverse[].scale` | number (double) | nullable. Uniform size multiplier of the layer's own pixels (1 = natural size). |
| `inverse[].shadow` | PictureOpShadow |  |
| `inverse[].shadow.blur` | number (double) |  |
| `inverse[].shadow.color` | string | nullable |
| `inverse[].shadow.offsetX` | number (double) |  |
| `inverse[].shadow.offsetY` | number (double) |  |
| `inverse[].strokeColor` | string | nullable |
| `inverse[].strokeWidth` | number (double) | nullable. Text only: outline width 0 to 64 (0 removes it). |
| `inverse[].text` | string | nullable. addText: the words (required). editLayer on a text layer: the new words. |
| `inverse[].uppercase` | boolean | nullable. Text only: show the words in capitals. |
| `inverse[].visible` | boolean | nullable |
| `inverse[].width` | number (double) | nullable. editLayer: width on the canvas in pixels (picture layers); setCanvas: the canvas width, with height. |
| `inverse[].x` | number (double) | nullable. Canvas pixels of the layer's left edge. |
| `inverse[].y` | number (double) | nullable. Canvas pixels of the layer's top edge. |
| `irreversible` | array of string | nullable |
| `previousRevision` | integer (int32) |  |
| `revision` | integer (int32) |  |
| `steps` | array of PublicPictureOpStep | nullable |
| `steps[].did` | string | nullable |
| `steps[].layer` | string | nullable |
| `steps[].op` | string | nullable |
| `steps[].step` | integer (int32) |  |
| `summary` | string | nullable |

```json
{
  "revision": 4,
  "previousRevision": 3,
  "summary": "applied 3 edits to \"Thumbnail\"",
  "steps": [
    {
      "step": 1,
      "op": "addText",
      "layer": "Title",
      "did": "added the text \"Launch day\""
    },
    {
      "step": 2,
      "op": "editLayer",
      "layer": "Photo",
      "did": "changed opacity, crop"
    },
    {
      "step": 3,
      "op": "reorder",
      "layer": "Title",
      "did": "moved \"Title\" to position 5"
    }
  ],
  "inverse": [
    {
      "op": "reorder",
      "layer": "Title",
      "position": 4
    },
    {
      "op": "editLayer",
      "layer": "Photo",
      "opacity": 1,
      "crop": {
        "x": 0,
        "y": 0,
        "w": 1,
        "h": 1
      }
    },
    {
      "op": "deleteLayer",
      "layer": "Title"
    }
  ],
  "irreversible": []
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

## pictureDocuments.subjects.cutOut

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/subjects`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `boxes` | array of PublicCutOutBox | nullable |
| `boxes[].xMax` | integer (int32) |  |
| `boxes[].xMin` | integer (int32) |  |
| `boxes[].yMax` | integer (int32) |  |
| `boxes[].yMin` | integer (int32) |  |
| `estimateToken` | string | nullable |
| `layerId` | string | nullable |
| `maxMasks` | integer (int32) | nullable |
| `points` | array of PublicCutOutPoint | nullable |
| `points[].label` | integer (int32) |  |
| `points[].x` | integer (int32) |  |
| `points[].y` | integer (int32) |  |
| `prompt` | string | nullable |
| `returnMultipleMasks` | boolean | nullable |

```json
{
  "prompt": "the car",
  "points": [
    {
      "x": 420,
      "y": 310,
      "label": 1
    }
  ],
  "boxes": [
    {
      "xMin": 100,
      "yMin": 80,
      "xMax": 900,
      "yMax": 600
    }
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/subjects" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `layerIds` | array of string | nullable |
| `notice` | string | nullable |
| `summary` | string | nullable |

```json
{
  "summary": "cut 1 subject layer out of \"Photo\"",
  "layerIds": [
    "c1f7a2d4-5a52-4a6c-8f3b-2c7a9e1d3b10"
  ],
  "notice": null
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

## pictureDocuments.subjects.quote

`POST /api/public/v1/projects/{projectId}/picture-documents/{documentId}/subjects/quote`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `boxes` | array of PublicCutOutBox | nullable |
| `boxes[].xMax` | integer (int32) |  |
| `boxes[].xMin` | integer (int32) |  |
| `boxes[].yMax` | integer (int32) |  |
| `boxes[].yMin` | integer (int32) |  |
| `estimateToken` | string | nullable |
| `layerId` | string | nullable |
| `maxMasks` | integer (int32) | nullable |
| `points` | array of PublicCutOutPoint | nullable |
| `points[].label` | integer (int32) |  |
| `points[].x` | integer (int32) |  |
| `points[].y` | integer (int32) |  |
| `prompt` | string | nullable |
| `returnMultipleMasks` | boolean | nullable |

```json
{
  "prompt": "the car",
  "points": [
    {
      "x": 420,
      "y": 310,
      "label": 1
    }
  ],
  "boxes": [
    {
      "xMin": 100,
      "yMin": 80,
      "xMax": 900,
      "yMax": 600
    }
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/subjects/quote" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `estimateToken` | string | nullable |
| `estimatedCost` | PublicCreditEstimate |  |
| `estimatedCost.credits` | number (double) | nullable |
| `estimatedCost.highCredits` | number (double) | nullable |
| `estimatedCost.lowCredits` | number (double) | nullable |
| `estimatedCost.note` | string | nullable |
| `estimatedCost.requiredCredits` | number (double) | nullable |
| `needsVerifiedEmail` | boolean | nullable |
| `paid` | boolean |  |
| `summary` | string | nullable |

```json
{
  "summary": "Run erase on \"Photo\".",
  "estimatedCost": {
    "credits": 0.5,
    "lowCredits": null,
    "highCredits": null,
    "requiredCredits": null,
    "note": "About 0.5 credits per run."
  },
  "estimateToken": "8f1c0e2a",
  "paid": true,
  "needsVerifiedEmail": null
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

## pictureDocuments.tools

`GET /api/public/v1/projects/{projectId}/picture-documents/{documentId}/tools`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `documentId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/picture-documents/$DOCUMENT_ID/tools" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `note` | string | nullable |
| `tools` | array of PublicPictureToolView | nullable |
| `tools[].available` | boolean |  |
| `tools[].estimatedCost` | PublicCreditEstimate |  |
| `tools[].estimatedCost.credits` | number (double) | nullable |
| `tools[].estimatedCost.highCredits` | number (double) | nullable |
| `tools[].estimatedCost.lowCredits` | number (double) | nullable |
| `tools[].estimatedCost.note` | string | nullable |
| `tools[].estimatedCost.requiredCredits` | number (double) | nullable |
| `tools[].needs` | string | nullable |
| `tools[].tool` | string | nullable |
| `tools[].unavailableBecause` | string | nullable |
| `tools[].what` | string | nullable |

```json
{
  "tools": [
    {
      "tool": "erase",
      "what": "Removes what is in an area of a picture layer.",
      "needs": "layerId and area",
      "available": true,
      "unavailableBecause": null,
      "estimatedCost": {
        "credits": 0.5,
        "lowCredits": null,
        "highCredits": null,
        "requiredCredits": null,
        "note": "About 0.5 credits per run."
      }
    }
  ],
  "note": "Every tool is a paid call."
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
