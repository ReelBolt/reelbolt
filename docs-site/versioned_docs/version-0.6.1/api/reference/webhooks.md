---
title: "Webhooks"
sidebar_position: 25
description: "Every webhooks operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Webhooks

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## webhooks.create

`POST /api/public/v1/webhooks`

A replay does not repeat the secret (it is null and `secretRedacted` is true); rotate it if lost.

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `events` | array of string | nullable |
| `projectIds` | array of string (uuid) | nullable |
| `url` | string | nullable |

```json
{
  "url": "https://example.com/file",
  "description": "Example text",
  "events": [
    "example"
  ],
  "projectIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/webhooks" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `disabledReason` | string | nullable |
| `enabled` | boolean |  |
| `events` | array of string | nullable |
| `failingSince` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `lastSuccessAt` | string (date-time) | nullable |
| `projectIds` | array of string (uuid) | nullable |
| `secret` | string | nullable |
| `url` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "url": "https://example.com/file",
  "description": "Example text",
  "events": [
    "example"
  ],
  "projectIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ],
  "enabled": true,
  "disabledReason": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "lastSuccessAt": "2026-12-06T10:00:00Z",
  "failingSince": "2026-12-06T10:00:00Z",
  "secret": "example"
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

## webhooks.delete

`DELETE /api/public/v1/webhooks/{id}`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/webhooks/$ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 204 No Content

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## webhooks.deliveries.list

`GET /api/public/v1/webhooks/{id}/deliveries`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/webhooks/$ID/deliveries" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of WebhookDeliveryView | nullable |
| `data[].attempts` | integer (int32) |  |
| `data[].createdAt` | string (date-time) |  |
| `data[].deliveredAt` | string (date-time) | nullable |
| `data[].eventType` | string | nullable |
| `data[].id` | string | nullable |
| `data[].lastError` | string | nullable |
| `data[].lastStatusCode` | integer (int32) | nullable |
| `data[].nextAttemptAt` | string (date-time) | nullable |
| `data[].status` | string | nullable |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "eventType": "example",
      "status": "ok",
      "attempts": 1,
      "nextAttemptAt": "2026-12-06T10:00:00Z",
      "lastStatusCode": 1,
      "lastError": "example",
      "createdAt": "2026-12-06T10:00:00Z",
      "deliveredAt": "2026-12-06T10:00:00Z"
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

## webhooks.deliveries.redeliver

`POST /api/public/v1/webhooks/{id}/deliveries/{deliveryId}/redeliver`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |
| `deliveryId` | path | string | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request

```bash
curl -s -X POST "$REELBOLT/webhooks/$ID/deliveries/$DELIVERY_ID/redeliver" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `attempts` | integer (int32) |  |
| `createdAt` | string (date-time) |  |
| `deliveredAt` | string (date-time) | nullable |
| `eventType` | string | nullable |
| `id` | string | nullable |
| `lastError` | string | nullable |
| `lastStatusCode` | integer (int32) | nullable |
| `nextAttemptAt` | string (date-time) | nullable |
| `status` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "eventType": "example",
  "status": "ok",
  "attempts": 1,
  "nextAttemptAt": "2026-12-06T10:00:00Z",
  "lastStatusCode": 1,
  "lastError": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "deliveredAt": "2026-12-06T10:00:00Z"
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

## webhooks.get

`GET /api/public/v1/webhooks/{id}`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/webhooks/$ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `disabledReason` | string | nullable |
| `enabled` | boolean |  |
| `events` | array of string | nullable |
| `failingSince` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `lastSuccessAt` | string (date-time) | nullable |
| `projectIds` | array of string (uuid) | nullable |
| `secret` | string | nullable |
| `url` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "url": "https://example.com/file",
  "description": "Example text",
  "events": [
    "example"
  ],
  "projectIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ],
  "enabled": true,
  "disabledReason": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "lastSuccessAt": "2026-12-06T10:00:00Z",
  "failingSince": "2026-12-06T10:00:00Z",
  "secret": "example"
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

## webhooks.list

`GET /api/public/v1/webhooks`

Scopes: `webhooks.manage`

Request

```bash
curl -s -X GET "$REELBOLT/webhooks" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of WebhookEndpointView | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].description` | string | nullable |
| `data[].disabledReason` | string | nullable |
| `data[].enabled` | boolean |  |
| `data[].events` | array of string | nullable |
| `data[].failingSince` | string (date-time) | nullable |
| `data[].id` | string (uuid) |  |
| `data[].lastSuccessAt` | string (date-time) | nullable |
| `data[].projectIds` | array of string (uuid) | nullable |
| `data[].secret` | string | nullable |
| `data[].url` | string | nullable |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "url": "https://example.com/file",
      "description": "Example text",
      "events": [
        "example"
      ],
      "projectIds": [
        "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      ],
      "enabled": true,
      "disabledReason": "example",
      "createdAt": "2026-12-06T10:00:00Z",
      "lastSuccessAt": "2026-12-06T10:00:00Z",
      "failingSince": "2026-12-06T10:00:00Z",
      "secret": "example"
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
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## webhooks.rotateSecret

`POST /api/public/v1/webhooks/{id}/rotate-secret`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |
| `revokePrevious` | query | boolean | no |  |

Request

```bash
curl -s -X POST "$REELBOLT/webhooks/$ID/rotate-secret" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `secret` | string | nullable |

```json
{
  "secret": "example"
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

## webhooks.test

`POST /api/public/v1/webhooks/{id}/test`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request

```bash
curl -s -X POST "$REELBOLT/webhooks/$ID/test" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `attempts` | integer (int32) |  |
| `createdAt` | string (date-time) |  |
| `deliveredAt` | string (date-time) | nullable |
| `eventType` | string | nullable |
| `id` | string | nullable |
| `lastError` | string | nullable |
| `lastStatusCode` | integer (int32) | nullable |
| `nextAttemptAt` | string (date-time) | nullable |
| `status` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "eventType": "example",
  "status": "ok",
  "attempts": 1,
  "nextAttemptAt": "2026-12-06T10:00:00Z",
  "lastStatusCode": 1,
  "lastError": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "deliveredAt": "2026-12-06T10:00:00Z"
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

## webhooks.update

`PATCH /api/public/v1/webhooks/{id}`

Scopes: `webhooks.manage`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `id` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `description` | string | nullable |
| `enabled` | boolean | nullable |
| `events` | array of string | nullable |
| `projectIds` | array of string (uuid) | nullable |
| `url` | string | nullable |

```json
{
  "url": "https://example.com/file",
  "description": "Example text",
  "events": [
    "example"
  ],
  "projectIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ],
  "enabled": true
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/webhooks/$ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `disabledReason` | string | nullable |
| `enabled` | boolean |  |
| `events` | array of string | nullable |
| `failingSince` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `lastSuccessAt` | string (date-time) | nullable |
| `projectIds` | array of string (uuid) | nullable |
| `secret` | string | nullable |
| `url` | string | nullable |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "url": "https://example.com/file",
  "description": "Example text",
  "events": [
    "example"
  ],
  "projectIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ],
  "enabled": true,
  "disabledReason": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "lastSuccessAt": "2026-12-06T10:00:00Z",
  "failingSince": "2026-12-06T10:00:00Z",
  "secret": "example"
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
