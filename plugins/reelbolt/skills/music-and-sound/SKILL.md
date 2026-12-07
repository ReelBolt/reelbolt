---
name: music-and-sound
description: Put music and sound effects on a ReelBolt video over MCP - the free sound library, placing a sound on a moment, generating or swapping music with a workflow, cleaning up audio, and the ducking and beat facts. Use when asked for background music, a sound effect, a better mix, or to remove noise or hum.
---

# Music and sound

Two paths: **place a sound on a moment of the timeline** (a staged change, free) or **run a
workflow** that plans music and effects and renders the film (paid where it uses AI).

Your client shows each tool name with its own prefix; this skill uses the bare `<ToolName>`.

## The free sound library

- `SearchSoundEffects` (`query?`, `category?`, `maxDurationMs?`, `limit?`) finds built-in sounds by
  name, category or length. It returns names, never file ids.
- `AddSoundEffect` (`name`, or `starterSet: true`) copies one sound, or a starter set of about 24
  varied sounds, into the project as ordinary audio files. Free: no credits, not counted against
  storage. Adding one the project already has changes nothing.
- `ListProjectFiles` with `mimePrefix: "audio/"` then gives the file ids; `ReadTimeline` offers them
  as `x1`, `x2`… in the document view.

## Place a sound on the timeline (free, staged)

1. `ReadTimeline` to find the moment: `e1`, `e2`… are the sound-worthy moments the picture analysis
   found (a cut, an impact, an appear). If the view says facts are none, the footage is not
   analysed; see `cut-from-footage`.
2. `PlaceSound` with `clip` (the sound file, `x2`), `anchor` (the moment, `e12`) and optional
   `volume` (`Subtle`/`Normal`/`Strong`) and `timing` (`OnCut`/`Lead`/`Lag`). Say why in `reason`.
3. The change is staged for the person to accept in the editor. It is not in the film yet.

Place music on the timeline with `PlaceMusic`: `track` (a music file), `anchor` (a moment or a
catalogue anchor), optional `intensity` (`Quiet`/`Balanced`/`Feature`), `ducking`
(`Off`/`Light`/`Normal`/`Heavy`) and `fit` (`LoopToFit`/`PlayOnce`). It stages like `PlaceSound`;
the person accepts it. Use a recipe when the music has to be planned against the cut.

## Music and a planned mix (workflow)

Use a recipe when the user wants background music, ducking under speech, beat-synced cuts or a
planned sound design:

- `ListWorkflowTemplates` with `goal` "background music" / "sound effects" / "better mix".
  `edit-my-video` can add music and sound effects; `video-sound-effects` puts sound effects on a
  finished video without cutting it.
- `GetWorkflowTemplate` to read the fields (music on/off, sound-effect level, beat sync) and the
  patches it accepts (`addMusic`, `addSfx`). Do not invent a field.
- `GetMusicBeats` (`fileId`) reads a project audio file's beat grid — tempo, bar lines, drop — as
  words. Free and read-only; use it to explain a beat-synced cut, not to place a beat by hand.
- `EstimateWorkflowRun`, quote, confirm, `CreateFromTemplate`, `ExecuteWorkflow`. Music generation
  is paid; a library track is free; the estimate is the source of truth.

A change request can redo only the music or the sound step of a finished run: `GetChangeOptions`
with the `executionId`, then `StepChange` with that step. Over MCP there is no pre-spend estimate;
the app shows it before the same change, so tell the user it will spend before you apply.

## Clean up audio

`CleanAudio` (`target`, and either `fileId` or `outputId`, optional `outputKind`) cleans a project
file or a finished render:

- `Hum`, `Wind`, `Hiss`, `Echo`, `VoiceBasic` run locally and are free.
- `IsolateVoice` and `RemoveMusic` are the hosted AI cleanups; they need the project's consent,
  which only the person can give in the editor, and are refused over MCP. Say so; do not retry.
- The cleaned result is a new project file; the original is untouched. Start the run and watch it
  with `run-and-watch`; then the person switches the clip to the cleaned file in the editor.

`EnhanceVideo` also improves picture, not sound; see its own skill entry.

## Ducking, levels and what the tools take

- `PlaceMusic` takes `intensity` (Quiet/Balanced/Feature), `ducking` (Off/Light/Normal/Heavy) and
  `fit` (LoopToFit/PlayOnce).
- `PlaceSound` takes only `volume` and `timing` words.
- A workflow's compile step owns music gain, ducking and the loudness target. Change those through
  the recipe's fields or the step's config, not by hand over MCP.

## Cost

The library and `AddSoundEffect` are free. `PlaceSound` is free (staging). Generating music, and a
run that plans or renders sound, is paid; `EstimateWorkflowRun` quotes it. Local audio cleanup is
free; hosted cleanup is paid and blocked over MCP.
