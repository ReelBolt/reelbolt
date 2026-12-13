---
title: "Agents"
sidebar_position: 2
description: "Every agents operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Agents

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## agents.list

`GET /api/public/v1/agents`

Scopes: `workflows.read`

Request

```bash
curl -s -X GET "$REELBOLT/agents" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `[].agentType` | string | nullable |
| `[].color` | string | nullable |
| `[].description` | string | nullable |
| `[].generatesOutput` | boolean |  |
| `[].id` | string | nullable |
| `[].isBuiltIn` | boolean |  |
| `[].name` | string | nullable |
| `[].outputSchemaName` | string | nullable |

```json
[
  {
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "name": "Example",
    "description": "Example text",
    "agentType": "example",
    "isBuiltIn": true,
    "color": "example",
    "generatesOutput": true,
    "outputSchemaName": "example"
  }
]
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
