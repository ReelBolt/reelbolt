---
name: when-something-refuses
description: What a ReelBolt refusal means and what to do next - the refusal codes an MCP call returns, the sentence to say back, and the fix. Use when a ReelBolt call answers ok:false, an error, a 4xx, an insufficient-scope or credits message, or when the user asks why something was refused.
---

# When something refuses

A refusal is an answer, not a crash. Most refusals come back as the tool's own JSON with
`isError: false`: read it, relay the message, and change something. Retrying the identical call
never helps. Only a few are transport-level errors (unknown tool, scope, admin tools).

## First, read the shape

- `{ "ok": false, "error": "…", "allowed": [...] }` — a timeline tool refused. `allowed` is the
  closed word or lane list when there is one.
- `{ "code": "…", "message": "…", … }` — a policy refusal (credits, plan, rate, consent, app
  fields). The `message` is written for the user; relay it.
- `{ "ok": false, "violations": ["…"] }` — a staged change did not compile, or the tool is not
  stageable yet.
- Plain text with `isError: true` — the call could not run at all (scope, admin tools, the
  per-call ceiling, the tool does not exist).
- HTTP `404` — the tool name is unknown (an old `Propose*`/`Apply*` name is not an MCP tool; the one `Apply*` name that is, besides the timeline tools, is `ApplyPictureOps`). A
  foreign or missing id is the tool's own `not_found` result, not an HTTP 404.

## The codes you will meet

| Code / text | Means | Say, and do |
|---|---|---|
| `unknown_id` | an alias is not one the current timeline offers | Re-read with `ReadTimeline`; aliases move when the document changes. Use the current id. |
| `id_required`, `bad_id`, `one_id_only`, `too_many_ids` | an id argument is missing, malformed, or the tool takes exactly one | Fix the argument; ids look like `i3`, `l12`, `e4`, `x2`. |
| `unknown_<word>`, `allowed` | a word is outside the closed set | Use one of `allowed`. |
| `text_empty`, `text_refused`, `text_held` | a title or note was empty, refused by moderation, or held | Write real text; if refused, do not retry the same words. |
| `action_cap` | 200 staged actions or 200 ops already | Ask the person to accept the set; start a new one. |
| `BASE_REVISION_REQUIRED` | an apply or ops call came without `baseRevision` | Read again and pass the revision you read (1 or more). |
| `NO_OPS`, `UNKNOWN_OP`, `OPS_TOO_LARGE` | an ops batch is empty, names an op outside the closed 34, or is too big | Fix the batch; the whole call wrote nothing. |
| `VALIDATOR_VIOLATION`, `DOCUMENT_INVALID`, `DOCUMENT_TOO_LARGE` | the edit would produce an invalid or oversized document | Read `violations` (path and message) and fix the edit; nothing was written. |
| `OP_REFUSED` | one op could not apply (with the op and reason) | Fix that op; the document is unchanged. |
| `CHANGE_SET_HAS_OPS` | a pending set already holds an edit-op batch | Accept or reject that set first; stage the next batch as its own set. |
| `CHANGE_SET_HAS_CHANGES` | a pending set already holds staged changes, so the silence trim cannot join it | Accept or reject that set first; stage the trim as its own set. |
| `CHANGE_SET_BUSY` | another write staged to the set first | Re-read and retry; nothing was written twice. |
| `TOO_MANY_GAPS`, `SILENCE_TRIM_TOO_LARGE`, `POLICY_REQUIRED`, `POLICY_INVALID`, `SCOPE_INVALID`, `TRIM_REFUSED` | a silence trim was refused: too many gaps (20,000 on one source or 50,000 in all), too large a document, a missing/invalid policy or scope, or an op the trim could not apply | Narrow the scope or fix the policy; nothing was staged. |
| `NARRATION_LINE_HAS_NO_FILE`, `NARRATION_LINE_NOT_PLACED` | a spoken line's recording did not reach the film: **our gap**, not the customer's edit | Say nothing they changed needs fixing; the step is refunded; run it again. Never tell them to remove or change a part. |
| `CHANGE_SET_NOT_APPLIED`, `CHANGE_SET_ALREADY_UNDONE`, `UNDO_COVERS_OPS_ONLY`, `UNDO_UNAVAILABLE` | undo needs an accepted ops-only set with a stored undo | Undo only an accepted ops batch, once; a set that also holds staged actions is reverted as its own change. |
| `revision_snapshot_missing`, `invalid_window` | `ListTimelineChanges` has no stored snapshot for that revision; or the read window is invalid | Drop `sinceRevision` (use the latest), or pass a valid frame/second window. |
| `media_required`, `no_analysis`, `unknown_region`, `not_a_clip`, `not_analysed_media`, `unknown_media`, `analysis_unavailable`, `step_content`, `unknown_track` | an analysis or screen call: no media, no analysis yet, a region/track not in the analysis, a non-clip anchor, or a `Step` content reference | Run the analysis first, use an id the analysis lists, anchor on a clip, and use a file or rendered step result instead of `Step`. |
| `transcript is not an analysis kind` | `GetMediaAnalysis` was asked for `transcript` | Use `ReadProjectTranscript` for words. |
| `unknown_lane`, `lane_not_readable`, `lane_not_writable` | a lane word is wrong or not yours | Use a lane from `CheckTimeline`'s `writable`. |
| `not_found`, `timeline_unreadable`, `no_timeline` | no such project/timeline, or none chosen | `ListProjects`, then pass the right `projectId`/`editTimelineId`. |
| a `dropped` list | the document moved while your set was open, so the set was re-pinned | Re-read; a change whose target is gone was dropped. Restage what still applies. |
| `INSUFFICIENT_CREDITS` | the hold is bigger than the balance | Relay `message` and `missing`; do not retry; offer a cheaper run or a top-up. |
| `PLAN_NOT_ENTITLED` (with `feature`) | the workspace's plan lacks that capability | Name the feature in plain words, from `feature` (for example `resolution`, `video_generation`, `avatars`, `audio_generation`, `social_publishing`, `audio_cleanup`, `video_enhance`, `avatar_objects`). Do not work around it. |
| `RUN_RATE_LIMITED`, `REVISION_RATE_LIMITED`, `PROPOSAL_RATE_LIMITED` | too many runs/proposals this hour | Say how long to wait; wait, or start it in the dashboard. |
| `egress_consent_is_the_customers` | a write tried to turn on sending footage out | Do not retry. Tell the person to switch it on in the app for that step. |
| `media_egress_not_allowed` | a per-call media permission (`allowMediaEgress`) over MCP, but the account setting `mcp_media_egress_enabled` is off | Tell the person to turn on "Let connected tools (MCP) allow sending my media to outside AI model providers (other companies)" on the "Media and connected tools (MCP)" card in Settings > Security (the refusal text may say "Settings > Assistant", the same card), or allow it in the editor. |
| `APP_INPUT_MISSING`, `APP_INPUT_INVALID`, `APP_INPUT_MODEL_UNAVAILABLE`, `APP_INPUT_MODEL_NOT_IN_PLAN` (with `inputId`) | an app field was missing, invalid, or names a model not offered | Fill `brief.inputs` with a value from the app's own field list; name the field in `inputId`. |
| `APP_MANIFEST_INVALID` | an app page names an input no step can read | Fix the manifest; never hand the checker a field it cannot use. |
| `WL015` (in `needsBeforeRunning` or findings) | media consent is off for a step that needs it | It is the person's switch in the app. Relay it. |
| `VIDEO_SOURCE_NOT_CHOSEN`, `AVATAR_NOT_CHOSEN`, `VIDEO_MODEL_UNSUPPORTED` | the run cannot start: a step has no source, no avatar, or a model that cannot do the job | Fix the step (choose a file, an avatar, another model) or pick a different recipe. |
| `RUN_NOT_FINISHED`, `STEP_NOT_COMPLETED` | a change request needs a finished run/step | Wait for it to finish, or choose a completed step. |
| `USE_COMPOSITION_REVISION` | the change is to the film itself, not one step | Use `ReviseComposition` for the film, `StepChange` for a step. |
| `CHANGE_NOT_APPLIED`, `SCRIPT_REWRITE_INVALID` | a change request found nothing to change, or a rewrite changed the scene count | Restate the change with an item or scene the run offered; do not retry blindly. |
| `BRIEF_FIELD_NOT_CHANGEABLE`, `BRIEF_FIELD_NOT_USED` | a run setting cannot be changed in a change request, or the run does not read it | Change it in a new run, or drop it. |
| `APP_INPUTS_STALE`, `INPUT_CHANGES_BRANCH`, `APP_INPUT_NOT_USED` | a field changed since the step was made, or the field is on another branch | Start a new run, or change only a field this path uses. |
| `PAID_TOOLS_OFF` | `AskSpecialist` was called while the account's "allow paid tools" setting is off | Tell the person to turn on "allow paid tools" in their MCP settings; offer a free path meanwhile. |
| `MCP_ADMIN_TOOLS_DISABLED` | the tool is an admin tool and `mcp_admin_tools_enabled` is off for the account | It is not available; the person's administrator can enable it, then reconnect. |
| `PAYLOAD_FILE_NOT_FOUND`, `PAYLOAD_FILE_UNAVAILABLE`, `PAYLOAD_FILE_NOT_TEXT`, `PAYLOAD_FILE_TOO_LARGE`, `PAYLOAD_FILE_INVALID_JSON` | the `payloadFileId` file is missing, held, not text, over 1 MiB, or not a JSON object | Fix or re-upload the file, or pass the arguments inline; see `big-payloads`. Nothing ran. |
| `PAYLOAD_KEY_CONFLICT`, `PAYLOAD_KEY_NOT_ALLOWED` | the file sets a key also passed inline, a key the tool does not take, or `confirmationToken`, `context`, `payloadFile`, `payloadFileId` | Give each argument in one place and remove the forbidden key. |
| `PAYLOAD_PATH_OUTSIDE_ROOT` | (stdio) the `payloadFile` path leaves `REELBOLT_MCP_PAYLOAD_ROOT` | Move the file under that root. |
| `PAYLOAD_FILE_UNSUPPORTED_ON_HTTP` | (HTTP) `payloadFile` was sent | Use `BeginUpload`, `PUT`, `CompleteUpload` and pass `payloadFileId`. |
| `insufficient_scope` | the OAuth grant does not include this tool | Reconnect and approve the assistant-tools scope. |
| `unknown tool` (HTTP 404) | the name is not in the catalog | Check the skill's exact tool name; an old `Propose*`/`Apply*` name is not an MCP tool (`ApplyPictureOps` and the timeline tools are). |
| The per-call ceiling message (`isError: true`) | one call used the most model usage it may | Split the work into smaller calls. |

## Rules

- Relay the message in the user's words; never invent a diagnosis the error does not support.
- Never retry a refusal unchanged. Change the argument, the plan, or the ask.
- Never work around a consent, plan, scope or admin refusal. Those are the product's boundaries.
- A staged timeline change is not applied until the person accepts it; "it refused" and "it is
  waiting for you" are different answers. Say which one it is.
