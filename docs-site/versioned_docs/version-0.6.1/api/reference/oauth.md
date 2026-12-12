---
title: "Sign-in tokens"
sidebar_position: 15
description: "Every sign-in tokens operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Sign-in tokens

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## oauth.deviceCode.create

`POST /api/public/v1/oauth/device/code`

Scopes: none

Request body (`application/x-www-form-urlencoded`)

| Field | Type | Notes |
| --- | --- | --- |
| `client_id` | string |  |
| `scope` | string |  |

```json
{
  "client_id": "reelbolt-cli",
  "scope": "projects.read files.read"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/oauth/device/code" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 The device and user codes to show the user.

| Field | Type | Notes |
| --- | --- | --- |
| `device_code` | string | nullable |
| `expires_in` | integer (int32) |  |
| `interval` | integer (int32) |  |
| `user_code` | string | nullable |
| `verification_uri` | string | nullable |
| `verification_uri_complete` | string | nullable |

```json
{
  "device_code": "example-device-code",
  "user_code": "ABCD-EFGH",
  "verification_uri": "https://app.example.com/api/public/v1/oauth/device",
  "verification_uri_complete": "https://app.example.com/api/public/v1/oauth/device?user_code=ABCD-EFGH",
  "expires_in": 600,
  "interval": 5
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 |  | A named OAuth refusal (invalid_request, invalid_grant, invalid_scope, authorization_pending, slow_down, access_denied, expired_token, unsupported_grant_type, unauthorized_client). |
| 401 | `invalid_client` | the client is not registered. |
| 429 | `too_many_requests` | carries Retry-After. |

## oauth.revoke

`POST /api/public/v1/oauth/revoke`

Scopes: none

Request body (`application/x-www-form-urlencoded`)

| Field | Type | Notes |
| --- | --- | --- |
| `client_id` | string |  |
| `token` | string |  |

```json
{
  "token": "rbr_example",
  "client_id": "reelbolt-cli"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/oauth/revoke" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 The token's family is revoked, or the token was unknown; the answer is always 200 with an empty body.

## oauth.token.create

`POST /api/public/v1/oauth/token`

Scopes: none

Request body (`application/x-www-form-urlencoded`)

| Field | Type | Notes |
| --- | --- | --- |
| `client_id` | string |  |
| `code` | string |  |
| `code_verifier` | string |  |
| `device_code` | string |  |
| `grant_type` | string |  |
| `redirect_uri` | string |  |
| `refresh_token` | string |  |
| `scope` | string |  |

```json
{
  "grant_type": "authorization_code",
  "code": "rbc_example",
  "redirect_uri": "http://127.0.0.1:53121/callback",
  "client_id": "reelbolt-cli",
  "code_verifier": "example-code-verifier"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/oauth/token" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 The issued token set.

| Field | Type | Notes |
| --- | --- | --- |
| `access_token` | string | nullable |
| `expires_in` | integer (int32) |  |
| `refresh_token` | string | nullable |
| `scope` | string | nullable |
| `token_type` | string | nullable |

```json
{
  "access_token": "rbo_example",
  "token_type": "Bearer",
  "expires_in": 3600,
  "refresh_token": "rbr_example",
  "scope": "projects.read files.read"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 |  | A named OAuth refusal (invalid_request, invalid_grant, invalid_scope, authorization_pending, slow_down, access_denied, expired_token, unsupported_grant_type, unauthorized_client). |
| 401 | `invalid_client` | the client is not registered. |
| 429 | `too_many_requests` | carries Retry-After. |
