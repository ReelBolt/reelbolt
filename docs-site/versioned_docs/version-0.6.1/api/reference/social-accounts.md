---
title: "Social accounts"
sidebar_position: 16
description: "Every social accounts operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Social accounts

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## socialAccounts.list

`GET /api/public/v1/social-accounts`

Scopes: `social.read`

Request

```bash
curl -s -X GET "$REELBOLT/social-accounts" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `[].id` | string | nullable |
| `[].name` | string | nullable |
| `[].platform` | string | nullable |
| `[].problem` | string | nullable |
| `[].status` | string | nullable |

```json
[
  {
    "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "platform": "example",
    "name": "Example",
    "status": "ok",
    "problem": "example"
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
