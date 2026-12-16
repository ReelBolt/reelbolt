# Local editor: what the local engine must serve

The local build of the editor (`npm run build:local-editor` in `web/`) is a static export. It has no server of its own: every call it makes goes to the origin that served it, and that origin is `reelbolt-engine serve --ui <dir>`. This page is the contract between the two. It lists every route the editor calls, the shape of each answer, what the page sends, what it needs from the static files, and which parts of the editor are hidden when the engine says a feature is not available.

The editor's own types are the shapes named here (`web/lib/editing/sync/api.ts`, `web/lib/editing/media/types.ts`, `web/lib/editing/api/media-analysis.ts`). The C# names are the hosted DTOs they mirror (`EditTimelineDto.cs` and the media DTOs). A runnable copy of the contract is in `web/lib/editing/local/__fixtures__/contract/` (one JSON file per answer) and `web/scripts/local-contract-stub.mjs` serves it; a test checks every fixture against the editor's types and validators, so the fixtures cannot drift from the editor.

Each item is marked **core** (needed to open, edit, save and render a timeline) or **later** (the editor calls it from a feature that is not part of that path, or only on a user action).

## 1. Conventions

- The page calls `/api/v1/...` with an absolute path from the origin root, not under `/app`. The pages and files are under `/app/`.
- A JSON refusal is flat: `{ "code": "<snake_case>", "message": "<sentence>" }` plus route-specific fields. The editor reads `message` for the sentence and `code` (then `error` when it is a string) for the machine code, so the envelope used by `/api/public/v1` (`{"error":{"code","message"}}`) is **not** readable by the editor and must not be used on `/api/v1`.
- Validator refusals (`400`) are an array `[{ "path": "<json path>", "message": "<sentence>" }]` (`EditTimelineViolation`).
- A `401` makes the editor treat the session as ended and ask for a sign-in; the local engine answers `401` only when the token is missing or wrong (section 4).
- A `204` has no body. Every other success has a JSON body unless the route is media.
- Dates are ISO 8601 UTC strings. Ids are lowercase GUIDs. A media reference is `file:<projectFileId>` (the only prefix the local engine produces).

## 2. Routes

`{p}` is the project id, `{t}` the timeline id, `{ref}` a media reference (`file:<guid>`; the colon is sent raw by some calls and as `%3A` by the analysis calls, so route on the decoded path).

### 2.1 Open, edit, save

| Need | Method and path | Answer | Status codes |
| --- | --- | --- | --- |
| core | `GET /api/v1/local/capabilities` | `LocalCapabilities` (section 5) | `200`; anything else is the "engine did not answer" state |
| core | `GET /api/v1/projects/{p}/edit-timelines/{t}` | `EditTimelineResponse` (`EditTimelineDto`): `id, projectId, name, revision, document, seedStepResultId, createdAt, updatedAt`, plus `canEdit` (`false` = view only; nothing is ever PATCHed) and `unplacedAnchors` (an array, may be empty) | `200`, `404` |
| core | `PATCH /api/v1/projects/{p}/edit-timelines/{t}` | body `PatchEditTimelineRequest`: `{ baseRevision, ops, document, changeSetId?, changeSetSeen? }`; answer `EditTimelineResponse` with `revision` advanced by one | `200`; `409 { "currentRevision": n }` when `baseRevision` is stale, nothing written; `400 [{path,message}]` when the document breaks the edit-timeline schema or invariants, nothing written; `413` over the size ceiling; `404` |
| core | `GET /api/v1/projects/{p}/edit-timelines/{t}/history?limit=&before=` | `EditTimelineHistory`: `{ id, currentRevision, entries: [{ revision, createdAt, ops, hasSnapshot }], restorableRevisions: [n] }` | `200` |
| core | `GET /api/v1/projects/{p}/edit-timelines/{t}/versions` | `{ "versions": EditTimelineVersion[] }`; a version is `{ revision, name?, cause, createdAt, expiresAt?, createdByName?, actorKind? }` and `cause` is one of `auto, idle, beforeRestore, beforeProposal, beforeRender, milestone, duplicate, import, named` | `200` |
| core | `GET /api/v1/editor/preferences` | `EditorPreferences`: `{ keymap: {}, layouts: [], updatedAt: null }` when nothing is stored | `200` |
| later | `PUT /api/v1/editor/preferences` | body `{ keymap, layouts }`; answer `EditorPreferences` | `200` |
| later | `GET /api/v1/projects/{p}/edit-timelines/{t}/revisions/{rev}` | `EditTimelineRevision`: `{ id, revision, source: "current"\|"snapshot", document }` | `200`; `404 { message, requestedRevision, restorableRevisions }` when no stored document answers |
| later | `PATCH` with a `{ "type": "restore", "revision": n }` op | the restore is a PATCH op; same answers as PATCH | as PATCH |
| later | `POST .../versions` body `{ name, cause: "named"\|"beforeProposal" }` | `EditTimelineVersion` | `201`, `400` |
| later | `PUT` and `DELETE .../versions/{rev}/name` | `EditTimelineVersion` | `200`, `404` |
| later | `GET /api/v1/projects/{p}/edit-timelines` (and `?state=deleted`) | `EditTimelineSummary[]`: `{ id, name, revision, seedStepResultId, createdAt, updatedAt, deletedAt? }` | `200` |
| later | `POST .../edit-timelines`, `POST .../{t}/duplicate`, `PUT .../{t}/name`, `DELETE .../{t}`, `POST .../{t}/restore` | `EditTimelineResponse` (`EditTimelineSummary` for restore, `204` for delete) | `200`, `201`, `204`, `400`, `404` |
| later | `POST .../edit-timelines/import`, `GET .../{t}/export-scope`, export and hand-off downloads (`otio`, `edl`, `srt`, `vtt`, `fcpxml`) | `EditTimelineResponse` with `matched`, `ambiguous`, `offline`; `ExportScope`; file bodies | `200`, `400` with `EditTimelineImportRefused` |

PATCH rules the editor depends on:

- `baseRevision` must equal the stored revision, else `409` with `currentRevision`. The editor then fetches the timeline again and replays its unsaved edits on it; it never retries the same body.
- The server accepts the whole `document` the editor sends once it passes the edit-timeline schema (`EditTimeline.schema.json`, `schemaVersion: 2`) and the engine invariants. `ops` is the audit trail for the history rows; the engine may store it as is.
- A successful PATCH writes a history entry and returns the same body a `GET` would, with the new `revision`.
- The page sends the body as JSON with `Content-Type: application/json`. A save sent as the page hides uses `keepalive`, which browsers cap at 64 KiB, so the editor keeps such a body under that size.

### 2.2 Media pool, derivatives, analysis

| Need | Method and path | Answer | Status codes |
| --- | --- | --- | --- |
| core | `GET /api/v1/projects/{p}/media` | `MediaPoolItem[]`: `{ mediaRef, kind: "video"\|"audio"\|"image", fileName, mimeType, sizeBytes, category: "userFiles"\|"agentFiles"\|"outputFiles", probe, bins: [], filmstripUrl }`. `probe` is `MediaProbe`: `durationSec, fpsNum, fpsDen, width, height, videoCodec, audioCodec, container, audioChannels, audioSampleRateHz, bitrateBps, hasAudio` (the rest optional). `filmstripUrl` is the filmstrip route of the item, or `""` | `200` |
| core | `GET /api/v1/projects/{p}/files` | `[{ id, fileName, mimeType, sizeBytes, category }]` | `200` |
| core | `GET /api/v1/projects/{p}/files/{fileId}/media` | the original bytes of a file (`Range`, section 3) | `200`, `206`, `404`, `416` |
| core | `GET /api/v1/projects/{p}/media/{ref}/derivatives` | `MediaDerivativeRow[]`: `{ id, kind, mimeType, sizeBytes, durationSec, width, height, contentUrl, cameraProfile? }`. `kind` is `proxy, waveform, waveformPeaks, thumbnail, filmstrip, keyframeIndex, stills, stabilizedProxy`. An empty list is a normal answer ("none yet"); the editor then plays the original | `200` |
| core | `POST /api/v1/projects/{p}/media/derivatives/request` | body `{ mediaRef, kinds?, requestedBy?, cameraProfile? }`; answer `{ mediaRef, kinds: string[], requestedBy }` | `202` (published, not ready); see below |
| core | `GET /api/v1/projects/{p}/media/{ref}/filmstrip` | `{ filmstrip: { densities: FilmstripDensity[] } }`; an empty `densities` is a normal answer | `200` |
| core | `GET /api/v1/projects/{p}/media/{ref}/analysis` | `MediaAnalysisStatus`: `{ mediaRef, kinds }` with one `KindStatus { state, reason, requestId, updatedAt, summary }` for each of `silence, shots, motion, transcript, beats, events`; `state` is `none, queued, running, ready, failed, not_applicable`; `transcript` is `not_applicable` while no transcription key is configured, and its ready summary is `{ wordCount, estimatedWordCount, measuredWordCount, gapCount, language }` | `200` |
| core | `GET /api/v1/projects/{p}/local/transcription` | `{ configured, providerHost, model, consent, consentedAt, consentedHost }`; `providerHost`, `model`, `consentedAt` and `consentedHost` are `null` when not set; consent counts only for the host it was given for, so a different configured host answers `consent: false` while `consentedHost` still names the old one | `200` |
| core | `PUT` and `DELETE /api/v1/projects/{p}/local/transcription-consent` | give or withdraw this project's consent to send its audio to the provider; same-origin JSON like every write; answers the `transcription` body | `200`, `409 transcription_not_configured`, `404` |
| core | `GET /api/v1/projects/{p}/local/ai/{cap}` | `cap` is `voice` or `video`. `{ mode, available, reason, providerHost, cloud, consent, consentedAt, consentedTo, capUsd }`: `mode` is `off`, `key` or `cloud`; `providerHost` only in key mode; `consent` counts only for the destination it was given for (the provider host, or `reelbolt-cloud`); `capUsd` only in key mode; the `video` body adds `resolutions` and `aspectRatios`, each an array of lower-case labels the configured model accepts (for example `["480p","768p"]`) or `null` when the engine cannot know (unavailable setup, Higgsfield, cloud aspect ratios); the editor offers only those labels, any casing is accepted on estimate and start | `200`, `404` |
| core | `PUT` and `DELETE /api/v1/projects/{p}/local/ai/{cap}/consent` | give or withdraw consent; answers the status body; `409 ai_not_configured`, `409 ai_not_signed_in` or `409 ai_config_invalid` when the capability is unavailable | `200`, `404`, `409` |
| core | `POST /api/v1/projects/{p}/local/ai/{cap}/estimate` | body `{ params }` (voice: `{ text, voiceId?, language?, speed?, format? }`; video: `{ prompt, durationSec, resolution, aspectRatio }`); answers `{ estimate: { kind: "provider-usd" or "credits", low, high, balanceCredits? } or null, affordable, code?, message? }`; a refusal (not configured, not signed in, consent missing, over the limit, not enough credits) is `affordable: false` with its code and sentence; a video `resolution` the model does not offer is `400 { code: "ai_resolution_unsupported", message }` naming the accepted labels | `200`, `400`, `404`, `502` |
| core | `POST /api/v1/projects/{p}/local/ai/{cap}/start` | body `{ params, acceptEstimate: true, acceptedEstimate: { kind: "provider-usd" | "credits", high } }` where `acceptedEstimate` is the estimate the user accepted; the engine prices again and refuses `409 ai_estimate_changed` (with `estimate: { kind, high }` carrying the new figures) when the kind differs or the new high is above the accepted one, and for cloud forwards the accepted high as `acceptCredits`; answers `{ jobId }`; refusals are flat `409 {code, message}`: `ai_not_configured`, `ai_not_signed_in`, `ai_config_invalid`, `ai_consent_required`, `ai_estimate_not_accepted` (also when `acceptedEstimate` is missing), `ai_estimate_changed`, `ai_busy`, `ai_spend_cap_exceeded`, `ai_endpoint_internal`, and the cloud codes passed through (`INSUFFICIENT_CREDITS`, `PLAN_NOT_ENTITLED`, `ESTIMATE_NOT_ACCEPTED`, `CLOUD_PROVIDER_NOT_CONFIGURED`, `CLOUD_TOO_MANY_JOBS`, `CLOUD_RATE_LIMITED`, `CONTENT_BLOCKED`, `CLOUD_REQUEST_INVALID`, `CLOUD_RESOLUTION_UNKNOWN`, `CLOUD_VOICE_NOT_ALLOWED`, `CLOUD_CREDITS_UNAVAILABLE`, `CLOUD_JOB_NOT_FOUND`, `ai_cloud_response_too_large`, `ai_device_not_accepted`, `ai_cloud_unreachable`, `ai_rate_limited`); `502 ai_provider_failed` when the provider cannot be reached | `202`, `400`, `404`, `409`, `502` |
| core | `GET /api/v1/projects/{p}/local/ai/jobs/{id}` and `POST .../jobs/{id}/cancel` | `{ jobId, capability, state, errorCode, message, fileId }`; `state` is `queued, running, succeeded, failed, cancelled`; `fileId` is the project file of the result once `succeeded` (it is in the media pool) | `200`, `404` |
| core | `GET /api/v1/projects/{p}/media/derivatives/{id}/content` | the derivative bytes (`Range`) | `200`, `206`, `404` |
| core | `GET /api/v1/projects/{p}/media/derivatives/{id}/sheet/{n}/content` | one filmstrip sheet image | `200`, `404` |
| core | `GET /api/v1/projects/{p}/media/bins` and `GET .../media/annotations` | `[]` is a valid answer | `200` |
| core | `GET /api/v1/workflows/events` | a server-sent-events stream (`text/event-stream`); the editor listens for `media.derivative.progress` and the render events. An open stream with only a comment line is a valid, quiet answer | `200` |
| later | `GET /api/v1/projects/{p}/edit-timelines/{t}/object-requests` | `[]` | `200`, or `404 not_available_locally` |
| later | `POST .../media/{ref}/analysis`, `POST .../media/{ref}/analysis/estimate`, `GET .../media/{ref}/analysis/{kind}` | start, price and read an analysis; starting `transcript` is `409 transcription_not_configured` or `409 transcription_consent_required` (flat `{code, message}`) until a key is configured and the project consented; the estimate of a transcript is `{ billingEnabled: false, affordable, credits: null, unavailableReason }` | `202`, `200`, `404`, `409` |
| later | bins, annotations and smart-filter writes under `.../media/bins/**` and `.../media/annotations` | `MediaBin`, `MediaAnnotation` | `200`, `204`, `400` |

How the editor uses the cheap answers (the engine must keep them cheap, because the editor asks often):

- `derivatives/request` is sent once per source when a timeline opens (`requestedBy: "timeline-open"`; the page remembers it per timeline). While a source has no `proxy` row the viewer also asks again (`requestedBy: "preview-retry"`), and the media pool can ask with `requestedBy: "editor-open"`; a camera-profile proxy and a stabilised proxy are asked the same way on a user action. The engine answers `202` every time without starting a second job for a source whose derivatives are queued, running or done. A load of the two-clip fixture timeline sends two requests per source in total.
- `derivatives` and `filmstrip` are read while the page waits for the work to finish; they must answer from the cache without work and without error when nothing exists yet.
- `analysis` is read for each source in the document (at most 8 per document) and polled again while any kind is `queued` or `running`.
- No route in this list may return `5xx` for "not computed yet".

### 2.3 Render

| Need | Method and path | Answer | Status codes |
| --- | --- | --- | --- |
| core | `POST /api/v1/projects/{p}/edit-timelines/{t}/render` | body `RenderEditTimelineRequest`: `{ revision?, range?, preset?, encode?, outputFileName?, registerProjectFile?, loudness?, captions? }`; answer `RenderEditTimelineResponse`: `{ executionId, workflowId, timelineId, revision, preset, outputFileName }` | `202`; `400` with a violation list or `message`; `404` |
| core | `GET /api/v1/projects/{p}/edit-timelines/{t}/renders` | `EditTimelineRenderSummary[]`, newest first: `{ executionId, workflowId, timelineId, status: "Queued"\|"Running"\|"Passed"\|"Failed"\|"Cancelled", startedAt, completedAt, revision, preset, outputFileName, errorMessage, stepResultId, hasOutput, regions, durationSec?, sizeBytes?, outputFileId?, createdAt?, warnings?, skippedItems?, loudness?, captionFiles? }` | `200` |
| core | `GET /api/v1/projects/{p}/files/{outputFileId}/content` (or `/download`) | the finished film (`Range`) when `outputFileId` is set | `200`, `206`, `404` |
| core | `POST /api/v1/projects/{p}/edit-timelines/{t}/render/estimate` | `EditTimelineRenderEstimate`; locally `{ "billingEnabled": false, "affordable": true }` is the whole answer | `200` |
| later | `GET /api/v1/projects/{p}/outputs/{stepResultId}/download` | the output of a render that has a `stepResultId` | `200`, `404` |

The editor polls `renders` while any row is `Queued` or `Running` and stops when none is. A render row must reach a final status; `errorMessage` carries one plain sentence when it is `Failed`.

### 2.4 Called by hidden features

These are called only when the matching feature is available (section 5). With the feature off the page makes no request, so the engine need not serve them.

| Feature | Calls |
| --- | --- |
| `billing` | `GET /api/v1/billing/summary` |
| `avatars` | `GET /api/v1/projects/{p}/avatars/requirements` and the avatar routes under it |
| `object-effects` | `GET /api/v1/projects/{p}/object-effects/consent` |
| `objects` | `GET /api/v1/projects/{p}/media/{ref}/objects` |
| `anchors` | `GET /api/v1/projects/{p}/edit-timelines/{t}/anchors` |
| `ai-helpers` | the proposal and assistant routes (agent suggestions on a timeline, the assistant) |
| `hub-links` | none; the feature gates links out of the editor (section 5) |

## 3. Media and Range rules

- Every media route (`files/{id}/media`, `files/{id}/content`, `files/{id}/download`, `media/derivatives/{id}/content`) answers `GET` and `HEAD` with `Accept-Ranges: bytes` and `Content-Length`.
- `Range: bytes=a-b`, `bytes=a-` and `bytes=-n` answer `206` with `Content-Range: bytes a-b/size` and `Content-Length: b-a+1`. A range that starts past the end answers `416` with `Content-Range: bytes */size`. Without `Range` the answer is `200` with the whole body.
- The viewer's first media request is `Range: bytes=0-`. The decoder then reads the header and the index with further ranges, so the engine must serve many small ranges of one file quickly and may not buffer the whole file per request.
- `Content-Type` is the real type of the file (`video/mp4`, `audio/mpeg`, ...). The hosted API sends content as an attachment; the editor reads these routes with `fetch` and a `<video>` element, both of which accept `Content-Disposition: inline`, and an attachment disposition does not break either, but `X-Content-Type-Options: nosniff` must not turn a correct type into a refusal.
- A path outside the project folder is `404 path_outside_project`, never the bytes.
- No CORS headers: the page and the engine share one origin.

## 4. Auth: what the page sends

- The page sends **no `Authorization` header**. Its `fetch` calls use the default credentials mode, so the browser sends the cookie for the origin on every `/api/v1` call and every `/app/` request.
- The shell sets one cookie on the webview before it loads the editor: `reelbolt_engine_token=<ui-token>` for the engine origin, `Path=/`, `HttpOnly`, `SameSite=Strict`, no `Domain` (host-only). The cookie value is a **UI-only token**, never the public-API bearer token: the engine derives it from the handshake token (for example `HMAC(token, "ui-cookie")`) or generates a separate random one, and accepts it only on `/api/v1/**` and `/app/**`. Browsers send cookies to every port on the host, so a value that also opened `/api/public/v1` would reach any other local service.
- The engine must therefore accept that cookie for `/api/v1/**` and `/app/**` when it was started with `--ui`. This is a change from the rule in `docs/local-engine.md` (bearer header only, cookies refused), which stays true for `/api/public/v1/**`. The comparison stays constant-time. A request with a missing or wrong cookie answers `401 { "code": "unauthorized", "message": "..." }`.
- **Cookie-authenticated writes need a same-origin proof.** `SameSite=Strict` does not separate ports on `127.0.0.1`, so a page served from another local port can send cookie-bearing requests. The engine refuses a cookie-authenticated `POST`, `PUT`, `PATCH` or `DELETE` with `403 { "code": "forbidden_origin", "message": "..." }` unless `Origin` is the engine's own origin (or `Sec-Fetch-Site` is `same-origin`) **and** `Content-Type` is `application/json` (a route that must accept another content type gets its own written rule before the engine implements it). Reads (`GET`, `HEAD`) are not affected.
- **The shell webview refuses navigation to any other origin** than the engine origin: no external link, redirect or frame may leave it.
- The `Host` check stays: a request whose `Host` is not `127.0.0.1:PORT` or `localhost:PORT` is `421 misdirected_request`.
- A `401` ends the editor session: it keeps the edits in its offline queue and shows the sign-in prompt. The local build has no sign-in page; the shell reloads with a fresh cookie.
- **Bootstrap (how the shell obtains the cookie without the token in a URL).** `POST /api/public/v1/ui/bootstrap-code` mints a one-shot code and exists only with `--ui` (without it the namespace's standard unserved `404 not_available_locally` answers; it is not listed in `openapi.json`). It is authenticated by the bearer token only, like the rest of `/api/public/v1` (a cookie opens nothing there), and answers `{"code":"<43-char base64url of 32 random bytes>","expiresInSeconds":10}` with `Cache-Control: no-store`. Codes live in memory only as SHA-256 hashes, live 10 seconds (configurable down, never up), are single use, and at most 4 are outstanding (the oldest is dropped; a new code does not invalidate an older unexpired one). `GET /app/bootstrap?code=<code>&next=<path>` (only with `--ui`, otherwise `404`; no cookie needed) redeems it: a navigation whose `Sec-Fetch-Site` is `cross-site` or `same-site` is `403 {code:"forbidden_origin"}` (shell loads send none, absent or `same-origin`); `next` is optional (default `/app/editor/local/`) and must be a relative path starting with `/app/` with no scheme or authority, no `//`, no backslash, no control or non-ASCII character, no `..` segment after decoding and at most 512 characters, else `400 {code:"invalid_request"}` and the code is not consumed; the hash is compared in constant time and consumed atomically, and a second use, an expired, a wrong, a missing, a malformed or an over-128-character code all answer the same `401 {code:"invalid_bootstrap_code", message}` with no cookie and no redirect. On success the engine sets `reelbolt_engine_token=<ui-token>; Path=/; HttpOnly; SameSite=Strict` (no `Domain`, no `Secure` on http loopback) and answers `302` to the validated `next` with `Cache-Control: no-store`, `Referrer-Policy: no-referrer` and the usual CSP and `nosniff`. The code is checked first, so a matching code always redeems, even during a lockout; non-matching attempts are limited to 10 per minute across the engine (the window is exactly one minute, the failure record holds at most 10 entries), then `429 {code:"rate_limited"}` with `Retry-After` (only failed redemptions count, minting is never limited and failed attempts never invalidate a live code). A `Sec-Fetch-Site` that is anything other than exactly one `same-origin` or `none` value (a repeated header, a comma-joined list, another token), or an `Origin` that is not the engine's own, is `403 forbidden_origin`. The mint route's answers (200, 401, 404) carry `Cache-Control: no-store`, `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`. The code never appears in any log, stderr line, error body, redirect or `engine.json`; the engine does not log request query strings.
- The cookie name is a decision of this contract. The contract stub (`--token <value>`) enforces exactly this cookie and refuses a bearer header, so a client built against the stub fails the same way it would against the engine.

## 5. Capabilities: `GET /api/v1/local/capabilities`

The first request the page makes, before it renders the editor. The editor shows a loader until it answers.

```
{
  "engine": "<engine name and version, a non-empty string>",
  "features": {
    "<feature id>": { "available": true | false, "reason": "<one sentence, optional>" }
  }
}
```

- `engine` must be a string. `features` must be an object. Every entry must be an object whose `available` is a boolean and whose `reason`, when present, is a string. Any other shape is a failure of the whole answer.
- An id that is missing from `features` counts as unavailable. An unknown id is kept and ignored.
- The answer must carry `Cache-Control: no-store`. It describes the running engine, so a cached copy from an older engine would show the wrong features.
- The answer is a `200` with `application/json`. Any other status, a body that is not JSON, a body of the wrong shape, or a failed request is shown as the error state (below).

Feature ids and what each one hides when it is unavailable:

| Id | Hidden when unavailable |
| --- | --- |
| `ai-helpers` | The AI tools launcher in the desktop header, the "AI tools" button of the simple shell, the "AI tools" item and sheet of the phone overflow menu, and the Assist surfaces (the proposal panel in the right panel, in the simple shell and in the phone Assist sheet). Where a surface has room it shows the `reason` (or "Needs ReelBolt cloud or your own keys") instead. |
| `hub-links` | The back link to the timeline list (desktop and simple shell headers) and the review-page link (desktop header in its three forms, phone overflow menu). Nothing is shown in their place. |
| `billing` | The credit and plan summary: no `GET /api/v1/billing/summary` request is made. |
| `avatars` | The avatar requirements and create flows: no `avatars/requirements` request is made. |
| `object-effects` | The region-effect consent read: no `object-effects/consent` request is made. |
| `objects` | The per-source object list: no `media/{ref}/objects` request is made. |
| `anchors` | The anchor catalogue in the attach picker: no `edit-timelines/{t}/anchors` request is made. |
| `voice`, `video-generation` | The voice-over and generate-clip actions of the media pool. Each answers `{ available, mode, reason? }` with `mode` `off`, `key` or `cloud`; unavailable with a named reason (switched off, no key, key unreadable, not signed in). Fixtures: `capabilities.ai-unavailable.json`, `capabilities.ai-available.json`. What the runner passes on the AI stdin document decides these (a capability object may carry `reason`; unknown reasons are ignored; `keyUnavailable: true` is only for a credential store read error): a capability section `{mode: "key", provider: null, reason: "ai_key_missing"}` is unavailable with a sentence naming "Settings > Voice and video" and keeps `mode: key`; `{mode: "off", reason: "ai_settings_invalid"}` is unavailable with `409 ai_config_invalid`; `keyUnavailable: true` is the credential-store sentence. |
| `transcription` | The transcript action of the media panel. Available only when the engine was started with its own transcription key; otherwise unavailable with the reason "Add a transcription key in the ReelBolt app: Settings > AI keys.", or, when the app could not read its saved key, "The ReelBolt app could not read your saved key from the computer's credential store. Open Settings > AI keys and enter it again." (starting a transcript or giving consent is then `409 transcription_key_unavailable` with the same sentence, and the status adds `keyUnavailable: true`). The editor shows the engine's reason text. |

That is 8 feature ids. They are the members of `CapabilityId` in `web/lib/editing/local/capabilities.ts`, and the contract fixtures test fails when the fixtures and that type disagree.

Error state. When the answer fails, the page shows a panel titled "The local engine did not answer" with the code `LOCAL_CAPABILITIES_UNAVAILABLE`, one detail line (`the engine answered 503`, `the answer is not JSON`, `feature "ai-helpers" has no boolean "available"`, `the request failed`) and a **Retry** button that asks again. The editor itself is not rendered in this state. This applies on desktop and on a phone-sized window.

### Refusing a feature at a route

A route that is behind an unavailable feature, or any `/api/v1` route the local engine does not serve, answers `404` with:

```
{ "code": "not_available_locally", "feature": "<feature id, when the route belongs to one>", "message": "<one sentence>" }
```

`not_available_locally` is the same code `/api/public/v1` already uses for unserved paths, in the flat shape the editor reads. The editor treats it like any other refused call: it shows `message` and does not retry. A route that does not exist answers the same code without `feature`.

## 6. Serving the static editor (`--ui <dir>`)

- The directory is the output of `npm run build:local-editor` (`web/.local-editor-out`). It is served under the prefix `/app/`: the file `<dir>/editor/local/index.html` is the URL `/app/editor/local/`. Every asset URL in the pages starts with `/app/` (`/app/_next/static/...`, `/app/cursors/...`, `/app/fonts/...`), so the prefix is not configurable.
- The build uses `trailingSlash: true`. A path that names a directory without the trailing slash answers `308` to the same path with the slash and the query string kept (`/app/editor/local?project=..` goes to `/app/editor/local/?project=..`). A directory with a slash maps to its `index.html`. `/app` is `308` to `/app/`. There is no `index.html` at the root of the export, so `/app/` answers `404`; the shell opens `/app/editor/local/?project=<id>&timeline=<id>` directly.
- Files that are not HTML are served by their exact path. The router also reads the `index.txt` and `__next.*.txt` files next to each page; they are plain text and must be served as files, not as the page.
- A path that escapes the directory (`..`, an encoded `..`, a link out) is `403` or `404`, never a file.
- Cache rules: `/app/_next/static/**` names its files by content, so `Cache-Control: public, max-age=31536000, immutable`. Everything else under `/app/` (every HTML page, the text files, `sw.js`) is `Cache-Control: no-store`, so a new engine with a new editor never mixes with an old page. The capabilities answer and every JSON answer under `/api/v1` is `no-store` too. The handshake file and line are never served.
- The page makes a `HEAD /app/editor/` request (the router checking a link target). Any answer other than a connection failure is fine; the stub answers `404`.
- Every other path outside `/app/` and `/api/` is `404`.
- The pages ask for the same origin only. The engine **must** send `Content-Security-Policy: default-src 'self'; img-src 'self' data: blob:; media-src 'self' blob:; worker-src 'self' blob:; style-src 'self' 'unsafe-inline'; script-src 'self' <sha256 of each inline script>; connect-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'` on every HTML page. The export contains inline scripts for the framework's bootstrap; because the export is static, the hashes are computed from the exported pages when the engine starts (or at build time) and no `'unsafe-inline'` is allowed for scripts. Workers and `blob:` media are used by the viewer. The editor does not depend on any other CSP behaviour.

## 7. Fixtures and the stub

`web/lib/editing/local/__fixtures__/contract/` holds one file per answer:

| File | Route |
| --- | --- |
| `capabilities.available.json`, `capabilities.unavailable.json`, `capabilities.malformed.json` | `GET /api/v1/local/capabilities` (the third is a body the editor must refuse) |
| `edit-timeline.json` | `GET` and the answer of `PATCH` on one timeline (two clips, 120 frames at 30 fps) |
| `edit-timelines.json`, `edit-timeline-history.json`, `edit-timeline-versions.json`, `edit-timeline-renders.json` | list, history, versions and renders |
| `render-accepted.json`, `render-passed.json` | the `202` answer of `render` and the finished row the stub then lists |
| `patch-conflict.json` | the `409` body |
| `feature-refused.json` | the refusal body of section 5 |
| `media-pool.json`, `files.json`, `media-derivatives.json`, `media-filmstrip.json`, `media-analysis.json`, `derivatives-request.json`, `media-bins.json`, `media-annotations.json` | the media routes |
| `editor-preferences.json` | `GET /api/v1/editor/preferences` |
| `media/clip1.mp4`, `media/clip2.mp4` | two 2-second H.264 clips (320x180, one with AAC audio), made by `web/scripts/make-contract-media.mjs` with `ffmpeg` |

`node web/scripts/local-contract-stub.mjs --ui web/.local-editor-out --caps <mode> [--port N] [--token T]` serves them and the exported editor. It prints one JSON line (`{"url":...,"caps":...}`) when it is listening. The capability modes are `available`, `unavailable`, `malformed` (wrong shape), `down` (`503`) and `not-json`. `GET /__log` returns the request log and `GET /__requested` the count of `derivatives/request` calls per source. PATCH is stateful in memory: a stale `baseRevision` answers `409`, a good one advances the revision, and `history` and `GET` follow.

The stub is a test double for the editor, not an engine: it does not validate documents, it stores whatever `document` a PATCH sends, and it never computes anything.

## 8. Not covered

- Windows and macOS behaviour of the viewer; the contract is the same, only Linux and Chromium were exercised.
- Writes to project files other than the timeline and the render output (upload, import of media, folder links).
- Anything under `/api/public/v1`; it keeps its own contract in `docs/local-engine.md`.
