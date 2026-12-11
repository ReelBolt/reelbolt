---
title: Ten common tasks
sidebar_position: 2
description: Create a project, upload a file, start a run, poll it, fetch the output, open it as a timeline, apply edits, render, list runs and read usage, each with a curl command and the matching reelbolt command.
---

# Ten common tasks

Each task shows the `curl` call and the matching `reelbolt` command. Every operation name below links to its
entry in the [generated reference](./reference/operations.md), which lists all fields and error codes.

Set these once. The `reelbolt` tool reads its server and key from `reelbolt auth login`; see
[Keys](./keys.md) for how to create a key and which scopes it needs.

```bash
export REELBOLT=https://<your ReelBolt address>/api/public/v1
export REELBOLT_KEY=rbk_...
```

The `curl` examples keep ids in shell variables (`$PROJECT_ID`, `$RUN_ID` and so on). Read each answer for the
value to put in the next call. `reelbolt` commands print the JSON answer, and the generated commands that change
data (all but `files upload`) accept `--idempotency-key` so a retry is safe.

The `reelbolt` examples send request bodies with `--body '<json>'`, which works from any folder. To read a body
from a file instead (`--file body.json`), or to upload a local file (`files upload`), add `--payload-root <dir>`:
the folder must lie inside the git repository that holds your current directory, and the file must sit inside
it. Outside a git repository, run `git init` in the folder first, or use the `curl` form. Without it the command stops with `PAYLOAD_ROOT_REQUIRED` or `PAYLOAD_ROOT_OUTSIDE_REPO`.

## 1. Create a project

Operation [`projects.create`](./reference/projects.md#projectscreate), scope `projects.write`.

```bash
curl -s -X POST "$REELBOLT/projects" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"name":"Launch film","description":"Spring campaign"}'
```

```bash
reelbolt projects create --body '{"name":"Launch film","description":"Spring campaign"}'
```

The answer is `201` with the project and its `id`. Keep it as `$PROJECT_ID`.

## 2. Upload a file

Operations [`files.upload.begin`](./reference/files.md#filesuploadbegin) and
[`files.upload.complete`](./reference/files.md#filesuploadcomplete), scope `files.write`. An upload has three
steps: ask for an address, send the bytes, finish.

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/uploads" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"fileName":"clip.mp4","sizeBytes":1048576,"mimeType":"video/mp4"}'
```

The `201` answer has `uploadId`, `mode`, `parts` (each with `partNumber`, `url` and `expiresAt`),
`partSizeBytes` and `headers`. When `mode` is `single`, send the whole file to `parts[0].url` with the
`headers` from the answer, then finish with an empty body:

```bash
curl -s -X PUT "<parts[0].url>" -H "Content-Type: video/mp4" --data-binary @clip.mp4

curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/files/uploads/$UPLOAD_ID/complete" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" -d '{}'
```

When `mode` is `multipart`, send each slice of `partSizeBytes` to its part `url`, keep the `ETag` header of
every answer, and finish with `{"parts":[{"partNumber":1,"etag":"<ETag>"}]}`. The final answer is the file,
with its `id`.

The command does all three steps, including multipart uploads:

```bash
reelbolt files upload clip.mp4 --project "$PROJECT_ID" --payload-root .
```

To bring in a file from a public address instead, use [`files.import`](./reference/files.md#filesimport):
`reelbolt files import --project "$PROJECT_ID" --body '{"url":"https://example.com/clip.mp4"}'`.

## 3. Start a run

Operation [`runs.create`](./reference/runs.md#runscreate), scope `runs.execute`. Find the app (workflow) id
with `GET /templates` and `POST /projects/{projectId}/workflows`, as in the [quick start](./index.md#3-start-a-run-from-a-template),
or in [Run an app](./apps.md).

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/workflows/$WORKFLOW_ID/runs" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"brief":{"sourceFiles":[{"role":"Video","fileIds":["'"$FILE_ID"'"]}],"notes":"Keep it short."}}'
```

```bash
reelbolt runs create --project "$PROJECT_ID" --workflow "$WORKFLOW_ID" \
  --body '{"brief":{"sourceFiles":[{"role":"Video","fileIds":["'"$FILE_ID"'"]}],"notes":"Keep it short."}}'
```

The answer is `201` with the run and its `id` (`$RUN_ID`). Over the hourly run limit the answer is `202` and the
start is queued; see [Runs](./runs.md).

## 4. Poll a run

Operation [`runs.get`](./reference/runs.md#runsget), scope `runs.read`.

```bash
curl -s "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID" -H "Authorization: Bearer $REELBOLT_KEY"
```

Ask every few seconds until `status` is `succeeded`, `failed` or `cancelled`. On a failure, `failure.code`
and `failure.message` say why. The command polls for you and exits when the run ends:

```bash
reelbolt runs watch "$RUN_ID" --project "$PROJECT_ID"
```

To read the status once, use `reelbolt runs get --project "$PROJECT_ID" --run "$RUN_ID"`. To avoid polling,
subscribe to `run.succeeded` and `run.failed` in [Webhooks](./webhooks.md).

## 5. Fetch an output

Operations [`runs.outputs`](./reference/runs.md#runsoutputs) and
[`outputs.link.create`](./reference/outputs.md#outputslinkcreate), scope `outputs.read`.

```bash
curl -s "$REELBOLT/projects/$PROJECT_ID/runs/$RUN_ID/outputs" -H "Authorization: Bearer $REELBOLT_KEY"

curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/outputs/$STEP_RESULT_ID/link" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

```bash
reelbolt runs outputs --project "$PROJECT_ID" --run "$RUN_ID"
reelbolt outputs link-create --project "$PROJECT_ID" --step-result "$STEP_RESULT_ID"
```

The first call lists the outputs, each with a `stepResultId`, `kind`, `fileName` and `sizeBytes`. The second
returns a `url` and an `expiresAt`; the link works for a short time, so download at once or ask for a new one.

## 6. Open an output as a timeline

Operation [`timelines.createFromRun`](./reference/timelines.md#timelinescreatefromrun), scope
`timelines.write`. Name the run, and the step result when the run has several outputs.

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/from-run" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"source":{"runId":"'"$RUN_ID"'","stepResultId":"'"$STEP_RESULT_ID"'"},"name":"Launch cut"}'
```

```bash
reelbolt timelines create-from-run --project "$PROJECT_ID" \
  --body '{"source":{"runId":"'"$RUN_ID"'","stepResultId":"'"$STEP_RESULT_ID"'"},"name":"Launch cut"}'
```

The answer is `201` with `editTimelineId` (`$TIMELINE_ID`), the first `revision` and `unplacedItems`, the items
that could not be placed, each with a `track`, `itemId`, `label` and `reason`.

## 7. Apply timeline edits

Operation [`timelines.ops.apply`](./reference/timelines.md#timelinesopsapply), scope `timelines.write`. Send the
revision your edit starts from and the operations. Read the current revision with
`reelbolt timelines get --project "$PROJECT_ID" --timeline "$TIMELINE_ID"`.

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/ops" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -d '{"baseRevision":1,"ops":[{"type":"blade","itemId":"<item id>","atFrame":240,"newItemId":"<new id>"}]}'
```

```bash
reelbolt timelines ops-apply --project "$PROJECT_ID" --timeline "$TIMELINE_ID" \
  --body '{"baseRevision":1,"ops":[{"type":"blade","itemId":"<item id>","atFrame":240,"newItemId":"<new id>"}]}'
```

The answer has the new `revision`, `applied`, `appliedCount`, `dropped` and an `inverse` that says whether the
change can be undone (send `"undo": true` with its `changeSetId`). If the timeline moved on since your
`baseRevision`, the answer is `409`; read the timeline again and retry with the new revision. The command
refuses a body without `baseRevision`. See [Timelines](./timelines.md) for the operations.

## 8. Render a timeline

Operations [`timelines.render`](./reference/timelines.md#timelinesrender) and
[`timelines.renders.get`](./reference/timelines.md#timelinesrendersget), scope `timelines.write` to start and
`timelines.read` to poll. `preset` is one of `Hd1080p16x9`, `Uhd4k16x9`, `Vertical9x16`, `Square1x1`,
`Portrait4x5`, `Master`, `AudioOnly` or `Preview`.

```bash
curl -s -X POST "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/render" \
  -H "Authorization: Bearer $REELBOLT_KEY" -H "Content-Type: application/json" \
  -H "Idempotency-Key: $(uuidgen)" \
  -d '{"preset":"Hd1080p16x9","outputFileName":"launch.mp4"}'

curl -s "$REELBOLT/projects/$PROJECT_ID/timelines/$TIMELINE_ID/renders/$EXECUTION_ID" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

```bash
reelbolt timelines render --project "$PROJECT_ID" --timeline "$TIMELINE_ID" \
  --body '{"preset":"Hd1080p16x9","outputFileName":"launch.mp4"}'
reelbolt renders watch "$EXECUTION_ID" --project "$PROJECT_ID" --timeline "$TIMELINE_ID"
```

The start answers `202` with an `executionId`; its credits are held before it begins. The poll reports `status`,
and `hasOutput`, `outputFileId`, `sizeBytes` and `durationSec` once the film is ready. Ask for a download link
with `timelines.renders.outputLink.create` (`POST .../renders/{executionId}/output/link`).

## 9. List runs

Operation [`runs.list`](./reference/runs.md#runslist), scope `runs.read`. Filter with `workflowId` and `status`,
and page with `limit` and `cursor`.

```bash
curl -s "$REELBOLT/projects/$PROJECT_ID/runs?status=succeeded&limit=20" \
  -H "Authorization: Bearer $REELBOLT_KEY"
```

```bash
reelbolt runs list --project "$PROJECT_ID" --status succeeded --limit 20
```

The answer holds `data` and `nextCursor`. Send `nextCursor` as `cursor` for the next page; when it is empty you
have the last page.

## 10. Read usage

Operation [`usage.get`](./reference/usage.md#usageget), scope `usage.read`.

```bash
curl -s "$REELBOLT/usage" -H "Authorization: Bearer $REELBOLT_KEY"
```

```bash
reelbolt usage get
```

The answer has `balance`, `reserved`, `available`, the `plan`, when it `renewsAt`, and the plan allowance
(`allowanceIncludedCredits`, `allowanceUsedCredits` and the period dates). For the caps of the key itself, read
`GET /me`. See [Limits and credits](./limits-and-credits.md).
