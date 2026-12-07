---
title: "Templates"
sidebar_position: 21
description: "Every templates operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Templates

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## templates.get

`GET /api/public/v1/templates/{templateKey}`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `templateKey` | path | string | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/templates/$TEMPLATE_KEY" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `costClass` | string | nullable |
| `description` | string | nullable |
| `key` | string | nullable |
| `name` | string | nullable |
| `requiresUserInput` | boolean |  |

```json
{
  "key": "example",
  "name": "Example",
  "description": "Example text",
  "costClass": "example",
  "requiresUserInput": true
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

## templates.list

`GET /api/public/v1/templates`

Scopes: `workflows.read`

Request

```bash
curl -s -X GET "$REELBOLT/templates" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicTemplateView | nullable |
| `data[].costClass` | string | nullable |
| `data[].description` | string | nullable |
| `data[].key` | string | nullable |
| `data[].name` | string | nullable |
| `data[].requiresUserInput` | boolean |  |

```json
{
  "data": [
    {
      "key": "example",
      "name": "Example",
      "description": "Example text",
      "costClass": "example",
      "requiresUserInput": true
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
