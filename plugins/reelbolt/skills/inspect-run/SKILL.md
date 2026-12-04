---
description: Inspect a ReelBolt project's workflows and the status of a recent run through the ReelBolt MCP tools. Use when asked what workflows a ReelBolt project has, how a run went, which step failed, or why an execution is stuck.
---

# Inspect a ReelBolt project and its runs

Answer "what workflows does this project have?", "how did the last run go?" and "is it done yet?" with the ReelBolt MCP
tools. The server is registered as `reelbolt`, so in this session its tools are named
`mcp__plugin_reelbolt_reelbolt__<ToolName>`.

## How page context crosses MCP

Project-scoped tools read the project from an optional `context` object, and almost all also accept
an explicit `projectId` argument. The MCP server adds the `context` object to every bridged tool's
input schema:

```json
"context": {
  "projectId": "<uuid>",
  "workflowId": "<uuid>",
  "imageDocumentId": "<uuid>",
  "editTimelineId": "<uuid>"
}
```

All four properties are optional. The server removes `context` from the call's `arguments` and
sends it as the separate `context` field of the tool call, so it never collides with a tool's own
arguments. A tool's real arguments — `workflowId`, `limit`, `executionId` — stay in `arguments` as
normal. The edit timeline can also be given in `context.editTimelineId` (the timeline tools default
to it, checked against the project); they take `editTimelineId` as their own argument too
(`ReadTimeline` uses the most recently changed timeline when both are omitted).

## Find the project

`ListProjects` needs **no project in context** and lists the projects the caller owns (id, name,
description, status, timestamps). Use it to turn a project name the user mentioned into a
`projectId`. `GetProject` then returns one project with a `fileCount` and `workflowCount`; omit its
`projectId` argument to read the project in `context`, or pass one explicitly.

The project id is also the UUID in the ReelBolt dashboard URL for the project. Never invent one, and
never assume the first project in a list is the one the user meant — ask if it is ambiguous.

## Flow

1. **Resolve the project** — `ListProjects` with no `context`. Keep the `projectId` you need.
2. **Orient on the project's files** (optional) — `ListProjectFiles` with
   `context: { "projectId": "<uuid>" }`. File metadata only; it does not return file contents.
3. **List the workflows** — `ListWorkflows` with `context: { "projectId": "<uuid>" }`. Returns id,
   name, step count, `requiresUserInput` and timestamps.
4. **Read one workflow's steps** — `GetWorkflow` with
   `context: { "projectId": "<uuid>", "workflowId": "<uuid>" }`, or omit `workflowId` to use the
   workflow open on the user's page. It returns every step's agent, label, step type and full
   configuration JSON — in exactly the shape `ValidateWorkflow` and `SaveWorkflow` accept.
5. **List recent runs** — `ListWorkflowExecutions` with `context: { "projectId": "<uuid>" }`,
   newest first. Narrow with `"workflowId"` in `arguments` when the question is about one workflow;
   `"limit"` defaults to 10. Each row carries `status`, which is one of `Queued`, `Running`,
   `Passed`, `Failed`, `Cancelled`.
6. **Check a run quickly** - `GetExecutionStatus` with `{ "executionId": "<uuid>" }`. It answers at
   once: `status`, `terminal`, progress (`stepsTotal`, `stepsDone`, the current step), credits
   charged so far, the error if it failed and the playable `outputs`. While the run is going it adds
   `retryAfterSeconds`. Use it to ask "is it done?"; to wait for a run see the `run-and-watch` skill.
7. **Read one run in detail** - `GetWorkflowExecution` with `context: { "projectId": "<uuid>" }` and
   the run id in `arguments`: `{ "executionId": "<uuid>" }`. This is the call that answers "which
   step failed, and why": per-step `status`, `durationMs`, `tokensUsed`, `creditsCharged`,
   `fromCache`, `producedVideo`, `outputId`, `failureCode`, `failureClass` and `errorDetails`, plus
   top-level `errorMessage`, `totals` and `warnings` (for example a requested resolution that was not
   applied). Previewed step output is truncated.
8. **Look at what a run produced** - a step with `outputId` produced a playable output. `GetOutput`
   (`outputId`) returns its name, type, size, duration, a download link that expires in about 15
   minutes (hand it over, do not store it) and frame sheets. `LookAtOutput` (`outputId`, optional
   `question`, `atSeconds`, `eventId`, `executionId`, `allowMediaEgress`) sends up to 6 stills to a
   vision model and answers what is on screen; it costs one small model call, so use it when the
   user asks about the picture itself. When the frame shows an avatar or an object and the project
   has not recorded its media consent, the call needs `allowMediaEgress: true` and the account's MCP
   media setting; see `outputs-and-publishing`.
9. **Ask what happens in a video without watching it** - `ListVideoEvents` (by `section` such as
   `c2`, by `types`, a `limit`, a `source`) lists the moments a video analysis found, strongest
   first; `DescribeVideoWindow` (`fromEventId`, `toEventId`) gives every event between two ids, a
   coarse motion curve in words, and the speech lines of that window. Both are free, read-only,
   ids-and-words only, capped at 2,000 tokens a call and 6 reads a turn. They read the newest
   analysis of the project, or the run named by `executionId`.
10. **Check credits** - `GetCreditBalance` (no arguments) returns `balance`, `reserved` and
   `available` in whole credits, the plan and when it renews, or `billingEnabled: false`.

## Report

Use `GetExecutionStatus` for "is it done" and `GetWorkflowExecution` for "what went wrong". Give the workflow name, the run's status, the failing step, and the error text **verbatim**. Do not
turn an error string into a diagnosis the error does not support. `ListWorkflowExecutions` already
carries an `errorMessage` per run, so check there before drilling into the run. A previewed step
output is truncated — say so rather than implying you read all of it.

## Which renderer made the film

A run's page shows **"This run used the previous renderer because …"** when the new renderer could
not take it, with one of: its steps branch in a way the new renderer cannot follow; the promo is
missing its scriptwriter or author; it has an editing room but no video compile; it cleans or
enhances media beside the film, which the new renderer would drop; its recipe has a shape the new
renderer does not cover yet; or the new renderer was not in use when it started. The MCP run detail
does not carry the renderer today: if the person quotes that sentence, relay it and do not invent a
renderer or a reason.

## Two things that surprise people

- **A refusal is a result, not a failure.** An authority refusal, a plan-gate refusal, a rate-limit
  refusal and an unknown workflow all come back as the tool's own JSON text with `isError: false`,
  because the text is meant to be read. Relay it. Retrying the identical call will not change it.
- **A review may have changed things inside the run.** A review step's output lists `adjustments`
  (each `applied` or `refused`, with why; `kind: "change"` re-made an item such as a narration
  line), and the next review's `previousAdjustmentRerun` says what that redo cost. The saved
  workflow is never changed; report the changes as this run's.
- **A narration gap is our side.** `NARRATION_LINE_NOT_PLACED` and `NARRATION_LINE_HAS_NO_FILE`
  both say nothing the customer changed needs fixing: the step is refunded, and the right answer is
  to run it again — never to tell them to remove or change a part of their edit. See
  `voice-and-dubbing`.
- **Stay read-only while investigating.** The tools above write nothing (`LookAtOutput` costs a small model call but changes no data). Writing is a separate,
  explicitly confirmed flow — see the `author-workflow` skill.
