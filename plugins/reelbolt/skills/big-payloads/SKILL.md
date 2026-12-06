---
name: big-payloads
description: Send a large JSON document to a ReelBolt tool as an uploaded file instead of writing it out in the call - which tools accept payloadFileId, the upload steps over HTTP, the stdio payloadFile path, the keys a payload may not carry, and every PAYLOAD_* refusal. Use when a workflow, patch, step change, picture-layer list, design system or style is long, or when a call answered a PAYLOAD_* code.
---

# Big payloads: send a file, not the document

Some tools take a whole document as their arguments: a workflow's steps, a patch, a list of picture
layers, a design system, a style. Written inline, that document is often produced twice: once in
your plan and once in the tool call, and the second copy is where a dropped step or a stray field
comes from. These tools accept an optional `payloadFileId`: write the document once, upload it, and
pass the file's id. The tool reads the file and runs on its contents exactly as if you had passed
them inline.

## Which tools take it

`payloadFileId` is on these published tools (your client may show a prefix on each name):

`SaveWorkflow`, `PatchWorkflow`, `StepChange`, `EditPictureLayers`, `DeletePictureLayers`,
`RunPictureTool`, `SaveDesignSystem`, `SaveStyle` and `ValidateWorkflow`; the tool list in your client is the final word, since a few picture tools (`ApplyPictureOps`, `CutOutPictureSubject`) accept it too.

No other tool takes it. The timeline tools (`KeepSpans`, `AddTitle`, `PlaceMusic`,
`ApplyTimelineChanges` and the rest) do not: their arguments are ids and words, not a document.

## Over HTTP (a remote MCP connection)

1. `BeginUpload` (`fileName`, `sizeBytes`, optional `contentType`, `directoryPath`, `projectId`).
   It writes nothing and returns an `uploadToken` and a write-only presigned `url`.
2. `PUT` the bytes to that `url`. If your client cannot make an HTTP `PUT`, use the stdio path or
   send the arguments inline instead.
3. `CompleteUpload` (`uploadToken`, optional `projectId`). It returns `fileId`.
4. Call the tool with `payloadFileId: <fileId>` and leave out the arguments the file supplies.

The file must be text and hold one JSON **object** of at most 1 MiB. Its top-level members become
the call's arguments. Upload needs Edit on the project and a verified email, and counts against the
storage quota.

## Over stdio (a local server you started)

Pass `payloadFile`: a path to a JSON file the server reads. The path is resolved under
`REELBOLT_MCP_PAYLOAD_ROOT` (default: the server's working directory), and after resolving links it
must still be inside that root. Over HTTP `payloadFile` is refused with
`PAYLOAD_FILE_UNSUPPORTED_ON_HTTP`; use the upload steps above.

## What a payload may not carry

A payload file may not set `confirmationToken`, `context`, `payloadFile` or `payloadFileId`.
Passing the same key inline and in the file is `PAYLOAD_KEY_CONFLICT`: give each argument in one
place. A payload adds no authority: the tool still checks that the caller may do the change, and a
write still needs the user's explicit yes first.

## Refusals

Nothing runs and nothing is written on a refusal.

| Code | Do |
|---|---|
| `PAYLOAD_FILE_NOT_FOUND` | Check the `fileId` and the project; upload again. |
| `PAYLOAD_FILE_UNAVAILABLE` | The file is quarantined or held for review. Tell the user; do not retry. |
| `PAYLOAD_FILE_NOT_TEXT` | Upload it as `application/json` or another text type. |
| `PAYLOAD_FILE_TOO_LARGE` | Over 1 MiB. Split the change into several calls. |
| `PAYLOAD_FILE_INVALID_JSON` | Fix the JSON; the root must be an object. |
| `PAYLOAD_KEY_CONFLICT` | Remove the key from the call or from the file. |
| `PAYLOAD_KEY_NOT_ALLOWED` | The file sets a key this tool does not take, or one of the four above. Remove it. |
| `PAYLOAD_PATH_OUTSIDE_ROOT` | (stdio) Move the file under `REELBOLT_MCP_PAYLOAD_ROOT`. |
| `PAYLOAD_FILE_UNSUPPORTED_ON_HTTP` | (HTTP) Use `BeginUpload`, `PUT`, `CompleteUpload`. |

## The digest in the answer

A successful answer carries `payload: {fileId, sha256, bytes, arguments}`, where `arguments` lists
the names the file supplied. Over stdio the text names the file and its digest instead. That is the
proof the right file was used: do not read the document back to check it.

## When not to use it

For a small change (a rename, one setting, a short list) pass the arguments inline: a file adds
three calls (`BeginUpload`, `PUT`, `CompleteUpload`) and saves nothing when you would write the
document only once anyway. The saving is real for a long document you would otherwise write twice.
For bulk file work from a terminal, the `reelbolt-cli` skill may be cheaper still.
