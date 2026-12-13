---
title: "Marketplace"
sidebar_position: 6
description: "Every marketplace operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Marketplace

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## marketplace.recipes.get

`GET /api/public/v1/marketplace/recipes/{recipeId}`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `recipeId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/marketplace/recipes/$RECIPE_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `authorLabel` | string | nullable |
| `category` | string | nullable |
| `community` | string | nullable |
| `copies` | integer (int32) |  |
| `costBadge` | string | nullable |
| `costNote` | string | nullable |
| `id` | string | nullable |
| `inputs` | array of PublicRecipeInputView | nullable |
| `inputs[].key` | string | nullable |
| `inputs[].kind` | string | nullable |
| `inputs[].label` | string | nullable |
| `language` | string | nullable |
| `openSlots` | array of PublicRecipeSlotView | nullable |
| `openSlots[].kind` | string | nullable |
| `openSlots[].label` | string | nullable |
| `openSlots[].stepOrder` | integer (int32) |  |
| `prompts` | array of PublicRecipePromptView | nullable |
| `prompts[].field` | string | nullable |
| `prompts[].stepOrder` | integer (int32) |  |
| `prompts[].text` | string | nullable |
| `rating` | number (double) | nullable |
| `ratingCount` | integer (int32) |  |
| `stepTypes` | array of string | nullable |
| `steps` | array of PublicRecipeStepView | nullable |
| `steps[].label` | string | nullable |
| `steps[].limits` | array of string | nullable |
| `steps[].order` | integer (int32) |  |
| `steps[].type` | string | nullable |
| `untrustedNote` | string | nullable |
| `version` | integer (int32) |  |

```json
{
  "untrustedNote": "example",
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "category": "example",
  "language": "example",
  "costBadge": "example",
  "costNote": "example",
  "authorLabel": "example",
  "copies": 1,
  "rating": 1.5,
  "ratingCount": 1,
  "version": 1,
  "stepTypes": [
    "example"
  ],
  "community": "example",
  "steps": [
    {
      "order": 1,
      "type": "example",
      "label": "example",
      "limits": [
        "example"
      ]
    }
  ],
  "prompts": [
    {
      "stepOrder": 1,
      "field": "example",
      "text": "example"
    }
  ],
  "openSlots": [
    {
      "kind": "example",
      "stepOrder": 1,
      "label": "example"
    }
  ],
  "inputs": [
    {
      "key": "example",
      "label": "example",
      "kind": "example"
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

## marketplace.recipes.list

`GET /api/public/v1/marketplace/recipes`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `query` | query | string | no |  |
| `category` | query | string | no |  |
| `cursor` | query | string | no |  |
| `limit` | query | integer (int32) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/marketplace/recipes" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `count` | integer (int32) |  |
| `nextCursor` | string | nullable |
| `recipes` | array of PublicRecipeCardView | nullable |
| `recipes[].authorLabel` | string | nullable |
| `recipes[].category` | string | nullable |
| `recipes[].community` | string | nullable |
| `recipes[].copies` | integer (int32) |  |
| `recipes[].costBadge` | string | nullable |
| `recipes[].id` | string | nullable |
| `recipes[].language` | string | nullable |
| `recipes[].rating` | number (double) | nullable |
| `recipes[].ratingCount` | integer (int32) |  |
| `recipes[].stepTypes` | array of string | nullable |
| `untrustedNote` | string | nullable |

```json
{
  "untrustedNote": "example",
  "count": 1,
  "recipes": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "category": "example",
      "language": "example",
      "costBadge": "example",
      "stepTypes": [
        "example"
      ],
      "authorLabel": "example",
      "copies": 1,
      "rating": 1.5,
      "ratingCount": 1,
      "community": "example"
    }
  ],
  "nextCursor": "eyJ2IjoxfQ"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
