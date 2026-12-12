---
title: "Styles"
sidebar_position: 20
description: "Every styles operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Styles

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## styles.list

`GET /api/public/v1/styles`

Scopes: `projects.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | query | string (uuid) | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/styles" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `presets` | array of PublicStylePresetView | nullable |
| `presets[].config` | StyleConfig |  |
| `presets[].config.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `presets[].config.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `presets[].config.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `presets[].config.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `presets[].config.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `presets[].config.language` | string | nullable |
| `presets[].config.music` | string: "Low", "Medium", "High" |  |
| `presets[].config.notes` | string | nullable |
| `presets[].config.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `presets[].config.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `presets[].config.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `presets[].description` | string | nullable |
| `presets[].key` | string | nullable |
| `presets[].name` | string | nullable |
| `presets[].suggestedFormat` | string | nullable |
| `styles` | array of PublicStyleView | nullable |
| `styles[].config` | StyleConfig |  |
| `styles[].config.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `styles[].config.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `styles[].config.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `styles[].config.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `styles[].config.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `styles[].config.language` | string | nullable |
| `styles[].config.music` | string: "Low", "Medium", "High" |  |
| `styles[].config.notes` | string | nullable |
| `styles[].config.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `styles[].config.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `styles[].config.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `styles[].createdAt` | string (date-time) |  |
| `styles[].description` | string | nullable |
| `styles[].id` | string | nullable |
| `styles[].name` | string | nullable |
| `styles[].projectId` | string | nullable |
| `styles[].updatedAt` | string (date-time) |  |

```json
{
  "presets": [
    {
      "key": "energetic",
      "name": "Energetic",
      "description": "Fast cuts",
      "config": {
        "Pacing": "Fast"
      },
      "suggestedFormat": "Vertical"
    }
  ],
  "styles": []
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

## styles.save

`POST /api/public/v1/styles`

Scopes: `projects.write`

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `config` | StyleConfig |  |
| `config.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `config.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `config.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `config.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `config.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `config.language` | string | nullable |
| `config.music` | string: "Low", "Medium", "High" |  |
| `config.notes` | string | nullable |
| `config.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `config.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `config.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `description` | string | nullable |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `styleId` | string | nullable |

```json
{
  "name": "Fast and bold",
  "description": "Short cuts, loud captions",
  "config": {
    "Pacing": "Fast"
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/styles" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `config` | StyleConfig |  |
| `config.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `config.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `config.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `config.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `config.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `config.language` | string | nullable |
| `config.music` | string: "Low", "Medium", "High" |  |
| `config.notes` | string | nullable |
| `config.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `config.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `config.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `name` | string | nullable |
| `projectId` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "0b8d5a52-7f55-4f0e-9a50-6f3c0a3d7e21",
  "name": "Fast and bold",
  "description": "Short cuts, loud captions",
  "projectId": null,
  "config": {
    "Pacing": "Fast",
    "Notes": "Keep it punchy"
  },
  "createdAt": "2026-01-01T10:00:00Z",
  "updatedAt": "2026-01-01T10:00:00Z"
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
