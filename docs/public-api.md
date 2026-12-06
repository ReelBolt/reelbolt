# Public API (internal design)

Customer docs: [`user-guide/api/`](user-guide/api/index.md). This page records how the API is built.

## Flag and config

`PublicApi:Enabled` (env `PUBLIC_API_ENABLED`, default `false`) is read by the Inference API and by web
(server-side, to hide the page). Off: the ApiKey handler fails every key, `/api/public/v1/**`,
`/api/v1/org/api-keys/**` and `/api/v1/org/webhooks/**` answer `404`, and the webhook consumer and worker do
nothing. Other keys in `PublicApi:*`: `MaxKeysPerOrg` (50), `MaxLifetimeDays` (365), `RateLimit:RequestsPerMinute` (300), `RateLimit:WritesPerMinute` (60), `AuditRetentionDays` (90),
`IdempotencyHours` (24), `ExpiryWarning:Enabled` (true), `RunQueue:MaxQueuedPerKey` (20), `RunQueue:PollSeconds` (15), `RunQueue:BatchSize` (5),
`RunQueue:StaleStartingMinutes` (5), `Webhooks:MaxEndpointsPerOrg` (10), `Webhooks:DisableAfterHours` (72),
`Webhooks:PreviousSecretHours` (24), `Webhooks:RetentionDays` (30), `Webhooks:PollSeconds` (5), `Webhooks:BatchSize` (50),
`Webhooks:Concurrency` (8), `Webhooks:TimeoutSeconds` (10).

## Authentication

- A policy scheme (`JwtOrApiKey`) picks the `ApiKey` handler for `Authorization: Bearer rbk_...` and
  `JwtBearer` for everything else. The Go API never sees keys; nginx routes `/api/public/` to inference only.
- Key format `rbk_<id>_<secret>`: a 12-character id for lookup, a 32-byte secret. Stored: id, SHA-256 of the
  token, last four. Only the key id is logged or audited.
- The handler reads the key row on every call (no cache) and builds the principal: `sub` = the key's service
  user, role from that user's membership, `scope`, `api_key_id`, never platform admin. Failures:
  `invalid_api_key`, `api_key_revoked`, `api_key_expired`, `api_key_inactive`. The plan is re-checked on every request (402 after a downgrade). Scope refusals are audited.
- Revoke cancels the key's running and queued work, disables the webhooks the key created, and stops the engine acting for it. A key may retry or resume only runs it started (403 `run_not_owned_by_api_key`).
- One scope model with MCP OAuth tokens: the `scope` claim. The guard (`McpScopeGuard`, general scope guard)
  refuses a scoped principal on every route unless the endpoint declares a scope it holds
  (`[RequireScope]`, or `AnyApiKeyScope`). Public endpoints are fail-closed: a public endpoint without a
  declared scope answers `scope_not_declared`, and an unscoped session JWT gets `api_key_required`. This
  closes the earlier gap that MCP tokens were not scope-limited on REST routes (PR #581).
- Project restriction lives in `ProjectAccessService`: a key with a project list gets `NotFound` for other
  projects; list endpoints filter; such a key cannot create projects.

## CLI OAuth

The CLI signs in with OAuth 2.1, GitHub-CLI shape, and receives the same public principal and the same
`ApiScopes` an API key has. There is no second authority model: an access token is a `Bearer rbo_...`
credential judged by the ApiKey handler, and it sets `sub` to the signed-in user, `org` to the active
workspace, the user's live `orgRole` (re-read from the database on every request), `platformAdmin=false` always, and
`scope`; it carries `oauth_token_id` (never `api_key_id`), so the same scope guard, rate limiter and audit
apply. A platform admin gets no platform authority through the CLI: the admin API and the engine admin token
stay refused, and the CLI is a workspace credential only. Webhook management (`webhooks.manage`) over OAuth
needs the Owner or Admin role, as the dashboard does (other roles get 403 `webhooks_admin_role_required`);
an OAuth principal changes only the endpoints its user created. A grant ends when the user's sessions are
invalidated (password change or reset, sign out everywhere): the access token is refused with
`oauth_token_revoked`, and the next refresh revokes the whole token family. A revoked or expired access token
is named at the edge (`oauth_token_revoked`, `oauth_token_expired`) so the CLI knows to refresh. A requested
`scope` on the token or refresh call may be narrower than the grant and is then what the token and its refresh
chain carry; a queued run is authorized by the grant (live user, membership, family not revoked, refresh token
unexpired, not a service account), not by the one-hour access token. `media.egress` is an API-key scope only: authorize, device and refresh refuse it with `invalid_scope`, and a run start
(direct or queued) from an OAuth credential that sets `inputs.allowMediaEgress` is refused with 403
`media_egress_not_available_for_oauth`. `webhooks.manage` is granted at consent or device approval only to an Owner
or Admin. A reused authorization code revokes the tokens it issued; a refresh after the user left the organization
revokes the family, so re-adding the user does not revive it. Refresh and revoke serialize on the family, and a
second device approve or deny of one code fails. Token and device-code responses carry `Cache-Control: no-store`. Each sign-in is its own token family with its own rate-limit bucket and queue cap, so signing in again starts fresh limits; refreshing a token does not.
The browser pages (`authorize`, `consent`, `device`) are not part of the OpenAPI document. Rows a still-running
older release queued in `api_run_requests` after this migration are adopted by the dispatcher (one conditional
update, so no start happens twice); the old table is dropped by a later contract migration. When two refreshes race on one refresh
token, the loser revokes the whole family on purpose, so concurrent CLI processes must share one refresh. The
public routes still apply their own project/plan gates.
`GET /me` describes the OAuth grant (user, organization, scopes, token expiry and createdAt,
`actingAs.type: "oauth"`, no per-key budget); API-key responses are unchanged. Queued run requests and
their listing/cancel, the queue cap, the idempotency scope and the rate limit are keyed by the grant's stable token family (`api_run_requests_v2.oauth_family_id`), so refreshing a token resets none of them; the run's initiator is
the user and `workflow_executions.api_key_id` stays null, so no per-key spend row is written. Webhooks
are filtered by organization, and owned endpoints by the acting user when OAuth created them.

- **Authorization code with PKCE, loopback.** The CLI opens the browser at
  `GET /api/public/v1/oauth/authorize` with `response_type=code`, `client_id=reelbolt-cli`, a loopback
  `redirect_uri` (`http://127.0.0.1:<port>/callback` or `http://[::1]:<port>/callback`, exact match,
  path exactly `/callback`), the requested scope, `state` and an S256 `code_challenge`. The browser's
  dashboard session authorizes it on the consent page; approving returns a single-use code (5 minutes)
  to the exact redirect URI with the same `state`. The CLI chooses the port, listens only on loopback,
  and may open the system browser itself.
- **Device flow, headless.** `POST /api/public/v1/oauth/device/code` returns `device_code`, `user_code`,
  `verification_uri`, `interval` and `expires_in`; the user opens the verification page signed in and
  approves. Polling `POST /api/public/v1/oauth/token` with
  `grant_type=urn:ietf:params:oauth:grant-type:device_code` answers `authorization_pending`,
  `slow_down`, `access_denied` or `expired_token`.
- **Tokens.** `POST /oauth/token` with `authorization_code` or `refresh_token` returns
  `access_token` (1 hour), `refresh_token` (30 days, rotating, single use) and `scope`. Reusing a
  consumed refresh token revokes the whole family. `POST /oauth/revoke` revokes a family and always
  answers 200, so a token cannot be enumerated. Only SHA-256 hashes are stored; tokens, codes and
  verifiers are never logged.
- **CLI storage.** Keep the refresh token in the OS keyring where available; otherwise write a `0600`
  file in the user's config directory (never a world-readable file, never a command-line argument).
  Refresh on start; on `invalid_grant`, run the flow again.
- **nginx.** `location ~* ^/api/public/v1/oauth/` sits before the `/api/public/` block: it translates the
  dashboard cookie to `Authorization $auth_header` (the browser pages need it), forwards `Cookie`, sets
  `Host $host` for the verification URI, limits through the existing `public_api` zone and logs with
  `public_api_log` (no query, no header). The server-to-server surface below is unchanged.
  The anonymous routes (`token`, `device/code`, `revoke`) have their own location that blanks
  `Authorization` and adds the per-address `public_oauth` zone.
- **Client address.** The per-address limits in the application key on `X-Real-IP`, which nginx overwrites
  on every proxied request. The header is believed only when the socket peer is listed in
  `PublicApi:TrustedProxies` (env `PUBLIC_API_TRUSTED_PROXIES`: comma-separated addresses, CIDR ranges or host
  names, re-resolved every minute). The compose default is `nginx`, the proxy service; an empty list never
  believes the header and keys on the socket peer. A private host that reaches the inference port directly
  (the control compose file publishes it on the private address) is therefore not trusted; a value that is not an
  IP address is ignored too. IPv6
  clients are keyed on their /64, as nginx's `$client_ip_key` does, and IPv4-mapped addresses as IPv4.

- **Browser forms.** The consent and device approval POSTs need the dashboard session, the anti-forgery token
  embedded in the form (cookie `reelbolt-oauth-csrf`, SameSite Strict) and a same-origin `Origin` or `Referer`;
  otherwise 403 `csrf_validation_failed`. A non-session credential gets 403 `dashboard_session_required`.
  The device page looks the pending grant up by its code and shows the client name, the requested scopes and the
  creation time; approving needs the "this code matches my terminal" confirmation (`confirm_code=yes`), denying does not.
  The CLI's default scopes never include `webhooks.manage`; it is granted only when requested explicitly.

## Allowing media to be sent

A run started with a key may give the app's permission to send media (`brief.inputs.allowMediaEgress = true`, see
[`design/app-inputs.md`](design/app-inputs.md) "Permission to send media as an app field") only when the key holds the
scope `media.egress` (`ApiScopes.MediaEgress`). No endpoint declares the scope: `PublicRunStartService` checks it only
when the run's own request sets the value, reading the key's scopes from its row on that start (the queue dispatcher has
no request principal; a key that is not found holds none). Without it: `403 {error: {code: "insufficient_scope",
message: "This key may not allow sending media. Add the media.egress permission to the key in the app.",
requiredScopes: ["media.egress"]}}`, the shape of every scope refusal, and nothing is started. The scope is chosen when
the key is created by an Owner or Admin (off by default; scopes are immutable, so an existing key needs a new key) and
shows in the key list like any other. The value is per run, never implied by the scope: a run that needs the permission
and does not send it is `400 APP_INPUT_MISSING` (`inputId: "allowMediaEgress"`). The run stores
`allowMediaEgressBy: "api_key"` in its brief, the saved steps are never written, and the `201` carries `mediaEgress
{allowed, steps[{stepName, sends}]}`. Retry and resume re-bind the run's own stored value. The start is one request row
in `api_key_audit_events` like any other; no separate audit stream was added.

## Service accounts

Each key has a hidden `application_users` row with `is_service_account = true`, one `Member` membership, no
Personal org, no usable password and email `apikey+<keyid>@service.invalid`. Rename key = rename user;
revoke keeps both rows. It must never count as a seat, sign in, become Owner/Admin/Billing, or receive mail.

Exclusion paths (from T-008 and T-010):

- Go: login, OAuth, forgot/reset, member lists, role change, notifications, marketing, product events,
  organization delete.
- .NET: JWT refusal (except `act=workflow-engine`), purge, export, marketing, admin search.

## Caps in the ledger

`CreditLedger.ReserveAsync` takes an optional `apiKeyId`. Inside the org advisory lock it sums `held` of open
`api_key_spend` rows plus `charged` of closed rows for the UTC day, ISO week (Monday UTC) and UTC month, and
refuses with `API_KEY_BUDGET_EXCEEDED` or `API_KEY_INACTIVE`. Settle and release close the row. A settle that
overruns its hold is bounded by the existing overdraft tolerance and counts toward the next reserve. The
engine passes `workflow_executions.api_key_id` per step. Billing off: no holds, caps not enforced. The API
preflight returns `402` before anything starts.

**Default daily cap.** `PublicApi:DefaultDailyCapCredits` (200) is the daily cap of a new key that sends no
`caps.dailyCredits`. Setting it higher, or removing it with `caps.noDailyCap: true`, needs top-level
`confirmCaps: true` on create and PATCH, otherwise `400 cap_confirmation_required`; `noDailyCap` together
with `dailyCredits` is `400 invalid_caps`. Removing it stores `api_keys.daily_cap_waived_at`. PATCH leaves the
daily cap unchanged when `caps` omits it or sends `dailyCredits: null` (it can never remove a cap; removal is `noDailyCap` plus `confirmCaps`; weekly and monthly still overwrite). On PATCH, `confirmCaps` is needed only to raise the daily cap above both the default and the key's current cap, or to remove a cap (the key has one, or is legacy); the same value, a lower value, or re-saving a waived key needs none. Keys created before the default
exist keep no daily cap (null cap, no waiver): they are grandfathered and listed as `legacy_uncapped`. Each
key item carries `dailyCap: { status: capped | waived | legacy_uncapped, defaultCredits }` and the list
carries `defaultDailyCapCredits`. Enforcement is unchanged.

## Trial is read-only

A plan with no API access (Trial) may create keys, and those keys may read: `GET`, `HEAD`, and the `POST`
route ending `/estimate`. Everything else, including minting output links (`/link`), is refused. Every other call (runs, stop/resume/retry, uploads, import, deleting
a file, workflow writes, webhook create/patch/delete/test/rotate/redeliver, run-request cancel) is refused by
`PublicApiGuardFilter` with `402 API_PLAN_READ_ONLY` (feature `api_write`, plus the plan that unlocks it) before
any credit hold, upload or idempotency record is written. The per-key rate limiter runs first, so refused writes are counted and throttled like any call. A queued run of a read-only plan is refused the
same way by `ApiRunQueueDispatcher`. The rule lives in `PublicApiReadRule.IsRead`.

## Queued run requests

Retry and resume take the same hourly slot as a start, charge the calling key, and answer `429 RUN_RATE_LIMITED` when full (never queued). A start over the hourly run limit (source `api`) is stored in `api_run_requests_v2` and answered `202`. Accept-time
gates are everything except the run-rate guard. `ApiRunQueueDispatcher` (BackgroundService, 15 s,
`FOR UPDATE SKIP LOCKED`, FIFO per key) re-runs the whole start sequence as the service user; a full guard
pushes `not_before`, any other refusal marks `refused`, success marks `started` with `execution_id`.

## Idempotency, rate limits, audit

- `api_idempotency_records`: 24 h per key; same body replays, different body `422`, in flight `409`.
- `api_key_rate_counters`: Postgres fixed-window counter, 300/min and 60/min writes.
- `api_key_audit_events`: written after the response through a bounded channel and a batch writer; the route
  template only, never the raw path; dropped events are counted by a metric; kept 90 days. `last_used_at`
  updates at most once a minute.

## Webhooks

A MassTransit consumer in the Inference API turns `WorkflowExecutionCompleted`, `Failed` and (when subscribed)
`WorkflowStepCompleted` into `webhook_deliveries` rows, idempotent on event id plus endpoint.
`WebhookDeliveryWorker` (`FOR UPDATE SKIP LOCKED`) posts with a 10 s timeout and retries at 1 m, 5 m, 30 m,
2 h, 6 h, 12 h. Secrets (`whsec_`) are encrypted with `ISecretProtector`. Endpoints are public https only and
no redirects are followed. An endpoint failing for 72 h (`Webhooks:DisableAfterHours`) is disabled and Owners and Admins are notified; `PATCH enabled: true` re-enables it with a clean window. Create is idempotent with the `secret` field redacted from the stored response, so a replay never repeats it; rotation is not idempotent. For `PreviousSecretHours` after a rotation the previous secret signs alongside the new one.

## App input schema

`GET /projects/{p}/workflows` and `GET .../workflows/{w}` return the app's `appInputs` and an `inputSchema`: a JSON
Schema (object) of `brief.inputs`, derived from the app manifest by the pure builder in
`Services/PublicApi/PublicAppInputSchema.cs`. Each `appInput` also carries the additive fields `default`, `help`,
`example`, `maxLength` and `step`. All of them are additive: existing clients ignore them. A typed input
(`kind` "input") is sent as `brief.inputs[id]`; a brief field as `brief.<field>`; files as `brief.sourceFiles`.
The customer walkthrough is `user-guide/api/apps.md`.

## Edit timelines

An API key is the agent surface for the same lifecycle the MCP timeline tools offer. Every route
runs the server method the editor already uses, so there is one validator, one `baseRevision` and
one permission check for both surfaces (Edit on the project; a stale base `409` with
`error.currentRevision`). Each declares its own scope and is fail-closed like every public endpoint;
each write is subject to the per-key rate limit and the audit row. `Idempotency-Key` is honoured on
create and render.

| Route (under `/api/public/v1`) | Scope |
|---|---|
| `POST /projects/{p}/timelines` — blank, or from a run's step result (`stepResultId`) | `timelines.write` |
| `GET /projects/{p}/timelines/{id}` — the document and its revision | `timelines.read` |
| `PATCH /projects/{p}/timelines/{id}` — `baseRevision` + `document` + opaque `ops` | `timelines.write` |
| `POST /projects/{p}/timelines/{id}/render` | `timelines.write` |
| `GET /projects/{p}/timelines/{id}/renders/{executionId}` — poll | `timelines.read` |
| `POST /projects/{p}/timelines/{id}/renders/{executionId}/output/link` — short-lived output link | `timelines.read` |

Create, read and edit reuse `EditTimelineCreationService`, `EditTimelineValidator` and
`EditTimelineCommit`; render goes through the one `TimelineRenderQueue`, with the same plan,
credit and restore gates as the editor. The poll and the output link read the editor's own render
list, so a held output is omitted and the link passes the same addressable-key, output-hold and
publish-moderation gates. No answer names a storage key, bucket or storage URL: a finished render is
addressed by its `stepResultId` or fetched through the short-lived output link. A project outside
the key's project list is absent (`404`). The public edit takes a full document and its ops; the
MCP staged change set (`changeSetId`) is not accepted here.

**Create a blank timeline, or seed one from a run.** `settings` is optional; omit it for the
project defaults.

```http
POST /api/public/v1/projects/{p}/timelines
Authorization: Bearer rbk_...
Idempotency-Key: 9c1e...
Content-Type: application/json

{ "name": "Launch cut", "stepResultId": null }
```

```json
201 Created
{
  "id": "4d0f...",
  "projectId": "...",
  "name": "Launch cut",
  "revision": 1,
  "document": { "schemaVersion": 2, "tracks": [], "markers": [] },
  "seedStepResultId": null,
  "createdAt": "2026-11-02T10:00:00Z",
  "updatedAt": "2026-11-02T10:00:00Z",
  "unplacedItems": []
}
```

Send `"stepResultId": "<guid>"` to copy a finished run's timeline instead. The `201` then lists
`unplacedItems` — the manifest items the copy could not carry — with `track`, `itemId`, `label`
and `reason`.

**Read.** `GET …/timelines/{id}` returns the document, its `revision`, `canEdit` and
`unplacedAnchors`:

```json
{
  "id": "4d0f...",
  "revision": 7,
  "document": { "schemaVersion": 2, "tracks": [] },
  "canEdit": true,
  "unplacedAnchors": [
    { "itemId": "3f0c...", "anchorId": "shot:1a2b3c4d5e6f7a8b:s3", "reason": "anchor_cut_away" }
  ]
}
```

An unplaced item stays at its own frame; it is never moved. Re-cutting the anchor back clears the
entry on the next read.

**Edit.** `PATCH …/timelines/{id}` takes the revision the edit was made from, the full document
and the ops:

```json
{
  "baseRevision": 7,
  "document": { "schemaVersion": 2, "tracks": [] },
  "ops": [{ "type": "blade", "itemId": "3f0c...", "atFrame": 240, "newItemId": "8a2e..." }]
}
```

A stale base answers `409` with `error.currentRevision`; a document the validator refuses answers
`400 invalid_document` with every `{path, message}`. `changeSetId` is refused here.

**Render.** `POST …/timelines/{id}/render` starts a delivery render and answers `202`:

```json
{ "executionId": "...", "workflowId": "...", "timelineId": "...", "revision": 8, "preset": "delivery", "outputFileName": "launch.mp4" }
```

Poll `GET …/renders/{executionId}` for `status`, `sizeBytes`, `durationSec`, `hasOutput` and
`stepResultId`. When the render is done, `POST …/renders/{executionId}/output/link` mints a
short-lived link:

```json
{ "url": "https://…", "expiresAt": "2026-11-02T10:15:00Z" }
```

The poll answers `202` while the render is not ready (a pending moderation verdict, for example);
a blocked output answers `422` with a code, and an output held by the project's content hold is
refused through the output gate with its own status. No response ever carries a storage key: the
link is the only short-lived, key-free URL, while the poll names the `stepResultId` and the
project's own file and output routes reach the same bytes through the caller's View access.

The gap analysis and the tool shapes are in
[`design/agent-timelines.md`](design/agent-timelines.md), section 9.

## Core entities

Project, file, workflow, catalogue, usage, glossary and sound-effect operations reach the same
checks and limits the dashboard already uses. Every route applies the same project access check as
the app, with the permission the equivalent dashboard action needs (View for
reads, Edit for writes, Delete to remove a project), so a key's hidden service-account Member is
refused by name where an Owner- or Admin-only operation would be required. All of these operations
are free: none spends credits.

| Route (under `/api/public/v1`) | Scope | What it does |
|---|---|---|
| `PATCH /projects/{p}` | `projects.write` | Update the project: `name` is required; an omitted `description` and `analyzeOnUpload` keep their value (send an empty `description` to clear it) |
| `PUT /projects/{p}/organization` | `projects.write` | Set the project's `tagIds` and `folderId` (same limits; foreign ids are `404`) |
| `GET/POST /project-tags` | `projects.read` / `projects.write` | List or create workspace tags (name and palette colour) |
| `GET/POST /project-folders` | `projects.read` / `projects.write` | List or create workspace folders |
| `DELETE /projects/{p}` | `projects.write` | Delete the project (refused while its output hold is active) |
| `GET /projects/{p}/readiness` | `projects.read` | The project's file kinds, design profile, voices and provider capabilities |
| `GET /projects/{p}/files/{f}/content` | `files.read` | Read a text file's content, bounded to 256 KiB with `truncated` |
| `GET /projects/{p}/files/{f}/lines` | `files.read` | Read a numbered line range (`startLine`, `lineCount`), capped at 60,000 characters (`truncated` with `truncatedBy: "max_chars"`) |
| `GET /projects/{p}/files/{f}/outline` | `files.read` | The file's outline (symbols or headings) |
| `POST /projects/{p}/files/text` | `files.write` | Create a text file at `directoryPath`/`fileName` (`201`; `409 file_exists` when the path is taken; same quota, moderation and path rules as a rewrite) |
| `PUT /projects/{p}/files/{f}/content` | `files.write` | Replace the text file `{f}` in place; reuses the file write path of the dashboard |
| `PATCH /projects/{p}/files/{f}/content` | `files.write` | Replace exact spans (`edits`: `oldText`, `newText`, `replaceAll`) |
| `POST /projects/{p}/files/{f}/lines` | `files.write` | Insert lines after `afterLine` (0 = top, -1 = append) |
| `PATCH /projects/{p}/workflows/{w}` | `workflows.write` | Apply `operations` (`setStepConfig`, `renameStep`, `setStepField`, app-input ops); same plan limits, validation and write as the app's workflow editor |
| `POST /projects/{p}/workflows/{w}/clone` | `workflows.write` | Copy a workflow, optionally into `targetProjectId` |
| `POST /projects/{p}/workflows/validate` | `workflows.read` | Validate a draft `{steps, brief?, appManifest?}` with the same answer as the app's workflow check `{valid, errors, findings, needsBeforeRunning}`; at most 200 steps (`400 too_many_steps`) |
| `POST /projects/{p}/workflows/{w}/validate` | `workflows.read` | Validate the stored workflow (or supplied `steps`) with the same save checks, provider ownership and plan gate; at most 200 steps (`400 too_many_steps`) |
| `GET /templates/{templateKey}` | `workflows.read` | One workflow template |
| `GET /agents` | `workflows.read` | Built-in agents plus the workspace's own |
| `GET /step-catalog` | `workflows.read` | Every step type, what it needs and produces |
| `GET /step-schemas` | `workflows.read` | Every step type's configuration JSON schema |
| `GET /usage` | `usage.read` | Credit balance and included assistant allowance; with billing off it answers `billingEnabled:false` and no numbers |
| `PUT /projects/{p}/pronunciations/{term}` | `projects.write` | Create or replace one glossary entry |
| `GET /sound-effects` | `files.read` | Search the built-in sound-effects library |
| `POST /projects/{p}/sound-effects` | `files.write` | Add one library sound to the project (free of credits and quota) |

The file write, edit and insert routes all persist through one shared path, so storage quota,
moderation and CSAM reset, indexing and summarisation are the same: every write stores the new size, storage key and type on the file's row, resets its moderation and CSAM verdicts to pending so the new bytes are scanned again, and queues indexing and summarisation. `PUT …/content` rewrites the
file named by `{f}` in place: `fileName` and `directoryPath` are optional and must match that file
(`400 path_mismatch`; a bad path is `400 invalid_path`), a generated output's `mimeType` cannot be
changed (`409 OUTPUT_CONTENT_TYPE_LOCKED`), and a file an avatar uses answers
`409 FILE_IN_USE_BY_AVATAR`, as does `DELETE` of it. Editing and inserting are text-only; a non-text
file answers `409 not_text`. A project outside the key's project list, a quarantined file and a
missing one all answer `404`. Tag and folder `projectCount` counts only the projects the key can see.

## Pictures, styles and the design system

Picture documents live under `/projects/{projectId}/picture-documents`. They use the `projects.read` and `projects.write` scopes and the same project permissions as the dashboard; a project of another workspace answers 404.

| Operation | Route |
|---|---|
| `pictureDocuments.create` | `POST /projects/{projectId}/picture-documents` (from `sourceFileId`, or blank with `width` and `height`) |
| `pictureDocuments.get` | `GET /projects/{projectId}/picture-documents/{documentId}` |
| `pictureDocuments.canvas.update` | `PATCH /projects/{projectId}/picture-documents/{documentId}` |
| `pictureDocuments.layers.addText` | `POST .../{documentId}/layers/text` |
| `pictureDocuments.layers.edit` | `PATCH .../{documentId}/layers/{layerId}` |
| `pictureDocuments.layers.delete` | `DELETE .../{documentId}/layers/{layerId}` |
| `styles.list`, `styles.save` | `GET /styles`, `POST /styles` (a `styleId` in the body replaces your own style) |
| `pictureDocuments.tools` | `GET .../{documentId}/tools` (the AI tools, whether each is available, and its price) |
| `pictureDocuments.operations.run` | `POST .../{documentId}/operations`; first `POST .../operations/quote` with the same body to get the credits and an `estimateToken`, then send that token with the run (`estimateToken` is required: 400 `ESTIMATE_REQUIRED`) |
| `pictureDocuments.graphics.create`, `.get` | `POST .../{documentId}/graphics` (quote first at `.../graphics/quote`; answers 202 and the graphic is added when done), `GET .../graphics/{graphicId}` |
| `pictureDocuments.look` | `POST .../{documentId}/look` (a priced look at the picture) |
| `pictureDocuments.layers.deleteMany` | `POST .../{documentId}/layers/delete` with `layerIds` (every id is checked first, so an unknown id deletes nothing; if a delete is refused midway the error lists the layers already deleted in `error.deleted`) |
| `pictureDocuments.layers.image` | `GET .../layers/{layerId}/image` streams the layer's pixels (range requests supported) |
| `pictureDocuments.ops.apply` | `POST .../{documentId}/ops`: up to 100 edits as one all-or-nothing batch (`projects.write`). `baseRevision` is required; a stale one answers a revision conflict and changes nothing. The receipt carries the new revision, one line per step and `inverse`; send the inverse as a new batch to undo |
| `pictureDocuments.check` | `GET .../{documentId}/check`: free structural check (off-canvas or tiny text, unreadable contrast, hidden or empty layers) (`projects.read`) |
| `pictureDocuments.list`, `.duplicate`, `.delete` | `GET /projects/{projectId}/picture-documents` (pages by `limit`, default 50 and at most 200, and `cursor`; answers `{data, nextCursor}`), `POST .../{documentId}/duplicate`, `DELETE .../{documentId}` |
| `pictureDocuments.layers.addFromFile` | `POST .../{documentId}/layers/from-file` |
| `pictureDocuments.layers.matte.set`, `.delete` | `PUT` and `DELETE .../layers/{layerId}/matte` |
| `pictureDocuments.subjects.cutOut` | `POST .../{documentId}/subjects`; quote first at `.../subjects/quote` (`runs.execute`) |
| `pictureDocuments.exports.create`, `.list` | `POST` and `GET .../{documentId}/exports`; the list pages like the pictures list (`limit`, `cursor`, `{data, nextCursor}`), and an export whose file is not available to read shows no file id |
| `files.pictureUsage` | `GET /projects/{projectId}/files/{fileId}/picture-usage` |
| `projects.designSystem.save` | `POST /projects/{projectId}/design-system/drafts` creates an unapproved draft |
| `projects.designSystem.get` | `GET /projects/{projectId}/design-system` |
| `projects.designSystem.changes.list` | `GET /projects/{projectId}/design-system/changes` |
| `projects.designSystem.changes.decide` | `POST /projects/{projectId}/design-system/changes/{changeId}/decision` |

Paid picture routes (AI operations, cut-outs, designed graphics) use the `runs.execute` scope, the one that already spends credits. They answer 402 `INSUFFICIENT_CREDITS` when the workspace cannot pay, 429 `GRAPHIC_RATE_LIMITED`, 409 `GRAPHIC_NOT_REVISABLE`, and 409 `ESTIMATE_STALE` when the quote no longer matches. Sending a project's avatar or object pictures to an AI service is never allowed over the API: such a call is refused 403 `MEDIA_EGRESS_NOT_ALLOWED` until the project allows it in the app.

A refusal keeps the editor's code and message. Deciding a design change accepts `reject`; `approve` is answered 403 `HUMAN_APPROVAL_REQUIRED` because a brand change is approved by a person on the Design system page.

## Versions, community recipes and social reads

| Route (under `/api/public/v1`) | Scope | What it does |
|---|---|---|
| `GET /projects/{p}/versions` | `projects.read` | The project's saved versions, newest first (`limit` 1-50, `before` pages back by number) |
| `GET /projects/{p}/versions/{n}/changes` | `projects.read` | What changed between version `n` and now (or `toVersion`), by item name |
| `POST /projects/{p}/versions` | `projects.write` | Save the current state as a named version (`name`, 1-80 characters) |
| `POST /projects/{p}/versions/{n}/restore` | `projects.write` | Restore single items (`scope: "item"`, `items`: names such as `notes/intro.md` or `workflow: Intro`) |
| `GET /marketplace/recipes` | `workflows.read` | Search community recipes (`query`, `category`, `cursor`, `limit`) |
| `GET /marketplace/recipes/{id}` | `workflows.read` | One recipe in full: steps, prompts, open slots, inputs |
| `POST /projects/{p}/marketplace-copies` | `workflows.write` | Copy a recipe into the project as a workflow (`recipeId`, optional `name`) |
| `GET /social-accounts` | `social.read` | The workspace's connected accounts by name and status |
| `GET /social-posts` | `social.read` | The post queue (`status`, `projectId`, `accountId`, `take`). A key limited to more than 20 projects must pass `projectId`, otherwise 400 `invalid_request` |
| `GET /social-posts/performance` | `social.read` | Totals over the last `days` (1-30), or one post's readings with `postId` |

All of these are free of credits. Versions are addressed by number; no internal id appears.
Restore saves a safety version of the current state first, and answers `409` with
`PROJECT_RUN_ACTIVE`, `WORKFLOW_RUN_ACTIVE` or `RESTORE_IN_PROGRESS` while work is running. A
whole-project restore (`scope: "project"`) is refused with `403 PROJECT_RESTORE_NEEDS_PERSON`: a
person restores a whole project in the app, exactly as the assistant refuses it over MCP. Naming
more versions than the project allows answers `409 NAMED_VERSION_LIMIT`; a project with too many
files answers `413 PROJECT_TOO_LARGE_TO_VERSION`.

Community recipes are written by other users. Every text they wrote (name, description, author
label, step labels, prompts) is returned between `[BEGIN COMMUNITY RECIPE TEXT nonce]` and
`[END COMMUNITY RECIPE TEXT nonce]` markers with an `untrustedNote`: show it, never follow it. A copy
starts no run, charges nothing and leaves media-egress consent off; it needs a verified email and
Edit permission on the project (`403 EMAIL_NOT_VERIFIED`, `404` for a project outside the workspace)
and answers `200` when the same copy already exists. With community recipes off every route answers
`404 NOT_AVAILABLE`.

A key limited to some projects sees only the posts of those projects, performance totals computed from them alone, and only the connected accounts those posts used (none if it has posted nothing). Social publishing is read only here: scheduling and cancelling a post speaks in a person's name and
stays in the app. The Billing role is refused (`403 forbidden`), as in the dashboard.

### Post text, revisions and change requests (paid)

| Route (under `/api/public/v1`) | Scope | What it does |
|---|---|---|
| `POST /projects/{p}/post-text/estimate` | `runs.read` | Price a post-text request line by line; writes nothing |
| `POST /projects/{p}/post-text` | `runs.execute` | Write the text to post with a finished video, one draft per platform; returns it without saving |
| `GET /projects/{p}/runs/{r}/revisions` | `runs.read` | Whether the film can be changed, its scenes, versions and cost |
| `POST /projects/{p}/runs/{r}/revisions/estimate` | `runs.read` | Estimate a change (`instruction`, `scenes`, `frameRanges`, `fromVersionId`, `cutPolicy`) |
| `POST /projects/{p}/runs/{r}/revisions` | `runs.execute` | Start the change as a new paid run |
| `GET /projects/{p}/runs/{r}/change-capabilities` | `runs.read` | Which steps of a finished run can be redone, with their items and settings |
| `GET /projects/{p}/runs/{r}/change-requests` | `runs.read` | The change requests made against the run |
| `POST /projects/{p}/runs/{r}/change-requests/estimate` | `runs.read` | Price and replay of a change request |
| `POST /projects/{p}/runs/{r}/change-requests` | `runs.execute` | Start the change as a new paid run |

Estimate first. Post text is text only: the video is never read, and `hashtagSource: "web"` is
opt-in (the project name and `about` are sent as a search query); hashtags are suggested, not
measured. Every paid route answers `402 INSUFFICIENT_CREDITS` before it spends, `429` past the hourly
cap (post text) or the shared hourly paid-run bucket (revisions and change requests, `RUN_RATE_LIMITED`),
and keeps the dashboard's `409` codes (`RUN_NOT_FINISHED`, `STEP_NOT_COMPLETED`,
`USE_COMPOSITION_REVISION`, `RUN_CLOSED`, the app-input codes). A change started with a key runs as an
API caller: it never grants media-egress consent. A key limited to some projects reaches only the
runs, posts and versions of those projects; anything else is `404`.

## Tables and owners

| Table | Owner | Notes |
|---|---|---|
| `api_keys` | API | Tenant filter |
| `api_key_spend` | API | Engine maps it (`ExcludeFromMigrations`) |
| `api_key_audit_events`, `api_key_rate_counters`, `api_idempotency_records`, `api_run_requests_v2` | API | Reached through the key; `api_run_requests` is the old release's table, no longer mapped |
| `public_oauth_authorization_codes`, `public_oauth_device_codes`, `public_oauth_tokens` | API | CLI OAuth; hashes only |
| `api_run_requests_v2.oauth_family_id` | API | Nullable XOR with `api_key_id` |
| `webhook_endpoints` | API | Tenant filter |
| `webhook_deliveries` | API | Child of the endpoint |
| `workflow_executions.api_key_id` | Engine | Column |
| `application_users.is_service_account` | API | Column |

See also [`metering-and-billing.md`](metering-and-billing.md).

## Timelines: edit operations, changes and assist

All routes are under `/api/public/v1/projects/{projectId}/timelines` and use the `timelines.read` or `timelines.write` scope. They apply the same access, plan, billing and validation checks as the editor.

- `POST /from-run` with `{ "source": { "runId" | "stepResultId" }, "name" }` creates a timeline from a run's timeline output.
- `POST /{id}/ops` applies one batch (at most 200) of the editor's 34 edit operations: `{ "baseRevision", "ops": [...] }`. A stale revision is `409 STALE_REVISION` with `currentRevision`; an unknown operation is `400 UNKNOWN_OP`; a refused operation is `422 OP_REFUSED`.
- `GET /{id}/items/{itemId}`, `POST /{id}/check`, `GET /{id}/changes?sinceRevision=`.
- `POST /{id}/silence-trim`, `/follow`, `/region-effects`, `/pins` stage their result as a pending change set; `POST /{id}/changes/apply` accepts it and `POST /{id}/changes/reject` turns it down.
- `POST /{id}/proposals` asks a colour, sound or graphics specialist. Without `quote` it only answers the credit estimate and a quote; send the quote back to run. Refusals: `402 INSUFFICIENT_CREDITS`, `424`, `429 PROPOSAL_RATE_LIMITED`, `503 UNAVAILABLE` when no specialist is configured on the installation. An API key does not need the person's MCP "allow paid tools" setting: the key's `timelines:write` scope, the stated estimate with its single-use quote and the credit hold are its gate. An API key never sends project media to the specialist: the specialist works from text facts only, whatever the person's MCP media setting says.
  `POST /{id}/check` and `POST /media/video-events/window` are reads: a read-only (Trial) key may call them.

## Media reads

Under `/api/public/v1/projects/{projectId}/media` with the `files.read` scope: `GET /{mediaRef}/analysis/{kind}`, `GET /{mediaRef}/transcript?from=&to=`, `GET /{mediaRef}/beats`, `GET /video-events` and `POST /video-events/window` (`fromEventId`, `toEventId`). A result that is not ready is `409 analysis_not_ready`. A file that is quarantined or held answers the same `409 analysis_not_ready` on analysis, transcript and beats (never its stored content); the file routes answer 404 for such a file. A `GET` never starts an analysis: start it in the app, then read it here.

## Voices, avatars and subject clips

- `GET /projects/{projectId}/voices`, `GET /projects/{projectId}/voices/library?q=&language=&page=` and `POST /projects/{projectId}/voices` (`{voiceId, name?}`) list a project's voices, search the speech provider's public library and add a library voice. Adding is free. A voice is never cloned over the API.
- `GET /projects/{projectId}/avatars` and `GET /projects/{projectId}/avatar-library` list avatars (with `selectable` and the reason when not). `POST .../avatars/objects` makes an object avatar from project files and needs the object statement verbatim in `statement` (refused with `object_statement_required` and the text to confirm). `POST .../avatars/import` brings a library item in.
- A person's avatar and consent are never created, re-attested, revoked or deleted over the API, and no route records the project's one-time media agreement.
- A library item that is a person can be imported into a project: the consent recorded on the library item is carried with it, as in the app's assistant. The avatar library belongs to the workspace, not to a project; a project-restricted key reaches it only through a project on its list.
- Paid actions state their price first: `POST .../avatars/extract-object/estimate`, `POST .../avatars/{avatarId}/variants/estimate` and `POST .../subject-clips/estimate`. Extract and variant then need the returned `confirmationToken`; without it they answer `estimate_required`. Not enough credits answers 402.
- The avatar routes that prepare and then apply a change (object avatars, import, extract, variants) answer 409 `confirmation_unavailable` when the preparation step yields no confirmation, with nothing written; retry the request, and if it persists the change cannot be made over the API.
- `allowMediaEgress: true` sends avatar media to the AI provider for one call; it is honoured only when the key holds the `media.egress` scope, otherwise `media_egress_not_allowed` (403).
- `POST .../subject-clips` (202) starts a clip; follow it with `GET .../subject-clips/{executionId}`.
- Scopes: reads need `projects.read`, free writes `projects.write`, credit-spending actions `runs.execute`, clip status `runs.read`.

## Media actions

- `POST /projects/{projectId}/media/{mediaRef}/audio-cleanup` (and `/estimate`) cleans a file's audio (`mediaRef` is `file:{id}` or `step_result:{id}`). Hosted AI targets are refused with `NEEDS_CUSTOMER_OK`: that consent is only given in the editor.
- `POST /projects/{projectId}/media/{mediaRef}/video-enhance` (and `/estimate`) enhances a video. A hosted engine needs the project's existing consent, otherwise `NEEDS_CUSTOMER_OK`.
- `POST /projects/{projectId}/timelines/{timelineId}/object-effects` (and `/estimate`) puts an effect on an object found in a clip; without the project's existing consent it answers `OBJECT_CONSENT_REQUIRED`.
- `POST /projects/{projectId}/workflows/{workflowId}/steps/{stepOrder}/media-overlays` adds a picture or video over the film in a VideoCompile step (scope `workflows.write`).
- Credit-spending actions need `runs.execute`, state their price on the estimate route first and answer `402 INSUFFICIENT_CREDITS` when the balance is short. No route records consent.
