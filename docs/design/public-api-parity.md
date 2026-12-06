# Public API parity with the assistant surface

Status: planned and in slices. The machine-readable contract is
`inference/src/ReelBolt.Inference.Api/Services/PublicApi/PublicApiToolMap.cs`, enforced by
`inference/tests/ReelBolt.WorkflowEngine.Tests/PublicApi/PublicApiToolMapTests.cs`.

## The decision

The assistant reaches capabilities through a closed set of chat tools, published over MCP. The
public API must reach the same capabilities, shaped as REST entities rather than chat tools. The
parity is written down and tested: every published MCP tool maps to one entity operation or to a
named exclusion. A new tool that is neither mapped nor excluded fails the build.

The map is the drift guard. It is also the roadmap: a row with no route is a gap, and the gap list
below is the real scope of the work.

## Entities and operations

An operation is named `<entity>.<operation>` and is served by one route. Collections and items are
ordinary REST; an action is a `POST` on a sub-resource.

| Entity | Collection / item | Action sub-resources (examples) |
|---|---|---|
| projects | `GET/POST /projects`, `GET/PATCH/DELETE /projects/{id}` | `/readiness`, `/versions`, `/voices`, `/avatars`, `/design-system` |
| files | `GET/POST /projects/{id}/files`, `GET/DELETE /projects/{id}/files/{fileId}` | `/content`, `/lines`, `/outline`, `/download-link`, upload begin/complete |
| workflows | `GET/POST /projects/{id}/workflows`, `GET/PATCH/DELETE …/{workflowId}` | `/validate`, `/clone`, `/estimate`, `/runs` |
| runs | `GET /projects/{id}/runs`, `GET …/{runId}` | `/stop`, `/retry`, `/resume`, `/outputs`, `/revisions`, `/change-requests` |
| timelines | `GET/POST /projects/{id}/timelines`, `GET/PATCH …/{timelineId}` | `/render`, `/ops`, `/follow`, `/silence-trim`, `/proposals` |
| picture documents | `GET/POST /projects/{id}/picture-documents`, `GET/PATCH …/{documentId}` | `/layers`, `/operations`, `/graphics` |
| templates, catalogue | `GET /templates`, `GET /templates/{key}` | `GET /step-catalog`, `GET /step-schemas` |
| styles, design systems | `GET/PUT /styles` … | |
| voices, avatars | project sub-resources | `/voices`, `/avatars`, `/subject-clips` |
| marketplace | `GET /marketplace/recipes` … | `/projects/{id}/marketplace-copies` |
| usage | `GET /usage` | |
| social | `GET /social-accounts`, `GET /social-posts` | `/performance` |

Routes are entity-shaped. A route exists because the resource makes sense to someone who has never
heard of the assistant, not because a tool exists. Where several tools share one operation (the
staged timeline edits become one ops batch; `GetOutput` and `GetExecutionStatus` read the run) the
map names the same operation more than once, deliberately.

## Authority: no second model

An API key is a hidden service-account Member user of the workspace. Every public route resolves
the caller through the same project-access and plan gates the dashboard uses; scopes are an
additional gate, never a replacement. The OAuth flows below issue the same public principal and the
same scopes. A route that skips a check the assistant path performs is a security defect.

Human-only refusals carry over. Several assistant tools refuse an action unless a person confirmed it
in the app or the call came from a particular surface (approving a design change, restoring a whole
project, granting source-media egress, the consent and statement checks for audio cleanup, video
enhance, object effects and object avatars). A public route that reuses such a tool must apply the
same refusal to a public-API caller, through one shared check with a test per refusal, before the
route ships.

Excluded tools are those an API key can never satisfy, or that have no customer-data entity:

| Tool | Reason |
|---|---|
| ListAgentsAdmin, ListInferenceProviders, TestInferenceProvider, CreateInferenceProvider, UpdateInferenceProvider, DeleteInferenceProvider, GetDecisionCalibration | Platform administrator only; an API key acts as a workspace Member; a CLI OAuth grant acts with its user's live organization role |
| ListSkills, AssignAgentSkills | Workspace Owner or Admin only; an API key acts as a workspace Member; a CLI OAuth grant acts with its user's live organization role |
| SearchPlatformDocs | The assistant's own documentation search; no entity and no customer data |

`WatchExecution` is chat-only and is not in the published catalogue; polling is `GET …/runs/{id}`.
The two social write pairs are not published over MCP (always-ask) and therefore not mapped.

## The gap

15 of the 122 mapped tool rows have no route yet (107 are routed). That is more than one
release, so parity ships in slices (below) rather than being thinned.

### Already served (23 operations, 26 tools)

projects list/get/create; files list/get/delete/import/upload/download-link; workflows
list/get/create/delete/estimate; runs create/list/get/outputs/stop; templates list; timelines
create/get/update(ops)/render/renders/output-link; outputs link.

### Missing, by entity at design time (83 operations, 96 tools; 76 remain after the core-entity slice)

| Operation | Tools |
|---|---|
| `agents.list` | ListAgents |
| `catalog.stepSchemas` | ListStepSchemas |
| `catalog.steps` | GetStepCatalog |
| `files.content` | ReadProjectFile |
| `files.edit` | EditProjectFile |
| `files.insert` | InsertProjectFileLines |
| `files.lines` | ReadProjectFileLines |
| `files.outline` | GetProjectFileOutline |
| `files.write` | WriteProjectFile |
| `marketplace.recipes.get` | GetMarketplaceRecipe |
| `marketplace.recipes.list` | SearchMarketplaceRecipes |
| `media.analysis.get` | GetMediaAnalysis |
| `media.beats` | GetMusicBeats |
| `media.events.list` | ListVideoEvents |
| `media.events.window` | DescribeVideoWindow |
| `media.transcript.get` | ReadProjectTranscript |
| `outputs.copyToFiles` | SaveOutputAsFile |
| `outputs.look` | LookAtOutput |
| `pictureDocuments.*` | DescribePictureDocument, ListPictureTools, LookAtPicture, CreatePictureDocument, AddTextLayer, EditPictureLayers, DeletePictureLayers, ChangePictureCanvas, RunPictureTool, DesignGraphic |
| `projects.avatars.*` | ListProjectAvatars, CreateObjectAvatar, ExtractObjectFromVideo, CreateAvatarVariant, ImportLibraryAvatar |
| `projects.changes.get` | GetProjectChanges |
| `projects.delete` | DeleteProject |
| `projects.designSystem.*` | GetDesignSystem, ListDesignChanges, SaveDesignSystem, DecideDesignChange |
| `projects.marketplaceCopies.create` | CopyMarketplaceRecipe |
| `projects.media.cleanup` | CleanAudio |
| `projects.media.enhance` | EnhanceVideo |
| `projects.postText.write` | WritePostText |
| `projects.pronunciations.save` | SavePronunciation |
| `projects.readiness` | GetProjectReadiness |
| `projects.soundEffects.add` | AddSoundEffect |
| `projects.subjectClips.create` | GenerateSubjectClip |
| `projects.update` | UpdateProject |
| `projects.versions.*` | ListProjectVersions, SaveProjectVersion, RestoreProjectVersion |
| `projects.voices.*` | ListProjectVoices, AddLibraryVoice |
| `runs.changeOptions` | GetChangeOptions |
| `runs.changeRequests.create` | StepChange |
| `runs.revisions.create` | ReviseComposition |
| `socialAccounts.list` | ListSocialAccounts |
| `socialPosts.*` | ListScheduledPosts, GetPostPerformance |
| `soundEffects.search` | SearchSoundEffects |
| `styles.*` | ListStyles, SaveStyle |
| `templates.get` | GetWorkflowTemplate |
| `timelines.changes.*` | ApplyTimelineChanges, RejectTimelineChanges, ListTimelineChanges |
| `timelines.check` | CheckTimeline |
| `timelines.createFromRun` | CreateEditTimelineFromRun |
| `timelines.follow` | FollowSubject |
| `timelines.items.get` | DescribeTimelineItem |
| `timelines.objectEffects.create` | ObjectEffect |
| `timelines.ops.apply` | ApplyTimelineOps and the thirteen staged-edit tools |
| `timelines.pins.create` | PinScreen |
| `timelines.proposals.create` | AskSpecialist |
| `timelines.regionEffects.create` | ApplyRegionEffect |
| `timelines.silenceTrim.create` | ApplySilenceTrim |
| `usage.get` | GetCreditBalance |
| `voices.library.search` | SearchVoiceLibrary |
| `workflows.clone` | CloneWorkflow |
| `workflows.patch` | PatchWorkflow |
| `workflows.steps.mediaOverlay.set` | SetMediaOverlay |
| `workflows.validate` | ValidateWorkflow |

Every one of these is a capability the assistant already has. `timelines.ops.apply` is the largest:
the public timeline route today takes a full document plus ops; the assistant applies one bounded
ops batch server-side through the shared write core, and the public route will reuse that core.

## Slices

1. **Contract (this document, the map, the test).** No route changes.
2. **Spec and existing routes.** Every served operation gets a complete request/response schema,
   error codes, scope and example in the OpenAPI document; CI fails on drift and on an untyped
   response. Docs for today's routes are corrected in the same slice.
3. **Core entities.** project update/delete/readiness; file content read/write/edit/insert/outline;
   workflow patch/clone/validate; template get; agents list; step catalogue; usage; pronunciations;
   sound effects.
4. **Timelines and media.** create-from-run; server-side ops batch; silence trim, follow, region
   effect, pin screen, proposals; media analysis, transcript, beats, video events.
5. **Pictures and design.** picture documents end to end (layers, canvas, operations, graphics,
   look); styles; design systems.
6. **Assets and publishing.** voices; avatars and subject clips; audio cleanup; video enhance; object
   effects; media overlays; project versions; marketplace; social reads; post text; revisions and
   change requests.
7. **OAuth.** Authorization code with PKCE and a loopback redirect for the foreground CLI, device
   flow for headless machines.
8. **Generated reference.** The published API section is generated from the same OpenAPI document.

Done means the map passes with zero unmapped tools, every gap row has a route, both OAuth flows work
against a deployment, and a developer can perform the ten common operations from the docs alone:
create a project, upload a file, start a run, poll it, fetch the output, open it as a timeline,
apply edits, render, list runs, read usage.

## OAuth

Two flows, GitHub-CLI shape, same authority and scopes as an API key.

- **Authorization code + PKCE, loopback redirect.** Public client, no secret, PKCE `S256` mandatory.
  The CLI opens `GET /api/public/v1/oauth/authorize?response_type=code&client_id=…&redirect_uri=http://127.0.0.1:<port>/callback&scope=…&state=…&code_challenge=…&code_challenge_method=S256`.
  The browser carries the dashboard session; the endpoint renders a consent page naming the scopes,
  then `302`s to the exact loopback URI with a single-use code (5 minutes). The CLI exchanges it at
  `POST /api/public/v1/oauth/token` with the verifier. Redirect URIs are loopback only (`http` on
  `127.0.0.1`/`[::1]`, any port), matched exactly, never a path outside `/callback`.
- **Device flow, headless.** `POST /oauth/device/code` → `device_code`, `user_code`,
  `verification_uri`, `interval`, `expires_in`; the user approves on the verification page signed in;
  the CLI polls `POST /oauth/token` with `grant_type=urn:ietf:params:oauth:grant-type:device_code`
  and backs off on `slow_down`. Codes are hashed, single use, rate-limited.
- **Tokens.** Access token (short-lived) and refresh token (rotating, single use), both stored
  hashed, bound to the user, the active workspace and the granted scopes. The public API accepts
  them through the same guard as an API key; the scopes are `ApiScopes` and nothing else.
- **Storage guidance.** The CLI uses the OS keyring where available and a `0600` file otherwise;
  never a world-readable config, never the process arguments.

## OpenAPI and the published reference

`docs/public-api/openapi-v1.json` is generated by Swashbuckle from the `public-v1` controller group
and served at `/api/public/v1/openapi.json`. CI already fails when the committed file drifts.

Completeness rules enforced from the spec-and-routes slice:

- every operation has a request schema (when it takes a body), a typed success response, the shared
  `401`/`429`, and every named refusal it can answer with;
- `x-required-scopes` is present and non-empty on every operation that is not anonymous;
- no `additionalProperties: true` on a request or success part a client consumes (the error envelope
  stays open on purpose: a refusal passes the source gate's extras through);
- every operation carries at least one example;
- nothing internal in the document: no memo ids, role names, staging hosts or internal paths.

The published API section is generated from the same document by a first-party script under
`docs-site/scripts/`, committed, and checked by CI (`git diff --exit-code`). One source, so the docs
cannot describe a route that does not exist.
