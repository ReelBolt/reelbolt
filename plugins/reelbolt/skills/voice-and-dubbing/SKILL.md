---
name: voice-and-dubbing
description: Add narration, dub a video into another language, redo a spoken line and fix pronunciation in ReelBolt over MCP - the voice tools, the workflows that speak, the consent rule for cloned voices, and what refuses. Use when asked for a voice-over, narration, a dub, a pickup, or a different take of a spoken line.
---

# Voice-over, dubbing and pickups

A voice is made by a workflow's **Voiceover** step, or by a recipe that includes one. The MCP
tools list voices, search the library, add a library voice and save pronunciations; they do not
edit a film's audio in place.

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## Voices

| Tool | Arguments | Use |
|---|---|---|
| `ListProjectVoices` | `projectId` | the voices this project can use, each with an id and whether it is selectable |
| `SearchVoiceLibrary` | `q?`, `language?`, `page?`, `projectId` | search the speech provider's public library by name or language |
| `AddLibraryVoice` | `vendorVoiceId` (from a search), `displayName?`, `projectId` | add one library voice to the project; free; no consent needed |
| `SavePronunciation` | `term`, `spelling`, `caseSensitive?`, `projectId` | make narration say a term as written (an acronym, a name, a brand) |

A **library voice** needs no consent. A **cloned voice** (made from someone's recordings) needs that
person's consent, attested by the customer in the project's **Voices** tab. There is no MCP tool to
clone a voice or to attest consent. If the user asks for a clone, send them to the Voices tab.

`AddLibraryVoice` answers `alreadyAdded` with the id when the project already has that voice, and
refuses an id that is not a public library voice. Use the exact `vendorVoiceId` the search returned.

## Narrate a video

1. `GetProjectReadiness`: does the project have a speech provider and, for a new script, a chat
   provider?
2. Pick the recipe: `ListWorkflowTemplates` with `goal` "narrate my video" / "voice-over". The
   `edit-my-video` recipe can add narration; `narrated-story` is its narration preset; the
   `avatar-clip` recipe speaks a line as an avatar.
3. `GetWorkflowTemplate` to read the fields it takes, including the voice field in `briefBindings`.
4. `ListProjectVoices` / `SearchVoiceLibrary` + `AddLibraryVoice` if the wanted voice is not there.
5. `EstimateWorkflowRun` with the brief; quote it. Speech synthesis is paid; the estimate covers it.
6. `CreateFromTemplate`, then `ExecuteWorkflow` with the voice in the run brief (the template says
   which field). Run and watch with `run-and-watch`.

## Dub a video into another language

The `languages` recipe has the dubbing branch: transcribe, translate, speak, then replace the
dialogue. It needs a transcription provider, a chat model and a speech provider.

1. `ListWorkflowTemplates` with `goal` "dub my video into another language"; `GetWorkflowTemplate`
   with `"languages"` and read its language fields.
2. Set the source and target language in the brief exactly as the template lists them.
3. `EstimateWorkflowRun`; the transcription is billed per audio minute and the translation and
   speech are model calls. Quote the range.
4. Create and run. The result is a new film with the translated speech; the original is untouched.

A dub replaces the dialogue; music and effects are handled by the compile. If the user wants
subtitles instead, see `captions-and-subtitles`.

## Redo one spoken line (a pickup)

When a finished run's narration has one line the user wants different:

1. `GetChangeOptions` with the run's `executionId`: it lists the steps that can change and, for the
   Voiceover step, the lines and the overrides it accepts.
2. `StepChange` with the `executionId`, the Voiceover `stepOrder` (or the line's item id), and an
   `overrides` map keyed by the line (or `*` for every line). Each entry may set `text`, a
   different `voiceId`, `speed`, or a `pronunciation` `{term, spelling}`. Passing only the line you
   name means every other line is carried over free; only the speech that changes is charged.
3. Over MCP there is no pre-spend estimate (the proposal half is collapsed). Tell the user it will
   spend and that the app shows the estimate before the same change; confirm, apply, and watch the
   new run. `GetWorkflowExecution` reports what was charged.

A change request over MCP is one call and there is no card; confirm with the user first. If the
Voiceover step is not listed as changeable, the run cannot be edited this way; make a new run.

## What refuses

- A cloned voice with no consent, or with a consent that was revoked: `VOICE_CONSENT_MISSING`. A
  voice that cannot be found at all: `VOICE_NOT_FOUND`. The run fails; it never falls back to a
  default voice silently. Tell the user to re-attest or pick another voice.
- A library voice id that is not public: refused; search again.
- A line the run did not offer: `CHANGE_NOT_APPLIED`. Name a line `GetChangeOptions` listed.
- Media consent for a hosted avatar voice: see `avatars-and-objects` and `consent-and-budget`.

### Narration gaps are our side

A whole-sources compile with a voice-over lays each spoken line at its own output second from the
project file the Voiceover step registered, on the new renderer. If a line's recording did not reach
the film, the run stops by name and the message says it is a gap on our side — **nothing the
customer changed needs fixing**:

- `NARRATION_LINE_NOT_PLACED`: "… narration line(s) of this edit could not be placed. This is a gap
  on our side: nothing you changed needs fixing, and the film will be made from this line when it
  is closed." Run it again; do not tell the person to remove or change a part.
- `NARRATION_LINE_HAS_NO_FILE`: "A narration line of this film has no audio file in the project, so
  the film cannot be made from it yet. Nothing you changed needs fixing; run it again."

Both are platform failures: the step is refunded, and retrying is the right action. The same voice
rule applies: a voice that may no longer be used fails `VOICE_CONSENT_MISSING` with "The voice a
spoken line was made in may no longer be used … Speak the lines again with a voice you may use."

## Not available over MCP yet

Cloning a voice, attesting consent, and editing a voice track directly on a timeline. Use the app's
Voices tab and the editor.
