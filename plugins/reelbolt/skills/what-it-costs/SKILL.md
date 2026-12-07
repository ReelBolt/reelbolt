---
name: what-it-costs
description: What a ReelBolt call costs over MCP - which tools are free, which spend credits, how to price a run before it starts, what a hold is, what is refunded, and the per-call and per-hour limits. Use before any paid call, when quoting a price, or when a call is refused for credits.
---

# What it costs

Credits are drawn only where the work costs ReelBolt money: a model call, a generated clip, a
hosted AI service, a render. Reading, staging a timeline change and writing a file are free.
Recorded tool calls are not charges.

`GetCreditBalance` answers `{billingEnabled, balance, reserved, available, plan, renewsAt?}`. When
billing is off it answers `{billingEnabled: false}` and nothing below spends anything.

## Free

- Every read: projects, files, workflows, runs, outputs, timelines (`ReadTimeline`,
  `CheckTimeline`, `DescribeTimelineItem`, `ListTimelineChanges`), the timeline analysis reads
  (`GetMediaAnalysis`, `ReadProjectTranscript`), `GetTimelineRender`, pictures, avatars, voices,
  design system, marketplace search, `SearchSoundEffects`, `SearchPlatformDocs`, `GetMusicBeats`.
- The two timeline **create** tools (`CreateEditTimeline`, `CreateEditTimelineFromRun`), the
  decide and ops tools (`ApplyTimelineChanges`, `RejectTimelineChanges`, `ApplyTimelineOps`,
  including `undo: true`) and every timeline **write** that stages a change (`KeepSpans`,
  `RemoveSpan`, `AddTitle`, `SetLook`, `PlaceSound`, `PlaceMusic`, `AddGraphicAsset`, `AddMove`,
  `AddRamp`, `AddFlash`, `FollowSubject`, `ApplyRegionEffect`, `PinScreen`, `ApplySilenceTrim`,
  `AddNote`, `ReviseItem`, `RemoveItem`): no model call. A render that applies them is paid (below).
- Project and file writes: `CreateProject`, `UpdateProject`, `WriteProjectFile`, `EditProjectFile`,
  `InsertProjectFileLines`, `DeleteProjectFile`, `BeginUpload`/`CompleteUpload` (storage quota
  applies, not credits).
- `AddSoundEffect` (one library sound or a starter set), `SavePronunciation`, `AddLibraryVoice`.
- Object avatars: `CreateObjectAvatar`, `ImportLibraryAvatar`; `CreateAvatarVariant` when you give
  it files.
- Picture layer edits: `AddTextLayer`, `EditPictureLayers`, `DeletePictureLayers`,
  `ChangePictureCanvas`, `ApplyPictureOps`, `AddPictureLayerFromFile`, `SetPictureLayerMatte`,
  `RemovePictureLayerMatte`, `DuplicatePictureDocument`, `DeletePictureDocument`, `ExportPicture`.
- `SaveDesignSystem` (a draft), `DecideDesignChange` `reject`; saving a project version.
- `EstimateWorkflowRun` (it only quotes).

## Paid: what you can price first, and what you cannot

Two paid actions can be priced **before** they spend over MCP:

- **A run.** `EstimateWorkflowRun` (free) before `ExecuteWorkflow`.
- **A specialist turn.** `AskSpecialist` without `quote` returns the estimate and a quote token and
  runs nothing; the call with that token runs it. It needs the user's "allow paid tools" setting;
  when that is off it answers `PAID_TOOLS_OFF`.

Everything else that spends is **one MCP call**. The Propose/Apply pair is collapsed into one call and only the
result comes back, so the proposal's estimate is not returned: **you cannot know the exact
price before the call over MCP.** Tell the user it will spend, and that the app or editor shows the
same estimate before that action runs there. Do not claim a figure you were not given.

| Call | What spends | What you can say before |
|---|---|---|
| `ExecuteWorkflow` | the run's paid steps | `EstimateWorkflowRun`'s range |
| `AskSpecialist` | one colour, sound or titles turn | call without `quote` |
| `CutOutPictureSubject` | one cut-out run | no pre-price over MCP; say it will spend |
| `RunPictureTool` | one AI picture operation | `ListPictureTools` gives a rough per-run price |
| `DesignGraphic` | one designed still | `ListPictureTools` gives a rough per-run price |
| `GenerateSubjectClip` | every take | no pre-price; the answer reports `credits` after it starts |
| `ExtractObjectFromVideo` | the object search, when a finding model is set up and frames are allowed (free with whole frames) | no pre-price |
| `CreateAvatarVariant` | the picture model (free when you give files) | no pre-price |
| `StepChange`, `ReviseComposition` | the new linked run | no pre-price; the answer gives the new run id, and `GetWorkflowExecution` reports what was charged |
| `RenderTimeline` | the encode of the timeline (plan cap + credit preflight) | no pre-price over MCP; the editor's Render dialog shows it; a `402` carries the required figure |
| `ObjectEffect` | the object search (free when the same search was cached) | no pre-price |
| `CleanAudio` | `IsolateVoice`/`RemoveMusic` only (hosted, refused over MCP); `VoiceBasic`/`Hum`/`Wind`/`Hiss`/`Echo` are free | — |
| `EnhanceVideo` | hosted upscale, slow motion and extend; `Denoise` and `MotionBlur` are free | no pre-price |
| `LookAtOutput`, `LookAtPicture` | one small vision call | no pre-price; small |

A run can also re-make work inside a review step (a narration line, a shot, a take). That redo is
part of the run and is in the estimate's "up to" figure. It never changes your saved workflow.

## Price a run before it starts

`EstimateWorkflowRun` (`workflowId` or `templateKey`, optional `brief`) is free. It returns a cost
class (a class, never a price), a usual range, the paid items, and for a review loop the "up to"
figure. Quote the range in one line; say which item is the expensive one.

`ExecuteWorkflow` refuses to start when the credits are not there:

```json
{ "code": "INSUFFICIENT_CREDITS", "message": "…", "missing": 0, "required": 0,
  "balance": 0, "low": 0, "high": 0, "typical": 0 }
```

`required` is the **hold** taken at the start, not the expected cost. Relay `message`; do not retry.
`GetCreditBalance` before a large run.

## Holds and refunds

- A run holds credits at the start, settles to the metered amount as steps finish, and returns the
  unused part at the end.
- A platform failure (a provider outage, an internal error) is refunded. A narration gap
  (`NARRATION_LINE_NOT_PLACED` / `NARRATION_LINE_HAS_NO_FILE`) is one: the step is refunded.
- A failure caused by what the user supplied (bad input, an impossible request), a cancellation, or
  running out of credits keeps what was consumed.
- A step that produced nothing measurable is released.

Do not promise a precise final figure. Say what the estimate said and that the unused hold comes
back.

## Limits

- **Run rate:** per person and project, per rolling hour: **10 runs that can use credits** (anything
  that uses AI models or paid services, and every change to a finished video) and **60 free runs**
  (only fixed editing steps; free runs never use up the 10). Starting a run with **Run** in the
  dashboard is not counted. A refusal says how many you used, the limit and how long to wait.
- **Media sent to AI services:** needs the account switch `mcp_media_egress_enabled`, or a recorded
  project consent. `allowMediaEgress` on a call is the per-call permission and counts only while
  that switch is on. Admin tools are listed only while `mcp_admin_tools_enabled` is on.
- **Payload files:** `payloadFileId` costs nothing in credits; the upload counts against storage
  quota. See `big-payloads`.
- **Per-call model ceiling:** one assistant turn or one MCP call is cut at a deployment ceiling,
  typically 100 credits of model usage. That is not the cost of a run. Hit it, and the call ends;
  split the work.
- **Timeline change set:** 200 staged actions; 60 writes and 600 reads per minute per person per
  project.

## Consent is not a price

Sending the customer's media to an outside service is a separate permission, theirs to give in the
app. It is never granted by paying. Read `consent-and-budget`.
