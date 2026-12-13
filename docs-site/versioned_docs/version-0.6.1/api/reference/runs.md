---
title: "Runs"
sidebar_position: 14
description: "Every runs operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Runs

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## runs.changeOptions

`GET /api/public/v1/projects/{projectId}/runs/{runId}/change-capabilities`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/change-capabilities" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `appInputs` | StepChangeAppInputsResponse |  |
| `appInputs.briefFields` | array of StepChangeBriefFieldResponse | nullable |
| `appInputs.briefFields[].field` | string | nullable |
| `appInputs.briefFields[].input` | AppManifestInput |  |
| `appInputs.briefFields[].key` | string | nullable |
| `appInputs.briefFields[].kind` | string | nullable |
| `appInputs.briefFields[].label` | string | nullable |
| `appInputs.briefFields[].notSupportedReason` | string | nullable |
| `appInputs.briefFields[].reasonCode` | string | nullable |
| `appInputs.briefFields[].role` | string | nullable |
| `appInputs.briefFields[].supported` | boolean |  |
| `appInputs.briefFields[].usedBy` | array of string | nullable |
| `appInputs.briefFields[].value` | any |  |
| `appInputs.briefFields[].valueText` | string | nullable |
| `appInputs.fields` | array of StepChangeAppInputFieldResponse | nullable |
| `appInputs.fields[].branchChangingValues` | array of any | nullable |
| `appInputs.fields[].decidesBranch` | boolean |  |
| `appInputs.fields[].input` | AppManifestInput |  |
| `appInputs.fields[].inputId` | string | nullable |
| `appInputs.fields[].label` | string | nullable |
| `appInputs.fields[].notSupportedReason` | string | nullable |
| `appInputs.fields[].reasonCode` | string | nullable |
| `appInputs.fields[].supported` | boolean |  |
| `appInputs.fields[].type` | string | nullable |
| `appInputs.fields[].usedBy` | array of string | nullable |
| `appInputs.fields[].value` | any |  |
| `appInputs.fields[].valueText` | string | nullable |
| `appInputs.workflowId` | string (uuid) | nullable |
| `executionId` | string (uuid) |  |
| `maxTargets` | integer (int32) |  |
| `runFinished` | boolean |  |
| `steps` | array of StepChangeStepCapabilityResponse | nullable |
| `steps[].allowsInstructionOnly` | boolean |  |
| `steps[].combinable` | boolean |  |
| `steps[].costNote` | string | nullable |
| `steps[].itemKind` | string | nullable |
| `steps[].items` | array of StepChangeItemResponse | nullable |
| `steps[].items[].durationSec` | number (double) | nullable |
| `steps[].items[].id` | string | nullable |
| `steps[].items[].status` | string | nullable |
| `steps[].items[].text` | string | nullable |
| `steps[].label` | string | nullable |
| `steps[].notSupportedReason` | string | nullable |
| `steps[].overrides` | array of StepChangeOverrideResponse | nullable |
| `steps[].overrides[].key` | string | nullable |
| `steps[].overrides[].max` | number (double) | nullable |
| `steps[].overrides[].maxEntries` | integer (int32) | nullable |
| `steps[].overrides[].maxLength` | integer (int32) | nullable |
| `steps[].overrides[].min` | number (double) | nullable |
| `steps[].overrides[].multiLine` | boolean |  |
| `steps[].overrides[].type` | string | nullable |
| `steps[].overrides[].values` | array of string | nullable |
| `steps[].route` | string | nullable |
| `steps[].stepOrder` | integer (int32) |  |
| `steps[].stepResultId` | string (uuid) |  |
| `steps[].stepType` | string | nullable |
| `steps[].supported` | boolean |  |

```json
{
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "runFinished": true,
  "steps": [
    {
      "stepOrder": 1,
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "stepType": "example",
      "label": "example",
      "supported": true,
      "notSupportedReason": "example",
      "route": "example",
      "itemKind": "example",
      "items": [
        {
          "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "status": "ok",
          "durationSec": 1.5,
          "text": "example"
        }
      ],
      "overrides": [
        {
          "key": "example",
          "type": "example",
          "min": 1.5,
          "max": 1.5,
          "maxLength": 1,
          "maxEntries": 1,
          "values": [],
          "multiLine": true
        }
      ],
      "costNote": "example",
      "allowsInstructionOnly": true,
      "combinable": true
    }
  ],
  "maxTargets": 1,
  "appInputs": {
    "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "fields": [
      {
        "inputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "label": "example",
        "type": "example",
        "value": {},
        "valueText": "example",
        "supported": true,
        "notSupportedReason": "example",
        "reasonCode": "example",
        "usedBy": [
          "example"
        ],
        "decidesBranch": true,
        "branchChangingValues": [
          {}
        ],
        "input": {
          "kind": "example",
          "field": "example",
          "role": "example",
          "label": "example",
          "default": {},
          "choices": [],
          "min": 1.5,
          "max": 1.5,
          "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "type": "example",
          "help": "example",
          "example": "example",
          "required": true,
          "maxLength": 1,
          "step": 1.5,
          "unit": "example",
          "options": [],
          "more": true,
          "showWhen": {
            "input": null,
            "equals": null
          },
          "capability": "example",
          "job": "example",
          "allowed": [],
          "recommended": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "agent": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "onLabel": "example",
          "offLabel": "example",
          "labelKey": "example",
          "helpKey": "example",
          "exampleKey": "example",
          "permission": "example"
        }
      }
    ],
    "briefFields": [
      {
        "key": "example",
        "kind": "example",
        "field": "example",
        "role": "example",
        "label": "example",
        "value": {},
        "valueText": "example",
        "supported": true,
        "notSupportedReason": "example",
        "reasonCode": "example",
        "usedBy": [
          "example"
        ],
        "input": {
          "kind": "example",
          "field": "example",
          "role": "example",
          "label": "example",
          "default": {},
          "choices": [],
          "min": 1.5,
          "max": 1.5,
          "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "type": "example",
          "help": "example",
          "example": "example",
          "required": true,
          "maxLength": 1,
          "step": 1.5,
          "unit": "example",
          "options": [],
          "more": true,
          "showWhen": {
            "input": null,
            "equals": null
          },
          "capability": "example",
          "job": "example",
          "allowed": [],
          "recommended": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "agent": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "onLabel": "example",
          "offLabel": "example",
          "labelKey": "example",
          "helpKey": "example",
          "exampleKey": "example",
          "permission": "example"
        }
      }
    ]
  }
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

## runs.changeRequests.create

`POST /api/public/v1/projects/{projectId}/runs/{runId}/change-requests`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `brief` | RunBrief |  |
| `brief.avatar` | RunBriefAvatar |  |
| `brief.avatar.avatarId` | string (uuid) | nullable |
| `brief.designSystem` | string | nullable |
| `brief.format` | string | nullable |
| `brief.inputs` | map of any | nullable |
| `brief.language` | string | nullable |
| `brief.lengthSec` | integer (int32) | nullable |
| `brief.notes` | string | nullable |
| `brief.overlayCardAudio` | string | nullable |
| `brief.pace` | string | nullable |
| `brief.resolution` | string | nullable |
| `brief.sourceFiles` | array of RunBriefSourceFiles | nullable |
| `brief.sourceFiles[].fileIds` | array of string (uuid) | nullable |
| `brief.sourceFiles[].role` | string: "Video", "Code", "Music", "Sfx", "Image", "Document", "InsertContent", "Overlay" |  |
| `brief.sourceLanguage` | string | nullable |
| `brief.style` | StyleConfig |  |
| `brief.style.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `brief.style.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `brief.style.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `brief.style.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `brief.style.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `brief.style.language` | string | nullable |
| `brief.style.music` | string: "Low", "Medium", "High" |  |
| `brief.style.notes` | string | nullable |
| `brief.style.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `brief.style.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `brief.style.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.styleId` | string (uuid) | nullable |
| `brief.stylePreset` | string | nullable |
| `brief.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.voice` | RunBriefVoice |  |
| `brief.voice.libraryVoiceId` | string (uuid) | nullable |
| `brief.voice.mode` | string: "None", "Narrated" |  |
| `brief.voice.projectVoiceId` | string (uuid) | nullable |
| `inputs` | map of any | nullable |
| `instruction` | string | nullable |
| `itemIds` | array of string | nullable |
| `overrides` | map of map of any | nullable |
| `stepOrder` | integer (int32) | nullable |
| `stepResultId` | string (uuid) | nullable |
| `targets` | array of StepChangeTargetRequest | nullable |
| `targets[].instruction` | string | nullable |
| `targets[].itemIds` | array of string | nullable |
| `targets[].overrides` | map of map of any | nullable |
| `targets[].stepOrder` | integer (int32) | nullable |
| `targets[].stepResultId` | string (uuid) | nullable |

```json
{
  "stepOrder": 1,
  "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "instruction": "example",
  "itemIds": [
    "example"
  ],
  "overrides": {
    "key": {}
  },
  "targets": [
    {
      "stepOrder": 1,
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "instruction": "example",
      "itemIds": [
        "example"
      ],
      "overrides": {
        "key": {}
      }
    }
  ],
  "inputs": {},
  "brief": {
    "language": "example",
    "sourceLanguage": "example",
    "lengthSec": 1,
    "format": "mp4",
    "resolution": "example",
    "stylePreset": "example",
    "styleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "style": {
      "pacing": "Slow",
      "storytelling": "Chronological",
      "editing": "JumpCuts",
      "tone": "Calm",
      "captions": "Clean",
      "color": "Natural",
      "music": "Low",
      "graphics": "None",
      "notes": "example",
      "language": "example",
      "dynamics": "Calm"
    },
    "tone": "Calm",
    "designSystem": "example",
    "voice": {
      "mode": "None",
      "projectVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "libraryVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "sourceFiles": [
      {
        "role": "Video",
        "fileIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ]
      }
    ],
    "notes": "example",
    "overlayCardAudio": "example",
    "avatar": {
      "avatarId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "inputs": {},
    "pace": "example"
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/change-requests" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `costCredits` | number (double) | nullable |
| `createdAt` | string (date-time) |  |
| `estimate` | StepChangeEstimateResponse |  |
| `estimate.affordable` | boolean |  |
| `estimate.balanceCredits` | number (double) | nullable |
| `estimate.billingEnabled` | boolean |  |
| `estimate.highCredits` | number (double) |  |
| `estimate.lowCredits` | number (double) |  |
| `estimate.requiredCredits` | number (double) |  |
| `estimate.targetExactCredits` | number (double) | nullable |
| `estimate.targetExactNote` | string | nullable |
| `executionId` | string (uuid) |  |
| `filmBase` | StepChangeFilmBaseResponse |  |
| `filmBase.label` | string | nullable |
| `filmBase.newerThanRun` | boolean |  |
| `filmBase.runVersionNumber` | integer (int32) | nullable |
| `filmBase.versionNumber` | integer (int32) |  |
| `id` | string (uuid) |  |
| `inputChanges` | array of StepChangeInputChangeResponse | nullable |
| `inputChanges[].after` | string | nullable |
| `inputChanges[].before` | string | nullable |
| `inputChanges[].inputId` | string | nullable |
| `inputChanges[].label` | string | nullable |
| `inputChanges[].type` | string | nullable |
| `inputChanges[].value` | any |  |
| `instruction` | string | nullable |
| `itemIds` | array of string | nullable |
| `plan` | StepChangePlanSummaryResponse |  |
| `plan.redone` | integer (int32) |  |
| `plan.reused` | integer (int32) |  |
| `plan.skipped` | integer (int32) |  |
| `replay` | StepChangeReplayResponse |  |
| `replay.steps` | array of StepChangeReplayStepResponse | nullable |
| `replay.steps[].disposition` | string | nullable |
| `replay.steps[].label` | string | nullable |
| `replay.steps[].reason` | string | nullable |
| `replay.steps[].stepOrder` | integer (int32) |  |
| `sourceExecutionId` | string (uuid) |  |
| `sourceWorkflowDefinitionId` | string (uuid) | nullable |
| `status` | string | nullable |
| `stepType` | string | nullable |
| `targetStepOrder` | integer (int32) |  |
| `targetStepResultId` | string (uuid) | nullable |
| `targets` | array of StepChangeTargetResponse | nullable |
| `targets[].instruction` | string | nullable |
| `targets[].itemIds` | array of string | nullable |
| `targets[].kind` | string | nullable |
| `targets[].stepLabel` | string | nullable |
| `targets[].stepOrder` | integer (int32) |  |
| `targets[].stepType` | string | nullable |
| `workflowDefinitionId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "sourceExecutionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "targetStepOrder": 1,
  "targetStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "stepType": "example",
  "instruction": "example",
  "itemIds": [
    "example"
  ],
  "status": "ok",
  "costCredits": 1.5,
  "createdAt": "2026-12-06T10:00:00Z",
  "estimate": {
    "billingEnabled": true,
    "lowCredits": 1.5,
    "highCredits": 1.5,
    "requiredCredits": 1.5,
    "balanceCredits": 1.5,
    "affordable": true,
    "targetExactCredits": 1.5,
    "targetExactNote": "example"
  },
  "replay": {
    "steps": [
      {
        "stepOrder": 1,
        "label": "example",
        "disposition": "example",
        "reason": "example"
      }
    ]
  },
  "plan": {
    "redone": 1,
    "reused": 1,
    "skipped": 1
  },
  "sourceWorkflowDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "targets": [
    {
      "stepOrder": 1,
      "stepLabel": "example",
      "stepType": "example",
      "itemIds": [
        "example"
      ],
      "instruction": "example",
      "kind": "example"
    }
  ],
  "filmBase": {
    "versionNumber": 1,
    "runVersionNumber": 1,
    "newerThanRun": true,
    "label": "example"
  },
  "inputChanges": [
    {
      "inputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "type": "example",
      "before": "example",
      "after": "example",
      "value": {}
    }
  ]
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

## runs.changeRequests.estimate

`POST /api/public/v1/projects/{projectId}/runs/{runId}/change-requests/estimate`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `brief` | RunBrief |  |
| `brief.avatar` | RunBriefAvatar |  |
| `brief.avatar.avatarId` | string (uuid) | nullable |
| `brief.designSystem` | string | nullable |
| `brief.format` | string | nullable |
| `brief.inputs` | map of any | nullable |
| `brief.language` | string | nullable |
| `brief.lengthSec` | integer (int32) | nullable |
| `brief.notes` | string | nullable |
| `brief.overlayCardAudio` | string | nullable |
| `brief.pace` | string | nullable |
| `brief.resolution` | string | nullable |
| `brief.sourceFiles` | array of RunBriefSourceFiles | nullable |
| `brief.sourceFiles[].fileIds` | array of string (uuid) | nullable |
| `brief.sourceFiles[].role` | string: "Video", "Code", "Music", "Sfx", "Image", "Document", "InsertContent", "Overlay" |  |
| `brief.sourceLanguage` | string | nullable |
| `brief.style` | StyleConfig |  |
| `brief.style.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `brief.style.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `brief.style.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `brief.style.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `brief.style.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `brief.style.language` | string | nullable |
| `brief.style.music` | string: "Low", "Medium", "High" |  |
| `brief.style.notes` | string | nullable |
| `brief.style.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `brief.style.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `brief.style.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.styleId` | string (uuid) | nullable |
| `brief.stylePreset` | string | nullable |
| `brief.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.voice` | RunBriefVoice |  |
| `brief.voice.libraryVoiceId` | string (uuid) | nullable |
| `brief.voice.mode` | string: "None", "Narrated" |  |
| `brief.voice.projectVoiceId` | string (uuid) | nullable |
| `inputs` | map of any | nullable |
| `instruction` | string | nullable |
| `itemIds` | array of string | nullable |
| `overrides` | map of map of any | nullable |
| `stepOrder` | integer (int32) | nullable |
| `stepResultId` | string (uuid) | nullable |
| `targets` | array of StepChangeTargetRequest | nullable |
| `targets[].instruction` | string | nullable |
| `targets[].itemIds` | array of string | nullable |
| `targets[].overrides` | map of map of any | nullable |
| `targets[].stepOrder` | integer (int32) | nullable |
| `targets[].stepResultId` | string (uuid) | nullable |

```json
{
  "stepOrder": 1,
  "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "instruction": "example",
  "itemIds": [
    "example"
  ],
  "overrides": {
    "key": {}
  },
  "targets": [
    {
      "stepOrder": 1,
      "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "instruction": "example",
      "itemIds": [
        "example"
      ],
      "overrides": {
        "key": {}
      }
    }
  ],
  "inputs": {},
  "brief": {
    "language": "example",
    "sourceLanguage": "example",
    "lengthSec": 1,
    "format": "mp4",
    "resolution": "example",
    "stylePreset": "example",
    "styleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "style": {
      "pacing": "Slow",
      "storytelling": "Chronological",
      "editing": "JumpCuts",
      "tone": "Calm",
      "captions": "Clean",
      "color": "Natural",
      "music": "Low",
      "graphics": "None",
      "notes": "example",
      "language": "example",
      "dynamics": "Calm"
    },
    "tone": "Calm",
    "designSystem": "example",
    "voice": {
      "mode": "None",
      "projectVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "libraryVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "sourceFiles": [
      {
        "role": "Video",
        "fileIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ]
      }
    ],
    "notes": "example",
    "overlayCardAudio": "example",
    "avatar": {
      "avatarId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "inputs": {},
    "pace": "example"
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/change-requests/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `estimate` | StepChangeEstimateResponse |  |
| `estimate.affordable` | boolean |  |
| `estimate.balanceCredits` | number (double) | nullable |
| `estimate.billingEnabled` | boolean |  |
| `estimate.highCredits` | number (double) |  |
| `estimate.lowCredits` | number (double) |  |
| `estimate.requiredCredits` | number (double) |  |
| `estimate.targetExactCredits` | number (double) | nullable |
| `estimate.targetExactNote` | string | nullable |
| `filmBase` | StepChangeFilmBaseResponse |  |
| `filmBase.label` | string | nullable |
| `filmBase.newerThanRun` | boolean |  |
| `filmBase.runVersionNumber` | integer (int32) | nullable |
| `filmBase.versionNumber` | integer (int32) |  |
| `inputChanges` | array of StepChangeInputChangeResponse | nullable |
| `inputChanges[].after` | string | nullable |
| `inputChanges[].before` | string | nullable |
| `inputChanges[].inputId` | string | nullable |
| `inputChanges[].label` | string | nullable |
| `inputChanges[].type` | string | nullable |
| `inputChanges[].value` | any |  |
| `replay` | StepChangeReplayResponse |  |
| `replay.steps` | array of StepChangeReplayStepResponse | nullable |
| `replay.steps[].disposition` | string | nullable |
| `replay.steps[].label` | string | nullable |
| `replay.steps[].reason` | string | nullable |
| `replay.steps[].stepOrder` | integer (int32) |  |
| `targets` | array of StepChangeTargetResponse | nullable |
| `targets[].instruction` | string | nullable |
| `targets[].itemIds` | array of string | nullable |
| `targets[].kind` | string | nullable |
| `targets[].stepLabel` | string | nullable |
| `targets[].stepOrder` | integer (int32) |  |
| `targets[].stepType` | string | nullable |

```json
{
  "estimate": {
    "billingEnabled": true,
    "lowCredits": 1.5,
    "highCredits": 1.5,
    "requiredCredits": 1.5,
    "balanceCredits": 1.5,
    "affordable": true,
    "targetExactCredits": 1.5,
    "targetExactNote": "example"
  },
  "replay": {
    "steps": [
      {
        "stepOrder": 1,
        "label": "example",
        "disposition": "example",
        "reason": "example"
      }
    ]
  },
  "targets": [
    {
      "stepOrder": 1,
      "stepLabel": "example",
      "stepType": "example",
      "itemIds": [
        "example"
      ],
      "instruction": "example",
      "kind": "example"
    }
  ],
  "filmBase": {
    "versionNumber": 1,
    "runVersionNumber": 1,
    "newerThanRun": true,
    "label": "example"
  },
  "inputChanges": [
    {
      "inputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "label": "example",
      "type": "example",
      "before": "example",
      "after": "example",
      "value": {}
    }
  ]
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

## runs.changeRequests.list

`GET /api/public/v1/projects/{projectId}/runs/{runId}/change-requests`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/change-requests" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `requests` | array of StepChangeRequestResponse | nullable |
| `requests[].costCredits` | number (double) | nullable |
| `requests[].createdAt` | string (date-time) |  |
| `requests[].estimate` | StepChangeEstimateResponse |  |
| `requests[].estimate.affordable` | boolean |  |
| `requests[].estimate.balanceCredits` | number (double) | nullable |
| `requests[].estimate.billingEnabled` | boolean |  |
| `requests[].estimate.highCredits` | number (double) |  |
| `requests[].estimate.lowCredits` | number (double) |  |
| `requests[].estimate.requiredCredits` | number (double) |  |
| `requests[].estimate.targetExactCredits` | number (double) | nullable |
| `requests[].estimate.targetExactNote` | string | nullable |
| `requests[].executionId` | string (uuid) |  |
| `requests[].filmBase` | StepChangeFilmBaseResponse |  |
| `requests[].filmBase.label` | string | nullable |
| `requests[].filmBase.newerThanRun` | boolean |  |
| `requests[].filmBase.runVersionNumber` | integer (int32) | nullable |
| `requests[].filmBase.versionNumber` | integer (int32) |  |
| `requests[].id` | string (uuid) |  |
| `requests[].inputChanges` | array of StepChangeInputChangeResponse | nullable |
| `requests[].inputChanges[].after` | string | nullable |
| `requests[].inputChanges[].before` | string | nullable |
| `requests[].inputChanges[].inputId` | string | nullable |
| `requests[].inputChanges[].label` | string | nullable |
| `requests[].inputChanges[].type` | string | nullable |
| `requests[].inputChanges[].value` | any |  |
| `requests[].instruction` | string | nullable |
| `requests[].itemIds` | array of string | nullable |
| `requests[].plan` | StepChangePlanSummaryResponse |  |
| `requests[].plan.redone` | integer (int32) |  |
| `requests[].plan.reused` | integer (int32) |  |
| `requests[].plan.skipped` | integer (int32) |  |
| `requests[].replay` | StepChangeReplayResponse |  |
| `requests[].replay.steps` | array of StepChangeReplayStepResponse | nullable |
| `requests[].sourceExecutionId` | string (uuid) |  |
| `requests[].sourceWorkflowDefinitionId` | string (uuid) | nullable |
| `requests[].status` | string | nullable |
| `requests[].stepType` | string | nullable |
| `requests[].targetStepOrder` | integer (int32) |  |
| `requests[].targetStepResultId` | string (uuid) | nullable |
| `requests[].targets` | array of StepChangeTargetResponse | nullable |
| `requests[].targets[].instruction` | string | nullable |
| `requests[].targets[].itemIds` | array of string | nullable |
| `requests[].targets[].kind` | string | nullable |
| `requests[].targets[].stepLabel` | string | nullable |
| `requests[].targets[].stepOrder` | integer (int32) |  |
| `requests[].targets[].stepType` | string | nullable |
| `requests[].workflowDefinitionId` | string (uuid) |  |

```json
{
  "requests": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "workflowDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "sourceExecutionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "targetStepOrder": 1,
      "targetStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "stepType": "example",
      "instruction": "example",
      "itemIds": [
        "example"
      ],
      "status": "ok",
      "costCredits": 1.5,
      "createdAt": "2026-12-06T10:00:00Z",
      "estimate": {
        "billingEnabled": true,
        "lowCredits": 1.5,
        "highCredits": 1.5,
        "requiredCredits": 1.5,
        "balanceCredits": 1.5,
        "affordable": true,
        "targetExactCredits": 1.5,
        "targetExactNote": "example"
      },
      "replay": {
        "steps": [
          {
            "stepOrder": null,
            "label": null,
            "disposition": null,
            "reason": null
          }
        ]
      },
      "plan": {
        "redone": 1,
        "reused": 1,
        "skipped": 1
      },
      "sourceWorkflowDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "targets": [
        {
          "stepOrder": 1,
          "stepLabel": "example",
          "stepType": "example",
          "itemIds": [],
          "instruction": "example",
          "kind": "example"
        }
      ],
      "filmBase": {
        "versionNumber": 1,
        "runVersionNumber": 1,
        "newerThanRun": true,
        "label": "example"
      },
      "inputChanges": [
        {
          "inputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "label": "example",
          "type": "example",
          "before": "example",
          "after": "example",
          "value": {}
        }
      ]
    }
  ]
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

## runs.create

`POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/runs`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `acceptEstimateCredits` | number (double) | nullable |
| `brief` | RunBrief |  |
| `brief.avatar` | RunBriefAvatar |  |
| `brief.avatar.avatarId` | string (uuid) | nullable |
| `brief.designSystem` | string | nullable |
| `brief.format` | string | nullable |
| `brief.inputs` | map of any | nullable |
| `brief.language` | string | nullable |
| `brief.lengthSec` | integer (int32) | nullable |
| `brief.notes` | string | nullable |
| `brief.overlayCardAudio` | string | nullable |
| `brief.pace` | string | nullable |
| `brief.resolution` | string | nullable |
| `brief.sourceFiles` | array of RunBriefSourceFiles | nullable |
| `brief.sourceFiles[].fileIds` | array of string (uuid) | nullable |
| `brief.sourceFiles[].role` | string: "Video", "Code", "Music", "Sfx", "Image", "Document", "InsertContent", "Overlay" |  |
| `brief.sourceLanguage` | string | nullable |
| `brief.style` | StyleConfig |  |
| `brief.style.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `brief.style.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `brief.style.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `brief.style.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `brief.style.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `brief.style.language` | string | nullable |
| `brief.style.music` | string: "Low", "Medium", "High" |  |
| `brief.style.notes` | string | nullable |
| `brief.style.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `brief.style.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `brief.style.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.styleId` | string (uuid) | nullable |
| `brief.stylePreset` | string | nullable |
| `brief.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `brief.voice` | RunBriefVoice |  |
| `brief.voice.libraryVoiceId` | string (uuid) | nullable |
| `brief.voice.mode` | string: "None", "Narrated" |  |
| `brief.voice.projectVoiceId` | string (uuid) | nullable |
| `briefFileId` | string (uuid) | nullable |
| `outputFormat` | string | nullable |
| `outputResolution` | string | nullable |
| `style` | StyleConfig |  |
| `style.captions` | string: "Clean", "Karaoke", "Punch", "Bold" |  |
| `style.color` | string: "Natural", "Warm", "Cool", "Filmic", "Vibrant", "Muted", "Mono" |  |
| `style.dynamics` | string: "Calm", "Medium", "Fast" |  |
| `style.editing` | string: "JumpCuts", "SmoothTransitions", "Mixed" |  |
| `style.graphics` | string: "None", "Minimal", "Moderate", "Rich" |  |
| `style.language` | string | nullable |
| `style.music` | string: "Low", "Medium", "High" |  |
| `style.notes` | string | nullable |
| `style.pacing` | string: "Slow", "Medium", "Fast", "BeatSynced" |  |
| `style.storytelling` | string: "Chronological", "HookFirst", "ProblemSolution", "Montage" |  |
| `style.tone` | string: "Calm", "Upbeat", "Energetic", "Serious", "Playful", "Inspirational" |  |
| `styleId` | string (uuid) | nullable |
| `stylePresetKey` | string | nullable |
| `userRequest` | string | nullable |

```json
{
  "userRequest": "example",
  "styleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "stylePresetKey": "example",
  "style": {
    "pacing": "Slow",
    "storytelling": "Chronological",
    "editing": "JumpCuts",
    "tone": "Calm",
    "captions": "Clean",
    "color": "Natural",
    "music": "Low",
    "graphics": "None",
    "notes": "example",
    "language": "example",
    "dynamics": "Calm"
  },
  "outputFormat": "mp4",
  "outputResolution": "example",
  "acceptEstimateCredits": 1.5,
  "briefFileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "brief": {
    "language": "example",
    "sourceLanguage": "example",
    "lengthSec": 1,
    "format": "mp4",
    "resolution": "example",
    "stylePreset": "example",
    "styleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "style": {
      "pacing": "Slow",
      "storytelling": "Chronological",
      "editing": "JumpCuts",
      "tone": "Calm",
      "captions": "Clean",
      "color": "Natural",
      "music": "Low",
      "graphics": "None",
      "notes": "example",
      "language": "example",
      "dynamics": "Calm"
    },
    "tone": "Calm",
    "designSystem": "example",
    "voice": {
      "mode": "None",
      "projectVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "libraryVoiceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "sourceFiles": [
      {
        "role": "Video",
        "fileIds": [
          "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
        ]
      }
    ],
    "notes": "example",
    "overlayCardAudio": "example",
    "avatar": {
      "avatarId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
    },
    "inputs": {},
    "pace": "example"
  }
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/runs" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "initiator": "example",
  "startedAt": "2026-12-06T10:00:00Z",
  "finishedAt": "2026-12-06T10:00:00Z",
  "credits": {
    "charged": 1.5,
    "held": 1.5
  },
  "failure": {
    "code": "example",
    "message": "Example text"
  },
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example",
      "status": "ok",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "failureCode": "example"
    }
  ],
  "mediaEgress": {
    "allowed": true,
    "steps": [
      {
        "stepName": "example",
        "sends": "example"
      }
    ]
  }
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `estimatedStartAt` | string (date-time) |  |
| `id` | string (uuid) |  |
| `projectId` | string (uuid) |  |
| `status` | string | nullable |
| `workflowId` | string (uuid) |  |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 422 | `unprocessable` | The request cannot be processed. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## runs.get

`GET /api/public/v1/projects/{projectId}/runs/{runId}`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "initiator": "example",
  "startedAt": "2026-12-06T10:00:00Z",
  "finishedAt": "2026-12-06T10:00:00Z",
  "credits": {
    "charged": 1.5,
    "held": 1.5
  },
  "failure": {
    "code": "example",
    "message": "Example text"
  },
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example",
      "status": "ok",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "failureCode": "example"
    }
  ],
  "mediaEgress": {
    "allowed": true,
    "steps": [
      {
        "stepName": "example",
        "sends": "example"
      }
    ]
  }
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

## runs.list

`GET /api/public/v1/projects/{projectId}/runs`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | query | string (uuid) | no |  |
| `status` | query | string | no |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicRunSummaryView | nullable |
| `data[].credits` | PublicRunCreditsView |  |
| `data[].credits.charged` | number (double) |  |
| `data[].credits.held` | number (double) | nullable |
| `data[].failure` | PublicRunFailureView |  |
| `data[].failure.code` | string | nullable |
| `data[].failure.message` | string | nullable |
| `data[].finishedAt` | string (date-time) | nullable |
| `data[].id` | string (uuid) |  |
| `data[].initiator` | string | nullable |
| `data[].startedAt` | string (date-time) | nullable |
| `data[].status` | string | nullable |
| `data[].workflowId` | string (uuid) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "status": "ok",
      "initiator": "example",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "credits": {
        "charged": 1.5,
        "held": 1.5
      },
      "failure": {
        "code": "example",
        "message": "Example text"
      }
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
| 403 | `forbidden` | This API key may not do that. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## runs.outputs

`GET /api/public/v1/projects/{projectId}/runs/{runId}/outputs`

Scopes: `outputs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/outputs" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `[].createdAt` | string (date-time) |  |
| `[].durationSec` | number (double) | nullable |
| `[].fileName` | string | nullable |
| `[].kind` | string | nullable |
| `[].sizeBytes` | integer (int64) |  |
| `[].stepOrder` | integer (int32) | nullable |
| `[].stepResultId` | string (uuid) |  |

```json
[
  {
    "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
    "stepOrder": 1,
    "kind": "example",
    "fileName": "example",
    "sizeBytes": 1,
    "durationSec": 1.5,
    "createdAt": "2026-12-06T10:00:00Z"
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

## runs.resume

`POST /api/public/v1/projects/{projectId}/runs/{runId}/resume`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `acceptEstimateCredits` | number (double) | nullable |

```json
{
  "acceptEstimateCredits": 1.5
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/resume" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "initiator": "example",
  "startedAt": "2026-12-06T10:00:00Z",
  "finishedAt": "2026-12-06T10:00:00Z",
  "credits": {
    "charged": 1.5,
    "held": 1.5
  },
  "failure": {
    "code": "example",
    "message": "Example text"
  },
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example",
      "status": "ok",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "failureCode": "example"
    }
  ],
  "mediaEgress": {
    "allowed": true,
    "steps": [
      {
        "stepName": "example",
        "sends": "example"
      }
    ]
  }
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## runs.retry

`POST /api/public/v1/projects/{projectId}/runs/{runId}/retry`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `acceptEstimateCredits` | number (double) | nullable |

```json
{
  "acceptEstimateCredits": 1.5
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/retry" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "initiator": "example",
  "startedAt": "2026-12-06T10:00:00Z",
  "finishedAt": "2026-12-06T10:00:00Z",
  "credits": {
    "charged": 1.5,
    "held": 1.5
  },
  "failure": {
    "code": "example",
    "message": "Example text"
  },
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example",
      "status": "ok",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "failureCode": "example"
    }
  ],
  "mediaEgress": {
    "allowed": true,
    "steps": [
      {
        "stepName": "example",
        "sends": "example"
      }
    ]
  }
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## runs.revisions.create

`POST /api/public/v1/projects/{projectId}/runs/{runId}/revisions`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `cutPolicy` | string | nullable |
| `frameRanges` | array of PublicRevisionFrameRange | nullable |
| `frameRanges[].fromFrame` | integer (int32) |  |
| `frameRanges[].toFrame` | integer (int32) |  |
| `fromVersionId` | string (uuid) | nullable |
| `instruction` | string | nullable |
| `scenes` | array of string | nullable |

```json
{
  "instruction": "example",
  "scenes": [
    "example"
  ],
  "frameRanges": [
    {
      "fromFrame": 1,
      "toFrame": 1
    }
  ],
  "fromVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "cutPolicy": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/revisions" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `baseVersionId` | string (uuid) | nullable |
| `baseVersionNumber` | integer (int32) | nullable |
| `completedAt` | string (date-time) | nullable |
| `createdAt` | string (date-time) |  |
| `cutPolicy` | string | nullable |
| `errorMessage` | string | nullable |
| `executionId` | string (uuid) |  |
| `id` | string (uuid) |  |
| `instruction` | string | nullable |
| `mode` | string | nullable |
| `resultVersionId` | string (uuid) | nullable |
| `resultVersionNumber` | integer (int32) | nullable |
| `status` | string | nullable |
| `targets` | CompositionRevisionTargets |  |
| `targets.frameRanges` | array of CompositionFrameRange | nullable |
| `targets.frameRanges[].compositionId` | string | nullable |
| `targets.frameRanges[].fromFrame` | integer (int32) |  |
| `targets.frameRanges[].toFrame` | integer (int32) |  |
| `targets.region` | CompositionTimeRegion |  |
| `targets.region.fromSeconds` | number (double) |  |
| `targets.region.toSeconds` | number (double) |  |
| `targets.scenes` | array of string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "instruction": "example",
  "targets": {
    "scenes": [
      "example"
    ],
    "frameRanges": [
      {
        "fromFrame": 1,
        "toFrame": 1,
        "compositionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    ],
    "region": {
      "fromSeconds": 1.5,
      "toSeconds": 1.5
    }
  },
  "mode": "example",
  "baseVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "baseVersionNumber": 1,
  "resultVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "resultVersionNumber": 1,
  "createdAt": "2026-12-06T10:00:00Z",
  "completedAt": "2026-12-06T10:00:00Z",
  "errorMessage": "Example text",
  "cutPolicy": "example"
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

## runs.revisions.estimate

`POST /api/public/v1/projects/{projectId}/runs/{runId}/revisions/estimate`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `cutPolicy` | string | nullable |
| `frameRanges` | array of PublicRevisionFrameRange | nullable |
| `frameRanges[].fromFrame` | integer (int32) |  |
| `frameRanges[].toFrame` | integer (int32) |  |
| `fromVersionId` | string (uuid) | nullable |
| `instruction` | string | nullable |
| `scenes` | array of string | nullable |

```json
{
  "instruction": "example",
  "scenes": [
    "example"
  ],
  "frameRanges": [
    {
      "fromFrame": 1,
      "toFrame": 1
    }
  ],
  "fromVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "cutPolicy": "example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/revisions/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `availableScenes` | array of RevisionSceneResponse | nullable |
| `availableScenes[].description` | string | nullable |
| `availableScenes[].durationInFrames` | integer (int32) |  |
| `availableScenes[].fromFrame` | integer (int32) |  |
| `availableScenes[].name` | string | nullable |
| `cutPolicy` | string | nullable |
| `estimate` | PublicCreditEstimateView |  |
| `estimate.affordable` | boolean | nullable |
| `estimate.balance` | number (double) | nullable |
| `estimate.billingEnabled` | boolean |  |
| `estimate.estimateUnavailable` | boolean |  |
| `estimate.high` | number (double) | nullable |
| `estimate.low` | number (double) | nullable |
| `estimate.required` | number (double) | nullable |
| `unknownScenes` | array of string | nullable |

```json
{
  "availableScenes": [
    {
      "name": "Example",
      "fromFrame": 1,
      "durationInFrames": 1,
      "description": "Example text"
    }
  ],
  "unknownScenes": [
    "example"
  ],
  "cutPolicy": "example",
  "estimate": {
    "billingEnabled": true,
    "estimateUnavailable": true,
    "low": 1.5,
    "high": 1.5,
    "required": 1.5,
    "balance": 1.5,
    "affordable": true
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
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## runs.revisions.list

`GET /api/public/v1/projects/{projectId}/runs/{runId}/revisions`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/revisions" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `availability` | string | nullable |
| `canRevise` | boolean |  |
| `currentVersionId` | string (uuid) | nullable |
| `estimate` | RevisionCostEstimateResponse |  |
| `estimate.affordable` | boolean |  |
| `estimate.balanceCredits` | number (double) | nullable |
| `estimate.billingEnabled` | boolean |  |
| `estimate.highCredits` | number (double) |  |
| `estimate.lowCredits` | number (double) |  |
| `estimate.requiredCredits` | number (double) |  |
| `headVersionId` | string (uuid) | nullable |
| `headVersionNumber` | integer (int32) | nullable |
| `replay` | RevisionReplayResponse |  |
| `replay.available` | boolean |  |
| `replay.hasEditDecisions` | boolean |  |
| `replay.keepCutEstimate` | RevisionCostEstimateResponse |  |
| `replay.keepCutEstimate.affordable` | boolean |  |
| `replay.keepCutEstimate.balanceCredits` | number (double) | nullable |
| `replay.keepCutEstimate.billingEnabled` | boolean |  |
| `replay.keepCutEstimate.highCredits` | number (double) |  |
| `replay.keepCutEstimate.lowCredits` | number (double) |  |
| `replay.keepCutEstimate.requiredCredits` | number (double) |  |
| `replay.reEditEstimate` | RevisionCostEstimateResponse |  |
| `replay.reEditEstimate.affordable` | boolean |  |
| `replay.reEditEstimate.balanceCredits` | number (double) | nullable |
| `replay.reEditEstimate.billingEnabled` | boolean |  |
| `replay.reEditEstimate.highCredits` | number (double) |  |
| `replay.reEditEstimate.lowCredits` | number (double) |  |
| `replay.reEditEstimate.requiredCredits` | number (double) |  |
| `replay.reason` | string | nullable |
| `replay.steps` | array of RevisionReplayStepResponse | nullable |
| `replay.steps[].keepCut` | string | nullable |
| `replay.steps[].label` | string | nullable |
| `replay.steps[].reEdit` | string | nullable |
| `replay.steps[].stepOrder` | integer (int32) |  |
| `replay.steps[].stepType` | string | nullable |
| `revisions` | array of CompositionRevisionResponse | nullable |
| `revisions[].baseVersionId` | string (uuid) | nullable |
| `revisions[].baseVersionNumber` | integer (int32) | nullable |
| `revisions[].completedAt` | string (date-time) | nullable |
| `revisions[].createdAt` | string (date-time) |  |
| `revisions[].cutPolicy` | string | nullable |
| `revisions[].errorMessage` | string | nullable |
| `revisions[].executionId` | string (uuid) |  |
| `revisions[].id` | string (uuid) |  |
| `revisions[].instruction` | string | nullable |
| `revisions[].mode` | string | nullable |
| `revisions[].resultVersionId` | string (uuid) | nullable |
| `revisions[].resultVersionNumber` | integer (int32) | nullable |
| `revisions[].status` | string | nullable |
| `revisions[].targets` | CompositionRevisionTargets |  |
| `revisions[].targets.frameRanges` | array of CompositionFrameRange | nullable |
| `revisions[].targets.region` | CompositionTimeRegion |  |
| `revisions[].targets.scenes` | array of string | nullable |
| `revisions[].workflowId` | string (uuid) |  |
| `scenes` | array of RevisionSceneResponse | nullable |
| `scenes[].description` | string | nullable |
| `scenes[].durationInFrames` | integer (int32) |  |
| `scenes[].fromFrame` | integer (int32) |  |
| `scenes[].name` | string | nullable |
| `unavailableReason` | string | nullable |
| `versions` | array of CompositionVersionResponse | nullable |
| `versions[].compositionId` | string | nullable |
| `versions[].createdAt` | string (date-time) |  |
| `versions[].cutKept` | boolean | nullable |
| `versions[].cutPolicy` | string | nullable |
| `versions[].deliverables` | array of RevisionDeliverableResponse | nullable |
| `versions[].deliverables[].isPrimary` | boolean |  |
| `versions[].deliverables[].label` | string | nullable |
| `versions[].deliverables[].stepOrder` | integer (int32) |  |
| `versions[].deliverables[].stepResultId` | string (uuid) |  |
| `versions[].durationInFrames` | integer (int32) | nullable |
| `versions[].executionId` | string (uuid) | nullable |
| `versions[].finalVideoExpected` | boolean |  |
| `versions[].fps` | number (double) | nullable |
| `versions[].hasRender` | boolean |  |
| `versions[].height` | integer (int32) | nullable |
| `versions[].id` | string (uuid) |  |
| `versions[].instruction` | string | nullable |
| `versions[].parentVersionId` | string (uuid) | nullable |
| `versions[].parentVersionNumber` | integer (int32) | nullable |
| `versions[].renderStepResultId` | string (uuid) | nullable |
| `versions[].runStatus` | string | nullable |
| `versions[].sceneCount` | integer (int32) |  |
| `versions[].source` | string | nullable |
| `versions[].versionNumber` | integer (int32) |  |
| `versions[].width` | integer (int32) | nullable |
| `versions[].workflowId` | string (uuid) | nullable |
| `workspaceId` | string (uuid) | nullable |

```json
{
  "workspaceId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "availability": "example",
  "canRevise": true,
  "unavailableReason": "example",
  "currentVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "scenes": [
    {
      "name": "Example",
      "fromFrame": 1,
      "durationInFrames": 1,
      "description": "Example text"
    }
  ],
  "versions": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "versionNumber": 1,
      "parentVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "parentVersionNumber": 1,
      "createdAt": "2026-12-06T10:00:00Z",
      "instruction": "example",
      "source": "example",
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "renderStepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "hasRender": true,
      "compositionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "durationInFrames": 1,
      "fps": 1.5,
      "width": 1,
      "height": 1,
      "sceneCount": 1,
      "deliverables": [
        {
          "stepResultId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "stepOrder": 1,
          "label": "example",
          "isPrimary": true
        }
      ],
      "runStatus": "example",
      "finalVideoExpected": true,
      "cutPolicy": "example",
      "cutKept": true
    }
  ],
  "revisions": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "executionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "status": "ok",
      "instruction": "example",
      "targets": {
        "scenes": [
          "example"
        ],
        "frameRanges": [
          {
            "fromFrame": null,
            "toFrame": null,
            "compositionId": null
          }
        ],
        "region": {
          "fromSeconds": 1.5,
          "toSeconds": 1.5
        }
      },
      "mode": "example",
      "baseVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "baseVersionNumber": 1,
      "resultVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "resultVersionNumber": 1,
      "createdAt": "2026-12-06T10:00:00Z",
      "completedAt": "2026-12-06T10:00:00Z",
      "errorMessage": "Example text",
      "cutPolicy": "example"
    }
  ],
  "estimate": {
    "billingEnabled": true,
    "lowCredits": 1.5,
    "highCredits": 1.5,
    "requiredCredits": 1.5,
    "balanceCredits": 1.5,
    "affordable": true
  },
  "replay": {
    "available": true,
    "reason": "example",
    "hasEditDecisions": true,
    "steps": [
      {
        "stepOrder": 1,
        "label": "example",
        "stepType": "example",
        "keepCut": "example",
        "reEdit": "example"
      }
    ],
    "keepCutEstimate": {
      "billingEnabled": true,
      "lowCredits": 1.5,
      "highCredits": 1.5,
      "requiredCredits": 1.5,
      "balanceCredits": 1.5,
      "affordable": true
    },
    "reEditEstimate": {
      "billingEnabled": true,
      "lowCredits": 1.5,
      "highCredits": 1.5,
      "requiredCredits": 1.5,
      "balanceCredits": 1.5,
      "affordable": true
    }
  },
  "headVersionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "headVersionNumber": 1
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

## runs.stop

`POST /api/public/v1/projects/{projectId}/runs/{runId}/stop`

Scopes: `runs.execute`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `runId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/stop" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "status": "ok",
  "initiator": "example",
  "startedAt": "2026-12-06T10:00:00Z",
  "finishedAt": "2026-12-06T10:00:00Z",
  "credits": {
    "charged": 1.5,
    "held": 1.5
  },
  "failure": {
    "code": "example",
    "message": "Example text"
  },
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example",
      "status": "ok",
      "startedAt": "2026-12-06T10:00:00Z",
      "finishedAt": "2026-12-06T10:00:00Z",
      "failureCode": "example"
    }
  ],
  "mediaEgress": {
    "allowed": true,
    "steps": [
      {
        "stepName": "example",
        "sends": "example"
      }
    ]
  }
}
```

Response 202 Accepted

| Field | Type | Notes |
| --- | --- | --- |
| `credits` | PublicRunCreditsView |  |
| `credits.charged` | number (double) |  |
| `credits.held` | number (double) | nullable |
| `failure` | PublicRunFailureView |  |
| `failure.code` | string | nullable |
| `failure.message` | string | nullable |
| `finishedAt` | string (date-time) | nullable |
| `id` | string (uuid) |  |
| `initiator` | string | nullable |
| `mediaEgress` | PublicMediaEgressView |  |
| `mediaEgress.allowed` | boolean |  |
| `mediaEgress.steps` | array of PublicMediaEgressStepView | nullable |
| `mediaEgress.steps[].sends` | string | nullable |
| `mediaEgress.steps[].stepName` | string | nullable |
| `startedAt` | string (date-time) | nullable |
| `status` | string | nullable |
| `steps` | array of PublicRunStepView | nullable |
| `steps[].failureCode` | string | nullable |
| `steps[].finishedAt` | string (date-time) | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) | nullable |
| `steps[].startedAt` | string (date-time) | nullable |
| `steps[].status` | string | nullable |
| `steps[].type` | string | nullable |
| `workflowId` | string (uuid) |  |

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | Too many requests. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
