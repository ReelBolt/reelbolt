---
name: captions-and-subtitles
description: Add, translate or change captions and subtitles in ReelBolt over MCP - burn them into the picture or get SRT/VTT sidecar files, from the languages recipe, and know what the transcript does and does not give you. Use when asked for captions, subtitles, a translated version, or to explain why a caption is wrong.
---

# Captions and subtitles

Captions are made by a **workflow run**, not by a timeline tool. There is no MCP tool that adds a
caption item to a timeline today. So the job is: pick the right recipe, set its fields, price it,
run it, and check the result.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Decide what the user wants

| Ask | What to make |
|---|---|
| "put captions on the video" | burn-in: one finished film with the words in the picture |
| "give me the subtitle file" | sidecar: the film plus SRT/VTT files saved as project files |
| "both" | burn-in and sidecar in one run |
| "translate it" | the translated-subtitles branch: transcribe, translate, then burn in or sidecar |
| "dub it" | the dubbing branch: transcribe, translate, speak it, replace the dialogue (see `voice-and-dubbing`) |

Ask which of burn-in and sidecar they want; do not assume. Burn-in cannot be turned off later
without re-rendering; sidecar files can be loaded elsewhere.

## The recipe

1. `ListWorkflowTemplates` with `goal` set to the ask (e.g. "add subtitles", "translate my video").
   The `languages` recipe carries the subtitle, translated-subtitle and dubbing branches.
2. `GetWorkflowTemplate` with `"languages"`: read its `briefBindings` (the run fields it reads, such
   as language and source language) and its `availablePatches`. Do not invent a field: only the
   fields it lists.
3. `GetProjectReadiness`: confirm the project has the video and a chat provider. Transcription also
   needs a transcription provider; translation needs a chat model.
4. `EstimateWorkflowRun` (`templateKey: "languages"`, optional `brief`). Transcription is billed by
   the minute of audio; translation and the caption work are model calls. Quote the range.
5. Show the user the recipe, the fields you will set and the price; get an explicit yes.
6. `CreateFromTemplate` with `"languages"`, the `brief` fields, and a name. It saves the workflow
   and starts nothing. Relay `needsBeforeRunning`.
7. `ExecuteWorkflow` (see `run-and-watch`). It renders the film; a sidecar run adds the caption
   files to the project.
8. `GetExecutionStatus` and `GetWorkflowExecution` for the result; `GetOutput` for the film and its
   link; `ListProjectFiles` with `mimePrefix: "text/"` or the file names to find the SRT/VTT.

For the old recipe names (`video-subtitles`, `video-subtitles-translated`), they resolve to the
`languages` recipe with a preset. Prefer `languages` and its own fields.

## What the transcript gives you, and what it does not

- In `ReadTimeline`, the document view lists spoken lines as `l1`, `l2`… with their **text only**.
  That is enough to judge what is said, not to place a caption at a second.
- The timeline gives no timed transcript over MCP: no per-word times, no downloadable SRT of the
  current cut. The editor shows the timed captions; a subtitle run produces the timed files.
- Captions spoken by a generated voice use the sanitized spoken text, so a word the voice says
  differently is not fixed here; fix the script or the pronunciation (`SavePronunciation`) and run
  again.

## Changing captions in an existing timeline

The person edits captions in the ReelBolt editor: the text, timing, look (`clean`, `bold`,
`boxed`, `outline`, `spotlight`) and position. Over MCP you can:

- **render the captions the timeline already has** with `RenderTimeline`'s `captions` word:
  `none`, `burnIn` (default), `sidecar` or `both`. Sidecar files become project files; the film and
  the link come back from `GetTimelineRender`. See `render-and-fetch`;
- **read the timed transcript** with `ReadProjectTranscript` (`mediaRef`, `fromSec`, `toSec`): words
  with their own start, end and confidence — enough to check a line or build a caption list;
- change what is said by editing a script or a narration line in the workflow that made it
  (`StepChange` with the Voiceover step) and run again;
- re-run the `languages` recipe on a new cut;
- look at the result with `LookAtOutput` (one small vision call) to check the words are legible.

## Not available over MCP yet

There is no caption-item tool: adding captions to a timeline is the editor's work or the
`languages` recipe. The render burns or sidecars the captions a timeline already has; the timed
transcript is read with `ReadProjectTranscript`.

## Cost in one line

Transcription is billed per audio minute; translation and captioning are model calls; a sidecar run
writes files (storage, not credits). The estimate is the source of truth; quote it before running.
