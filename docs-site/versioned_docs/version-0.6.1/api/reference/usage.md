---
title: "Usage"
sidebar_position: 23
description: "Every usage operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Usage

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## usage.get

`GET /api/public/v1/usage`

Scopes: `usage.read`

Request

```bash
curl -s -X GET "$REELBOLT/usage" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `allowanceIncludedCredits` | number (double) | nullable |
| `allowancePeriodEnd` | string (date-time) | nullable |
| `allowancePeriodStart` | string (date-time) | nullable |
| `allowanceUsedCredits` | number (double) | nullable |
| `available` | number (double) | nullable |
| `balance` | number (double) | nullable |
| `billingEnabled` | boolean |  |
| `plan` | string | nullable |
| `renewsAt` | string (date-time) | nullable |
| `reserved` | number (double) | nullable |

```json
{
  "billingEnabled": true,
  "balance": 1.5,
  "reserved": 1.5,
  "available": 1.5,
  "plan": "example",
  "renewsAt": "2026-12-06T10:00:00Z",
  "allowanceIncludedCredits": 1.5,
  "allowanceUsedCredits": 1.5,
  "allowancePeriodStart": "2026-12-06T10:00:00Z",
  "allowancePeriodEnd": "2026-12-06T10:00:00Z"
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
