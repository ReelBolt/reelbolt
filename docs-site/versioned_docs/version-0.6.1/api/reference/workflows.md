---
title: "Workflows"
sidebar_position: 26
description: "Every workflows operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Workflows

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## workflows.clone

`POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/clone`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `targetProjectId` | string (uuid) | nullable |

```json
{
  "name": "Example",
  "targetProjectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/clone" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `clonedFromWorkflowId` | string (uuid) |  |
| `footageSharingPermissionTurnedOff` | boolean |  |
| `projectId` | string (uuid) |  |
| `projectName` | string | nullable |
| `stepCount` | integer (int32) |  |
| `workflowId` | string (uuid) |  |
| `workflowName` | string | nullable |

```json
{
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowName": "example",
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectName": "example",
  "stepCount": 1,
  "clonedFromWorkflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "footageSharingPermissionTurnedOff": true
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## workflows.create

`POST /api/public/v1/projects/{projectId}/workflows`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `Idempotency-Key` | header | string | no | 1-200 printable ASCII characters. A repeat with the same key and body replays the first response (Idempotent-Replayed: true). |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `name` | string | nullable |
| `templateKey` | string | nullable |

```json
{
  "templateKey": "example",
  "name": "Example"
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 201 Created

| Field | Type | Notes |
| --- | --- | --- |
| `appInputs` | array of PublicAppInputView | nullable |
| `appInputs[].default` | any |  |
| `appInputs[].example` | string | nullable |
| `appInputs[].field` | string | nullable |
| `appInputs[].help` | string | nullable |
| `appInputs[].id` | string | nullable |
| `appInputs[].kind` | string | nullable |
| `appInputs[].label` | string | nullable |
| `appInputs[].max` | number (double) | nullable |
| `appInputs[].maxLength` | integer (int32) | nullable |
| `appInputs[].min` | number (double) | nullable |
| `appInputs[].options` | array of PublicAppInputOptionView | nullable |
| `appInputs[].options[].label` | string | nullable |
| `appInputs[].options[].value` | any |  |
| `appInputs[].required` | boolean | nullable |
| `appInputs[].role` | string | nullable |
| `appInputs[].step` | number (double) | nullable |
| `appInputs[].type` | string | nullable |
| `appInputs[].unit` | string | nullable |
| `costClass` | string | nullable |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `inputSchema` | any |  |
| `name` | string | nullable |
| `steps` | array of PublicWorkflowStepView | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) |  |
| `steps[].type` | string | nullable |
| `templateKey` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
  "templateKey": "example",
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example"
    }
  ],
  "appInputs": [
    {
      "kind": "example",
      "field": "example",
      "role": "example",
      "label": "example",
      "min": 1.5,
      "max": 1.5,
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "type": "example",
      "required": true,
      "options": [
        {
          "value": {},
          "label": "example"
        }
      ],
      "unit": "example",
      "default": {},
      "help": "example",
      "example": "example",
      "maxLength": 1,
      "step": 1.5
    }
  ],
  "costClass": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z",
  "inputSchema": {}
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

## workflows.delete

`DELETE /api/public/v1/projects/{projectId}/workflows/{workflowId}`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X DELETE "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 204 No Content

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 409 | `conflict` | The request conflicts with the current state. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## workflows.estimate

`POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/estimate`

Scopes: `runs.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `outputResolution` | string | nullable |
| `videoFileIds` | array of string (uuid) | nullable |

```json
{
  "outputResolution": "example",
  "videoFileIds": [
    "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/estimate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `affordable` | boolean |  |
| `balance` | number (double) | nullable |
| `high` | number (double) |  |
| `keyBudget` | PublicKeyBudgetView |  |
| `keyBudget.remaining` | number (double) |  |
| `keyBudget.window` | string | nullable |
| `low` | number (double) |  |
| `required` | number (double) |  |
| `typical` | number (double) |  |

```json
{
  "low": 1.5,
  "high": 1.5,
  "typical": 1.5,
  "required": 1.5,
  "balance": 1.5,
  "affordable": true,
  "keyBudget": {
    "window": "example",
    "remaining": 1.5
  }
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 402 | `payment_required` | The plan or credit budget refuses this request. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | An unexpected error occurred. |

## workflows.get

`GET /api/public/v1/projects/{projectId}/workflows/{workflowId}`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `appInputs` | array of PublicAppInputView | nullable |
| `appInputs[].default` | any |  |
| `appInputs[].example` | string | nullable |
| `appInputs[].field` | string | nullable |
| `appInputs[].help` | string | nullable |
| `appInputs[].id` | string | nullable |
| `appInputs[].kind` | string | nullable |
| `appInputs[].label` | string | nullable |
| `appInputs[].max` | number (double) | nullable |
| `appInputs[].maxLength` | integer (int32) | nullable |
| `appInputs[].min` | number (double) | nullable |
| `appInputs[].options` | array of PublicAppInputOptionView | nullable |
| `appInputs[].options[].label` | string | nullable |
| `appInputs[].options[].value` | any |  |
| `appInputs[].required` | boolean | nullable |
| `appInputs[].role` | string | nullable |
| `appInputs[].step` | number (double) | nullable |
| `appInputs[].type` | string | nullable |
| `appInputs[].unit` | string | nullable |
| `costClass` | string | nullable |
| `createdAt` | string (date-time) |  |
| `description` | string | nullable |
| `id` | string | nullable |
| `inputSchema` | any |  |
| `name` | string | nullable |
| `steps` | array of PublicWorkflowStepView | nullable |
| `steps[].name` | string | nullable |
| `steps[].order` | integer (int32) |  |
| `steps[].type` | string | nullable |
| `templateKey` | string | nullable |
| `updatedAt` | string (date-time) |  |

```json
{
  "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "name": "Example",
  "description": "Example text",
  "templateKey": "example",
  "steps": [
    {
      "order": 1,
      "type": "example",
      "name": "Example"
    }
  ],
  "appInputs": [
    {
      "kind": "example",
      "field": "example",
      "role": "example",
      "label": "example",
      "min": 1.5,
      "max": 1.5,
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "type": "example",
      "required": true,
      "options": [
        {
          "value": {},
          "label": "example"
        }
      ],
      "unit": "example",
      "default": {},
      "help": "example",
      "example": "example",
      "maxLength": 1,
      "step": 1.5
    }
  ],
  "costClass": "example",
  "createdAt": "2026-12-06T10:00:00Z",
  "updatedAt": "2026-12-06T10:00:00Z",
  "inputSchema": {}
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

## workflows.list

`GET /api/public/v1/projects/{projectId}/workflows`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `limit` | query | integer (int32) | no |  |
| `cursor` | query | string | no |  |

Request

```bash
curl -s -X GET "$REELBOLT/projects/$PROJECT_ID/workflows" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `data` | array of PublicWorkflowView | nullable |
| `data[].appInputs` | array of PublicAppInputView | nullable |
| `data[].appInputs[].default` | any |  |
| `data[].appInputs[].example` | string | nullable |
| `data[].appInputs[].field` | string | nullable |
| `data[].appInputs[].help` | string | nullable |
| `data[].appInputs[].id` | string | nullable |
| `data[].appInputs[].kind` | string | nullable |
| `data[].appInputs[].label` | string | nullable |
| `data[].appInputs[].max` | number (double) | nullable |
| `data[].appInputs[].maxLength` | integer (int32) | nullable |
| `data[].appInputs[].min` | number (double) | nullable |
| `data[].appInputs[].options` | array of PublicAppInputOptionView | nullable |
| `data[].appInputs[].required` | boolean | nullable |
| `data[].appInputs[].role` | string | nullable |
| `data[].appInputs[].step` | number (double) | nullable |
| `data[].appInputs[].type` | string | nullable |
| `data[].appInputs[].unit` | string | nullable |
| `data[].costClass` | string | nullable |
| `data[].createdAt` | string (date-time) |  |
| `data[].description` | string | nullable |
| `data[].id` | string | nullable |
| `data[].inputSchema` | any |  |
| `data[].name` | string | nullable |
| `data[].steps` | array of PublicWorkflowStepView | nullable |
| `data[].steps[].name` | string | nullable |
| `data[].steps[].order` | integer (int32) |  |
| `data[].steps[].type` | string | nullable |
| `data[].templateKey` | string | nullable |
| `data[].updatedAt` | string (date-time) |  |
| `nextCursor` | string | nullable |

```json
{
  "data": [
    {
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "name": "Example",
      "description": "Example text",
      "templateKey": "example",
      "steps": [
        {
          "order": 1,
          "type": "example",
          "name": "Example"
        }
      ],
      "appInputs": [
        {
          "kind": "example",
          "field": "example",
          "role": "example",
          "label": "example",
          "min": 1.5,
          "max": 1.5,
          "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "type": "example",
          "required": true,
          "options": [],
          "unit": "example",
          "default": {},
          "help": "example",
          "example": "example",
          "maxLength": 1,
          "step": 1.5
        }
      ],
      "costClass": "example",
      "createdAt": "2026-12-06T10:00:00Z",
      "updatedAt": "2026-12-06T10:00:00Z",
      "inputSchema": {}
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

## workflows.patch

`PATCH /api/public/v1/projects/{projectId}/workflows/{workflowId}`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `operations` | array of WorkflowPatchOperation | nullable |
| `operations[].field` | string | nullable |
| `operations[].id` | string | nullable |
| `operations[].input` | any |  |
| `operations[].inputId` | string | nullable |
| `operations[].label` | string | nullable |
| `operations[].mode` | string | nullable |
| `operations[].op` | string | nullable |
| `operations[].order` | array of string | nullable |
| `operations[].patch` | any |  |
| `operations[].requestTemplate` | string | nullable |
| `operations[].stepOrder` | integer (int32) |  |
| `operations[].tagline` | string | nullable |
| `operations[].template` | string | nullable |
| `operations[].title` | string | nullable |
| `operations[].value` | any |  |

```json
{
  "operations": [
    {
      "op": "example",
      "stepOrder": 1,
      "patch": {},
      "label": "example",
      "field": "example",
      "value": {},
      "input": {},
      "id": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "inputId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "mode": "example",
      "template": "example",
      "title": "Example",
      "tagline": "example",
      "order": [
        "example"
      ],
      "requestTemplate": "example"
    }
  ]
}
```

Request

```bash
curl -s -X PATCH "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `changedSteps` | integer (int32) |  |
| `projectId` | string (uuid) |  |
| `projectName` | string | nullable |
| `stepCount` | integer (int32) |  |
| `workflowId` | string (uuid) |  |
| `workflowName` | string | nullable |

```json
{
  "workflowId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "workflowName": "example",
  "projectId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "projectName": "example",
  "stepCount": 1,
  "changedSteps": 1
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## workflows.steps.mediaOverlay.set

`POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/steps/{stepOrder}/media-overlays`

Scopes: `workflows.write`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |
| `stepOrder` | path | integer (int32) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `anchor` | string | nullable |
| `audio` | string | nullable |
| `audioLevel` | string | nullable |
| `cardAudio` | string | nullable |
| `endSec` | number (double) | nullable |
| `form` | string | nullable |
| `mediaFileId` | string (uuid) | nullable |
| `opacity` | integer (int32) | nullable |
| `size` | string | nullable |
| `startSec` | number (double) | nullable |

```json
{
  "mediaFileId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
  "form": "Inset",
  "anchor": "BottomRight",
  "startSec": 2,
  "endSec": 8
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/steps/$STEP_ORDER/media-overlays" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `form` | string | nullable |
| `mediaFileName` | string | nullable |
| `stepLabel` | string | nullable |
| `stepOrder` | integer (int32) |  |
| `workflowId` | string | nullable |

```json
{
  "workflowId": "5c4b3a29-1f0e-4d8c-b7a6-958473625140",
  "stepOrder": 3,
  "stepLabel": "Compile",
  "mediaFileName": "logo.png",
  "form": "Inset"
}
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 400 | `invalid_request` | The request is not valid. |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | This API key may not do that. |
| 404 | `not_found` | The resource was not found. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## workflows.validate

`POST /api/public/v1/projects/{projectId}/workflows/validate`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `appManifest` | any |  |
| `brief` | any |  |
| `steps` | array of CreateWorkflowStepRequest | nullable |
| `steps[].agentDefinitionId` | string (uuid) |  |
| `steps[].agentInputContextMode` | string | nullable |
| `steps[].audioCleanupConfigJson` | string | nullable |
| `steps[].audioGenerateConfigJson` | string | nullable |
| `steps[].cacheMode` | string | nullable |
| `steps[].colorGradeRoomConfigJson` | string | nullable |
| `steps[].conditionExpression` | string | nullable |
| `steps[].conditionalConfigJson` | string | nullable |
| `steps[].continueCompositionJson` | string | nullable |
| `steps[].dailiesRoomConfigJson` | string | nullable |
| `steps[].designSystemConfigJson` | string | nullable |
| `steps[].edgeConditionJson` | string | nullable |
| `steps[].editRoomConfigJson` | string | nullable |
| `steps[].extractConfigJson` | string | nullable |
| `steps[].extractFrameConfigJson` | string | nullable |
| `steps[].falseBranchStepOrder` | string | nullable |
| `steps[].graphicsRoomConfigJson` | string | nullable |
| `steps[].imageGenerateConfigJson` | string | nullable |
| `steps[].inputMappingJson` | string | nullable |
| `steps[].label` | string | nullable |
| `steps[].loopSourceExpression` | string | nullable |
| `steps[].loopTargetStepOrder` | integer (int32) | nullable |
| `steps[].maxIterations` | integer (int32) | nullable |
| `steps[].minScore` | integer (int32) | nullable |
| `steps[].parallelAgentIdsJson` | string | nullable |
| `steps[].pinInsertConfigJson` | string | nullable |
| `steps[].registerOutputAsProjectFile` | boolean |  |
| `steps[].reviewLoopConfigJson` | string | nullable |
| `steps[].selectedPriorStepOrdersJson` | string | nullable |
| `steps[].stepOrder` | integer (int32) |  |
| `steps[].stepType` | string | nullable |
| `steps[].teamConfigJson` | string | nullable |
| `steps[].thumbnailGenerateConfigJson` | string | nullable |
| `steps[].timelineRenderConfigJson` | string | nullable |
| `steps[].trueBranchStepOrder` | string | nullable |
| `steps[].videoAnalyzeConfigJson` | string | nullable |
| `steps[].videoCompileConfigJson` | string | nullable |
| `steps[].videoEnhanceConfigJson` | string | nullable |
| `steps[].videoGenerateConfigJson` | string | nullable |
| `steps[].voiceoverConfigJson` | string | nullable |

```json
{
  "steps": [
    {
      "agentDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "stepOrder": 1,
      "edgeConditionJson": "example",
      "label": "example",
      "stepType": "example",
      "conditionExpression": "example",
      "loopSourceExpression": "example",
      "loopTargetStepOrder": 1,
      "maxIterations": 1,
      "minScore": 1,
      "inputMappingJson": "example",
      "agentInputContextMode": "example",
      "selectedPriorStepOrdersJson": "example",
      "trueBranchStepOrder": "example",
      "falseBranchStepOrder": "example",
      "parallelAgentIdsJson": "example",
      "extractConfigJson": "example",
      "videoAnalyzeConfigJson": "example",
      "videoCompileConfigJson": "example",
      "editRoomConfigJson": "example",
      "graphicsRoomConfigJson": "example",
      "colorGradeRoomConfigJson": "example",
      "conditionalConfigJson": "example",
      "reviewLoopConfigJson": "example",
      "cacheMode": "example",
      "videoGenerateConfigJson": "example",
      "voiceoverConfigJson": "example",
      "thumbnailGenerateConfigJson": "example",
      "dailiesRoomConfigJson": "example",
      "timelineRenderConfigJson": "example",
      "designSystemConfigJson": "example",
      "continueCompositionJson": "example",
      "registerOutputAsProjectFile": true,
      "extractFrameConfigJson": "example",
      "audioGenerateConfigJson": "example",
      "pinInsertConfigJson": "example",
      "audioCleanupConfigJson": "example",
      "videoEnhanceConfigJson": "example",
      "imageGenerateConfigJson": "example",
      "teamConfigJson": "example"
    }
  ],
  "brief": {},
  "appManifest": {}
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/validate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `errors` | array of string | nullable |
| `findings` | array of LintFindingResponse | nullable |
| `findings[].args` | map of string | nullable |
| `findings[].fix` | LintFixResponse |  |
| `findings[].fix.args` | map of string | nullable |
| `findings[].fix.kind` | string | nullable |
| `findings[].fix.label` | string | nullable |
| `findings[].fix.labelId` | string | nullable |
| `findings[].fix.patchId` | string | nullable |
| `findings[].message` | string | nullable |
| `findings[].messageKey` | string | nullable |
| `findings[].ruleId` | string | nullable |
| `findings[].severity` | string | nullable |
| `findings[].stepOrder` | integer (int32) | nullable |
| `needsBeforeRunning` | array of LintFindingResponse | nullable |
| `needsBeforeRunning[].args` | map of string | nullable |
| `needsBeforeRunning[].fix` | LintFixResponse |  |
| `needsBeforeRunning[].fix.args` | map of string | nullable |
| `needsBeforeRunning[].fix.kind` | string | nullable |
| `needsBeforeRunning[].fix.label` | string | nullable |
| `needsBeforeRunning[].fix.labelId` | string | nullable |
| `needsBeforeRunning[].fix.patchId` | string | nullable |
| `needsBeforeRunning[].message` | string | nullable |
| `needsBeforeRunning[].messageKey` | string | nullable |
| `needsBeforeRunning[].ruleId` | string | nullable |
| `needsBeforeRunning[].severity` | string | nullable |
| `needsBeforeRunning[].stepOrder` | integer (int32) | nullable |
| `valid` | boolean |  |

```json
{
  "valid": true,
  "errors": [
    "example"
  ],
  "findings": [
    {
      "ruleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "severity": "example",
      "stepOrder": 1,
      "message": "Example text",
      "messageKey": "Example text",
      "args": {
        "key": "example"
      },
      "fix": {
        "kind": "example",
        "label": "example",
        "labelId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "args": {
          "key": "example"
        },
        "patchId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
    }
  ],
  "needsBeforeRunning": [
    {
      "ruleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "severity": "example",
      "stepOrder": 1,
      "message": "Example text",
      "messageKey": "Example text",
      "args": {
        "key": "example"
      },
      "fix": {
        "kind": "example",
        "label": "example",
        "labelId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
        "args": {
          "key": "example"
        },
        "patchId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23"
      }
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
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## workflows.validateStored

`POST /api/public/v1/projects/{projectId}/workflows/{workflowId}/validate`

Scopes: `workflows.read`

Parameters

| Name | In | Type | Required | Notes |
| --- | --- | --- | --- | --- |
| `projectId` | path | string (uuid) | yes |  |
| `workflowId` | path | string (uuid) | yes |  |

Request body (`application/json`)

| Field | Type | Notes |
| --- | --- | --- |
| `steps` | array of CreateWorkflowStepRequest | nullable |
| `steps[].agentDefinitionId` | string (uuid) |  |
| `steps[].agentInputContextMode` | string | nullable |
| `steps[].audioCleanupConfigJson` | string | nullable |
| `steps[].audioGenerateConfigJson` | string | nullable |
| `steps[].cacheMode` | string | nullable |
| `steps[].colorGradeRoomConfigJson` | string | nullable |
| `steps[].conditionExpression` | string | nullable |
| `steps[].conditionalConfigJson` | string | nullable |
| `steps[].continueCompositionJson` | string | nullable |
| `steps[].dailiesRoomConfigJson` | string | nullable |
| `steps[].designSystemConfigJson` | string | nullable |
| `steps[].edgeConditionJson` | string | nullable |
| `steps[].editRoomConfigJson` | string | nullable |
| `steps[].extractConfigJson` | string | nullable |
| `steps[].extractFrameConfigJson` | string | nullable |
| `steps[].falseBranchStepOrder` | string | nullable |
| `steps[].graphicsRoomConfigJson` | string | nullable |
| `steps[].imageGenerateConfigJson` | string | nullable |
| `steps[].inputMappingJson` | string | nullable |
| `steps[].label` | string | nullable |
| `steps[].loopSourceExpression` | string | nullable |
| `steps[].loopTargetStepOrder` | integer (int32) | nullable |
| `steps[].maxIterations` | integer (int32) | nullable |
| `steps[].minScore` | integer (int32) | nullable |
| `steps[].parallelAgentIdsJson` | string | nullable |
| `steps[].pinInsertConfigJson` | string | nullable |
| `steps[].registerOutputAsProjectFile` | boolean |  |
| `steps[].reviewLoopConfigJson` | string | nullable |
| `steps[].selectedPriorStepOrdersJson` | string | nullable |
| `steps[].stepOrder` | integer (int32) |  |
| `steps[].stepType` | string | nullable |
| `steps[].teamConfigJson` | string | nullable |
| `steps[].thumbnailGenerateConfigJson` | string | nullable |
| `steps[].timelineRenderConfigJson` | string | nullable |
| `steps[].trueBranchStepOrder` | string | nullable |
| `steps[].videoAnalyzeConfigJson` | string | nullable |
| `steps[].videoCompileConfigJson` | string | nullable |
| `steps[].videoEnhanceConfigJson` | string | nullable |
| `steps[].videoGenerateConfigJson` | string | nullable |
| `steps[].voiceoverConfigJson` | string | nullable |

```json
{
  "steps": [
    {
      "agentDefinitionId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
      "stepOrder": 1,
      "edgeConditionJson": "example",
      "label": "example",
      "stepType": "example",
      "conditionExpression": "example",
      "loopSourceExpression": "example",
      "loopTargetStepOrder": 1,
      "maxIterations": 1,
      "minScore": 1,
      "inputMappingJson": "example",
      "agentInputContextMode": "example",
      "selectedPriorStepOrdersJson": "example",
      "trueBranchStepOrder": "example",
      "falseBranchStepOrder": "example",
      "parallelAgentIdsJson": "example",
      "extractConfigJson": "example",
      "videoAnalyzeConfigJson": "example",
      "videoCompileConfigJson": "example",
      "editRoomConfigJson": "example",
      "graphicsRoomConfigJson": "example",
      "colorGradeRoomConfigJson": "example",
      "conditionalConfigJson": "example",
      "reviewLoopConfigJson": "example",
      "cacheMode": "example",
      "videoGenerateConfigJson": "example",
      "voiceoverConfigJson": "example",
      "thumbnailGenerateConfigJson": "example",
      "dailiesRoomConfigJson": "example",
      "timelineRenderConfigJson": "example",
      "designSystemConfigJson": "example",
      "continueCompositionJson": "example",
      "registerOutputAsProjectFile": true,
      "extractFrameConfigJson": "example",
      "audioGenerateConfigJson": "example",
      "pinInsertConfigJson": "example",
      "audioCleanupConfigJson": "example",
      "videoEnhanceConfigJson": "example",
      "imageGenerateConfigJson": "example",
      "teamConfigJson": "example"
    }
  ]
}
```

Request

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/validate" \
  -H "Authorization: Bearer $REELBOLT_KEY" \
  -H "Content-Type: application/json" \
  -d '<body>'
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `errors` | array of string | nullable |
| `valid` | boolean |  |

```json
{
  "valid": true,
  "errors": [
    "example"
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
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |
