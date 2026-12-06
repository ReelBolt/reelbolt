# MCP tool inventory

What this plugin's skills are written against. Read from the server code, not from old docs.

- **Chat surface:** 153 tools (152 when no chat thread is attached).
- **MCP catalog:** **132** tools = 101 base + 31 timeline.
  - 101 base: 52 standalone + 47 collapsed Propose/Apply pairs + `BeginUpload` + `CompleteUpload`.
  - The two social pairs (schedule and cancel a post) are **not** published over MCP.
  - The chat-only `WatchExecution` is **not** published over MCP.
  - Admin tools are 9 MCP entries, absent unless the account's admin-tools setting is on.
- **Timeline family:** 7 reads + 23 writes + `AskSpecialist`.
  - Reads: `ReadTimeline`, `DescribeTimelineItem`, `ListTimelineChanges`, `CheckTimeline`,
    `GetTimelineRender`, `GetMediaAnalysis`, `ReadProjectTranscript`.
  - Decide: `ApplyTimelineChanges`, `RejectTimelineChanges`. Ops: `ApplyTimelineOps` (with
    `undo: true`). Create: `CreateEditTimeline`, `CreateEditTimelineFromRun`. Render:
    `RenderTimeline`. Silence: `ApplySilenceTrim`.
  - The seventeen staging writes are all stageable today.
- **What stays in the app:** live collaboration, team steering and the editor's own hands-on tools.
  Nothing on the timeline is listed as missing over MCP.

## Coverage: every published capability has a skill

| Group | Tools | Skill |
|---|---|---|
| Start / orientation | `ListProjects`, `GetProject` | `start-here`, `inspect-run` |
| Projects and files | `CreateProject`, `UpdateProject`, `DeleteProject`, `ListProjectFiles`, `ReadProjectFile`, `ReadProjectFileLines`, `GetProjectFileOutline`, `WriteProjectFile`, `EditProjectFile`, `InsertProjectFileLines`, `DeleteProjectFile`, `BeginUpload`, `CompleteUpload`, `ImportFileFromUrl` | `start-here`, `author-workflow`, `pictures` |
| Workflows and recipes | `ListWorkflows`, `GetWorkflow`, `ValidateWorkflow`, `SaveWorkflow`, `PatchWorkflow`, `CloneWorkflow`, `DeleteWorkflow`, `ListWorkflowTemplates`, `GetWorkflowTemplate`, `GetProjectReadiness`, `EstimateWorkflowRun`, `CreateFromTemplate`, `ExecuteWorkflow`, `StopExecution`, `ListWorkflowExecutions`, `GetWorkflowExecution`, `GetExecutionStatus`, `ListStepSchemas`, `GetStepCatalog`, `ListAgents`, `ListStyles`, `SaveStyle` | `author-workflow`, `run-and-watch`, `inspect-run`, `what-it-costs` |
| Timeline | `CreateEditTimeline`, `CreateEditTimelineFromRun`, `ApplyTimelineChanges`, `RejectTimelineChanges`, `ApplyTimelineOps`, `RenderTimeline`, `GetTimelineRender`, `GetMediaAnalysis`, `ReadProjectTranscript`, `ReadTimeline`, `DescribeTimelineItem`, `ListTimelineChanges`, `CheckTimeline`, `KeepSpans`, `RemoveSpan`, `PlaceMusic`, `PlaceSound`, `AddTitle`, `AddGraphicAsset`, `PinScreen`, `ApplySilenceTrim`, `SetLook`, `AddMove`, `FollowSubject`, `AddRamp`, `AddFlash`, `ApplyRegionEffect`, `ReviseItem`, `RemoveItem`, `AddNote`, `AskSpecialist` | `edit-timeline`, `cut-from-footage`, `snapping-points`, `pin-a-screen`, `render-and-fetch`, `music-and-sound`, `motion-graphics-and-overlays`, `what-it-costs` |
| Outputs and publishing | `GetOutput`, `LookAtOutput`, `SaveOutputAsFile`, `WritePostText`, `ListSocialAccounts`, `ListScheduledPosts`, `GetPostPerformance`, `SearchMarketplaceRecipes`, `GetMarketplaceRecipe`, `CopyMarketplaceRecipe` | `outputs-and-publishing` |
| Pictures | `DescribePictureDocument`, `ListPictureTools`, `LookAtPicture`, `AddTextLayer`, `EditPictureLayers`, `DeletePictureLayers`, `ChangePictureCanvas`, `RunPictureTool`, `DesignGraphic`, `CreatePictureDocument` | `pictures` |
| Video, audio and events | `CleanAudio`, `EnhanceVideo`, `SetMediaOverlay`, `ObjectEffect`, `GreenScreenInsert`, `ListVideoEvents`, `DescribeVideoWindow`, `GetMusicBeats`, `SearchSoundEffects`, `AddSoundEffect` | `music-and-sound`, `motion-graphics-and-overlays`, `inspect-run` |
| Voices | `ListProjectVoices`, `SearchVoiceLibrary`, `AddLibraryVoice`, `SavePronunciation` | `voice-and-dubbing` |
| Avatars and objects | `ListProjectAvatars`, `ListAvatarLibrary`, `CreateObjectAvatar`, `ExtractObjectFromVideo`, `CreateAvatarVariant`, `ImportLibraryAvatar`, `GenerateSubjectClip` | `avatars-and-objects` |
| Change requests and revisions | `GetChangeOptions`, `StepChange`, `ReviseComposition` | `voice-and-dubbing`, `music-and-sound`, `outputs-and-publishing` |
| Project history | `ListProjectVersions`, `GetProjectChanges`, `SaveProjectVersion`, `RestoreProjectVersion` | `outputs-and-publishing` |
| Brand and design system | `GetDesignSystem`, `ListDesignChanges`, `SaveDesignSystem`, `DecideDesignChange` | `design-system` |
| Knowledge and credits | `SearchPlatformDocs`, `GetCreditBalance` | `start-here`, `what-it-costs` |
| Admin (gated, 9 entries) | `ListInferenceProviders`, `TestInferenceProvider`, `CreateInferenceProvider`, `UpdateInferenceProvider`, `DeleteInferenceProvider`, `ListAgentsAdmin`, `ListSkills`, `AssignAgentSkills`, `GetDecisionCalibration` | none: absent from the catalog unless the account's admin-tools setting is on; a call when off is `MCP_ADMIN_TOOLS_DISABLED`. No skill teaches them. |

## Timeline writes: create, stage, or not yet

**Create:** `CreateEditTimeline` (blank) and `CreateEditTimelineFromRun` (from a workflow step
result's manifest).

**Stage (17):** `KeepSpans`, `RemoveSpan`, `PlaceSound`, `PlaceMusic`, `AddTitle`,
`AddGraphicAsset`, `SetLook`, `AddMove`, `AddRamp`, `AddFlash`, `FollowSubject`,
`ApplyRegionEffect`, `PinScreen`, `ApplySilenceTrim`, `AddNote`, `ReviseItem`, `RemoveItem`.

**Decide:** `ApplyTimelineChanges` (accept your open set), `RejectTimelineChanges`.

**Ops and undo:** `ApplyTimelineOps` (one atomic batch of the closed 34-op catalogue; `undo: true`
with `changeSetId` applies an accepted set's stored undo).

**Render and fetch:** `RenderTimeline`, `GetTimelineRender`.

**Analysis reads:** `GetMediaAnalysis`, `ReadProjectTranscript`.

Each has a worked sequence in `skills/edit-timeline`, `skills/render-and-fetch`,
`skills/snapping-points`, `skills/pin-a-screen` or the skill for its job. `AskSpecialist` is
documented with its estimate-first flow in `skills/edit-timeline` and `skills/what-it-costs`.

## Deliberately not in a skill

| Tool | Why |
|---|---|
| `WatchExecution` | chat-only; `GetExecutionStatus` is the MCP answer, and `run-and-watch` uses it. |
| `SchedulePost`, `CancelScheduledPost` (the pair) | not published over MCP; always-ask actions in the dashboard. `outputs-and-publishing` says so. |
| `WaitForExecution` | removed; not a tool. |
| `Propose*` / `Apply*` names | not MCP tools; the server collapses each pair into the single name above. |
| Admin tools | gated; no skill describes how to use them, because the catalog hides them unless the account has them. |

## Keeping this true

`tools/list` on the server is the source of truth. When a tool is added, removed or becomes
stageable, this file and the matching skill change in the same commit. A skill may not name a tool,
argument or code that is not in the merged catalog.

## CLI skill and hook

- `skills/reelbolt-cli`: `allowed-tools: Bash(reelbolt *)`; public API entities on the CLI, the rest on MCP.
- `hooks/hooks.json`: SessionStart (startup, resume, clear, compact) runs `bin/reelbolt-probe.mjs`.
- The probe prints one line from fixed text plus a validated `version` and `path`, capped at 500 characters.
