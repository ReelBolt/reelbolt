---
title: "Step catalog"
sidebar_position: 19
description: "Every step catalog operation of the ReelBolt API: path, scopes, parameters, request and response fields, examples and error codes."
---

# Step catalog

This page is generated from the published API description. Do not edit it by hand. See the [overview](./operations.md) for every operation.

All paths start with `/api/public/v1`. Send the key as `Authorization: Bearer <key>`.

## catalog.stepSchemas

`GET /api/public/v1/step-schemas`

Scopes: `workflows.read`

Request

```bash
curl -s -X GET "$REELBOLT/step-schemas" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `[].hasConfig` | boolean |  |
| `[].schema` | JsonNode |  |
| `[].schema.options` | JsonNodeOptions |  |
| `[].schema.options.propertyNameCaseInsensitive` | boolean |  |
| `[].schema.parent` | JsonNode |  |
| `[].schema.root` | JsonNode |  |
| `[].stepType` | string | nullable |

```json
[
  {
    "stepType": "example",
    "hasConfig": true,
    "schema": {
      "options": {
        "propertyNameCaseInsensitive": true
      },
      "parent": {
        "options": {
          "propertyNameCaseInsensitive": true
        },
        "parent": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        },
        "root": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        }
      },
      "root": {
        "options": {
          "propertyNameCaseInsensitive": true
        },
        "parent": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        },
        "root": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        }
      }
    }
  }
]
```

Errors

| Status | Code | Meaning |
| --- | --- | --- |
| 401 | `api_key_required` | not an API key. |
| 403 | `forbidden` | the key lacks the scope in x-required-scopes, or its role or project list excludes this resource. |
| 429 | `rate_limited` | carries Retry-After and error.resetsAt. |
| 500 | `internal_error` | an unexpected error; retry with the same Idempotency-Key where the operation takes one. |

## catalog.steps

`GET /api/public/v1/step-catalog`

Scopes: `workflows.read`

Request

```bash
curl -s -X GET "$REELBOLT/step-catalog" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

Response 200 OK

| Field | Type | Notes |
| --- | --- | --- |
| `steps` | array of StepCard | nullable |
| `steps[].bindableFields` | array of StepCardBindableField | nullable |
| `steps[].bindableFields[].capabilities` | array of string | nullable |
| `steps[].bindableFields[].choices` | array of string | nullable |
| `steps[].bindableFields[].governedByBriefField` | string | nullable |
| `steps[].bindableFields[].label` | string | nullable |
| `steps[].bindableFields[].max` | number (double) | nullable |
| `steps[].bindableFields[].maxLength` | integer (int32) | nullable |
| `steps[].bindableFields[].min` | number (double) | nullable |
| `steps[].bindableFields[].mode` | string | nullable |
| `steps[].bindableFields[].path` | string | nullable |
| `steps[].bindableFields[].types` | array of string | nullable |
| `steps[].bindableFields[].valueKind` | string | nullable |
| `steps[].commonMistakes` | array of StepCardMistake | nullable |
| `steps[].commonMistakes[].fix` | string | nullable |
| `steps[].commonMistakes[].name` | string | nullable |
| `steps[].commonMistakes[].ruleId` | string | nullable |
| `steps[].configFields` | JsonNode |  |
| `steps[].configFields.options` | JsonNodeOptions |  |
| `steps[].configFields.parent` | JsonNode |  |
| `steps[].configFields.root` | JsonNode |  |
| `steps[].costClass` | string | nullable |
| `steps[].lanes` | array of string | nullable |
| `steps[].needs` | array of StepCardNeed | nullable |
| `steps[].needs[].description` | string | nullable |
| `steps[].needs[].kind` | string | nullable |
| `steps[].needs[].lintRule` | string | nullable |
| `steps[].pairsWith` | array of StepCardPairing | nullable |
| `steps[].pairsWith[].next` | string | nullable |
| `steps[].pairsWith[].via` | string | nullable |
| `steps[].produces` | StepCardProduces |  |
| `steps[].produces.outputContract` | string | nullable |
| `steps[].produces.readableBy` | array of string | nullable |
| `steps[].produces.shape` | string | nullable |
| `steps[].purpose` | string | nullable |
| `steps[].readsFromRun` | array of string | nullable |
| `steps[].stepType` | string | nullable |

```json
{
  "steps": [
    {
      "stepType": "example",
      "purpose": "example",
      "costClass": "example",
      "needs": [
        {
          "kind": "example",
          "description": "Example text",
          "lintRule": "example"
        }
      ],
      "produces": {
        "shape": "example",
        "outputContract": "example",
        "readableBy": [
          "example"
        ]
      },
      "readsFromRun": [
        "example"
      ],
      "pairsWith": [
        {
          "next": "example",
          "via": "example"
        }
      ],
      "commonMistakes": [
        {
          "ruleId": "3f2b8c1e-5d4a-4b7e-9a10-2c6d8e0f1a23",
          "name": "Example",
          "fix": "example"
        }
      ],
      "configFields": {
        "options": {
          "propertyNameCaseInsensitive": true
        },
        "parent": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        },
        "root": {
          "options": {
            "propertyNameCaseInsensitive": null
          },
          "parent": {
            "options": null,
            "parent": null,
            "root": null
          },
          "root": {
            "options": null,
            "parent": null,
            "root": null
          }
        }
      },
      "bindableFields": [
        {
          "path": "folder/example.txt",
          "mode": "example",
          "types": [],
          "label": "example",
          "min": 1.5,
          "max": 1.5,
          "maxLength": 1,
          "choices": [],
          "governedByBriefField": "example",
          "capabilities": [],
          "valueKind": "example"
        }
      ],
      "lanes": [
        "example"
      ]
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
