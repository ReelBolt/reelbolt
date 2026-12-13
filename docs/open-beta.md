# Free open beta: operator runbook

The free open beta is one switch plus two provider switches. All default to the current behavior, so a
deployment that sets nothing is unchanged.

## The flags

| Variable | Default | Config key | Read by |
|---|---|---|---|
| `OPEN_BETA_ENABLED` | `false` | `OpenBeta:Enabled` | Inference API, workflow engine, web (public community pages, read per request) |
| `PLATFORM_PROVIDERS_FOR_CUSTOMERS` | `true` | `Providers:PlatformServesCustomers` | Inference API, workflow engine |
| `PLATFORM_PROVIDER_ORG_ALLOWLIST` | empty | `Providers:PlatformOrgAllowlist` | Inference API, workflow engine |
| `NEXT_PUBLIC_OPEN_BETA` | `false` | build argument of `site` | marketing site (build time) |

- `OPEN_BETA_ENABLED=true`: every organization gets the free `open-beta` plan, payment routes answer a bare
  404, and no Paddle or Stripe key is needed (`host.sh check-env` skips them). Usage is still recorded.
  Never combine it with `BILLING_ENABLED=true`: `host.sh check-env` and the services refuse it.
  The `open-beta` plan must be seeded in the catalog first; without it the services refuse to resolve entitlements.
  The customer-visible estimate is always the catalog list price times units, never the recorded provider cost (`CostUsd`, admin only).
- `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false`: takes effect only with the provider-visibility change that follows in
  this release series; until that build is deployed the flag changes nothing. Organizations can only use providers they connected themselves.
  Moderation, the CSAM check and docs search keep running on the platform.
- `PLATFORM_PROVIDER_ORG_ALLOWLIST`: takes effect only with the same provider-visibility change. Comma-separated organization ids that still use platform providers
  while the previous flag is `false`. Use it for the operator organization.
- `NEXT_PUBLIC_OPEN_BETA` is inlined at build time. It is passed as a build argument in
  `docker-compose.yml` and `.github/workflows/deploy.yml` (repository variable `NEXT_PUBLIC_OPEN_BETA`).
  Rebuild `site` after changing it.

The Inference API and the engine must hold the same values on both hosts. Recreate the services through the
normal release path; a plain restart does not re-read `.env`.

## Abuse and cost controls

These keep a free service from being drained. Quotas apply only while `OPEN_BETA_ENABLED=true`; the signup
and suspension controls work in every mode.

| Variable | Default | Recommended for the beta | What it does |
|---|---|---|---|
| `OPEN_BETA_COMPUTE_SECONDS_PER_DAY` | `7200` | `7200` | Seconds of render, encode and media analysis one organization may use per UTC day. Past it a run start answers `429 COMPUTE_QUOTA_EXCEEDED` and a step is refused with the same code. `0` turns it off. |
| `OPEN_BETA_UPLOAD_BYTES_PER_DAY` | `5368709120` | `5368709120` | Bytes one organization may upload per UTC day (generated outputs do not count). Past it an upload answers `413 UPLOAD_DAILY_LIMIT_EXCEEDED`. `0` turns it off. |
| `GUARDRAIL_SCREENER_MAX_CALLS_PER_ORG_PER_DAY` | `0` | set once usage is known | Model calls the safety screeners may make per organization per UTC day (engine). Past it the model check is skipped, the call is allowed and `SCREENER_CAP_REACHED` is logged; hard rules still run first. `0` turns it off. |
| `SIGNUP_INVITE_ONLY` | `false` | `true` the first week | Signup needs an invite code. Without a valid one `POST /api/v1/auth/signup` answers `403 invite_required` and writes nothing. A team invite link still works. Provider sign-in opens existing accounts only. |
| `ABUSE_MX_CHECK` | `false` | `true` | The signup email domain must have a mail server. |
| `TURNSTILE_SECRET`, `TURNSTILE_SITE_KEY` | empty | both set once signup is open | Cloudflare Turnstile on signup and resend. |
| `ABUSE_BLOCK_DISPOSABLE` | `true` | `true` | Disposable email domains are refused. |

The screener cap fails open on purpose. The model check on tool calls and input spans is a defence-in-depth layer: sandbox containment and the hard-rule denylist are the real bounds, and failing closed would hard-break beta workspaces. Over the cap, tool calls and spans are not model-screened until the next UTC day, while hard rules still run first and still block. Operators who cannot accept that leave the cap unset or set it high.

Per-IP signup caps (3 an hour, 10 a day) and the storage quota of the free plan (10 GB, `413 STORAGE_QUOTA_EXCEEDED`)
are always on. The free plan also holds 2 concurrent runs and 1080p, with no 4K. Nothing is deleted by any of these.

Download rate limits (nginx, per client address, `nginx/open-beta-downloads-*.conf`): output links and guest review links
120 requests a minute (burst 60) as always. With `OPEN_BETA_ENABLED=true` only, nginx also limits the explicit file
download and export routes to 60 a minute (burst 30), answering `429` past it: `/projects/{id}/files/{id}/download`,
`/projects/{id}/outputs/{id}/download`, `/projects/{id}/edit-timelines/{id}/export`, `/projects/{id}/design-system/export`
and `/org/design-libraries/{id}/export`. The zone `project_downloads` and the `limit_req` lines are rendered at container
start by `render-config.sh`; with the flag unset nothing is rendered and those routes use the default `/api/v1/` proxy.
The editor's own traffic (media playback and scrubbing through `/files/{id}/content` and `/media`, filmstrip sheets,
derivative and proxy content, previews, step results, layer images) is deliberately not limited: it makes many small and
Range requests, and a burst of 30 with one a second would break it. Only a deliberate download action can reach 60 a
minute. nginx reads `OPEN_BETA_ENABLED` when the container is created, so after changing it recreate nginx
(`docker compose up -d --force-recreate nginx`); a release recycle or blue-green reload does not re-read the environment.
Tune `rate=` in `nginx/open-beta-downloads-zone.conf` and recreate or reload nginx.

The compute allowance shows in the usage summary (`GET /api/v1/billing/summary`) as `computeToday`
(`usedSeconds`, `limitSeconds`, `resetsAt`).

### Invite codes (platform admin)

- `POST /api/v1/admin/signup-invites` with `{ "label": "...", "maxUses": 1, "expiresInDays": 7 }` returns the code
  once (`XXXX-XXXX-XXXX`); only its SHA-256 is stored. `maxUses` is 1 to 1000.
- `GET /api/v1/admin/signup-invites` lists them with `usedCount`; `DELETE /api/v1/admin/signup-invites/{id}` revokes one.
- Open signup after the first week: set `SIGNUP_INVITE_ONLY=false` and recreate the Go API. Turn Turnstile on first.

### Suspend and unsuspend (platform admin)

- `PUT` or `DELETE /api/v1/admin/suspensions/users/{userId}` and `.../organizations/{organizationId}`.
- A suspended user, or a member of a suspended organization, gets `403 ACCOUNT_SUSPENDED` on every
  authenticated route and cannot sign in. It applies within the 30 second membership cache window. A platform
  admin is never locked out, and nothing is deleted. A run already started keeps going until it ends.

### Where suspension is enforced

Enforced (403 `ACCOUNT_SUSPENDED`, or the path's own refusal): Go session middleware and SSE re-checks; password and
OAuth sign-in and every session issue; the Go MCP OAuth token endpoint (code exchange and refresh rotation); every
Inference API and engine JWT (this covers MCP tokens); API keys (the key's organization and its creator); public
OAuth grants and queued API runs started with a key or an OAuth grant (`ACCOUNT_SUSPENDED`); the engine admission gate (a queued run of a suspended organization or initiator is held, not failed, and starts once restored); scheduled social posts of a suspended organization (held until restored or past their window); output links; webhook deliveries (held and retried every 15
minutes, nothing deleted); unattended assistant wake-ups. Suspending evicts the Inference API membership cache at
once on that replica. Platform admins are exempt everywhere and a platform admin user cannot be suspended, so an
organization suspension never blocks admin routes.

Gaps: other Inference API replicas lapse within 30 seconds; runs already started keep going; edit proposal jobs and
background derivatives and imports already running are not stopped; a token already minted works until it is next
checked.

### Enforcement list

All deferred starts use one helper, `AccountSuspension.IsSuspendedAsync` (a guard test lists them): queued API-key runs,
webhook deliveries (held, retried after 15 minutes), assistant wake-ups (held, not cancelled), execution admission,
social claim and publish, output links, guest review links, device-signed routes (403 `ACCOUNT_SUSPENDED`) and public
OAuth grants (refresh is refused without revoking the family). Media analysis is refused at the compute quota.
Team organizations are capped by `OPEN_BETA_MAX_TEAM_ORGS` (409 `ORG_LIMIT_REACHED`, atomic under an advisory lock).
Signup invites are consumed after validation and refunded if registration fails (a refund, not one transaction).
Invite-only also gates OAuth account creation and team-invite signups.

Also enforced: a suspend or unsuspend asks the Go API to evict its cached session state (`POST /internal/auth/evict`,
best effort, logged on failure); the engine compute quota fails closed with `COMPUTE_QUOTA_UNAVAILABLE` (a platform
failure, refunded) when the usage read fails; on-demand media analysis counts toward the compute quota (checked before
it is queued, recorded as `AnalyzeMediaSeconds` when it finishes). Held work (webhooks, assistant wake-ups, scheduled
social posts) is filtered out in the query, so a suspended tenant never fills a batch window.

Enforced at this head: sessions (including eviction of the Go API's cached session state), API keys, OAuth grants,
runner and device tokens, review and output links, webhooks (the organization and the endpoint's creator), social
posts, assistant wake-ups, execution admission (an unreadable suspension state holds the run with
`suspension_unavailable`), cloud drive sync (the recurring sweep and the run itself; GitHub sync runs are checked
when they start), the compute quota failing closed, and the per-IP download rate zone in nginx.

Known gaps: an already connected runner stays connected until it next authenticates; an edit proposal job already in
flight finishes; the download zone limits requests per IP, not bandwidth; queued API runs of a suspended account are
refused, not held, on the first dispatch; the EvictAll cancellation race in the membership validator; the signup
invite refund is not one transaction; the marketplace must stay off during the open beta.

### Not done yet

- Uploads are capped per organization, not per user: a file row does not record who uploaded it.

## Staged order

1. Deploy the build with every flag at its default. Nothing changes.
2. Run the pre-switch listing below and settle every paid subscription at the payment provider first.
3. Once the provider-visibility change is deployed, set `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false` and `PLATFORM_PROVIDER_ORG_ALLOWLIST=<operator org id>` on both
   hosts. Recreate the Inference API and the engine. Check a customer organization is refused and the operator
   organization still runs.
4. Set `OPEN_BETA_ENABLED=true` and `BILLING_ENABLED=false` on both hosts. Run `host.sh check-env`.
   Recreate the Inference API, the engine and web.
5. Set the repository variable `NEXT_PUBLIC_OPEN_BETA=true`, rebuild and deploy `site`.
6. Smoke test: sign up, connect a key, run a workflow, open the usage page, confirm the payment routes answer 404.

The Paddle webhook allowlist in nginx is left as is.

## Rollback

1. Set `OPEN_BETA_ENABLED=false` (and `NEXT_PUBLIC_OPEN_BETA=false`, rebuild `site`).
2. Set `PLATFORM_PROVIDERS_FOR_CUSTOMERS=true` and clear the allowlist.
3. Recreate the Inference API, the engine and web on both hosts. Plans, subscriptions and usage rows were not
   changed by the switch, so entitlements return to what they were.
4. Re-enable `BILLING_ENABLED` only through `docs/billing.md`.

## Pre-switch listing (read-only, ops only)

Subscriptions that hold a provider and are Active. Run it with a read-only role.

```sql
SELECT s.organization_id,
       p.key AS plan_key,
       s.provider,
       s.provider_subscription_id,
       s.status,
       s.period_end,
       s.cancel_at_period_end
FROM subscriptions s
JOIN plans p ON p.id = s.plan_id
WHERE s.provider IS NOT NULL
  AND s.status = 'Active'
ORDER BY s.period_end;
```

Every row must be settled at the payment provider before step 3.

## What stays on the platform

- Content moderation and the CSAM hash check.
- Docs search embeddings.
- Compute: ffmpeg, renders, imports and storage quotas.

## Named refusals when a customer has no key

With `PLATFORM_PROVIDERS_FOR_CUSTOMERS=false`, a customer organization (not in the allowlist) sees only its own
providers. A missing capability is refused by name, never degraded quietly. All of them are class `UserInput`
(nothing is refunded as a platform fault) and tell the person to "Add your own key under AI providers".

| Code | Where it appears |
|---|---|
| `NO_CHAT_PROVIDER` | every chat path: agent steps, brief splitter, designer, revisions, workflow assistant, assistant chat; REST `no_chat_provider` (post text, timeline proposals) |
| `NO_TRANSCRIPTION_PROVIDER` | VideoAnalyze transcription (also when optional) |
| `NO_VISION_PROVIDER` | VideoAnalyze captions; a file the summarizer could not describe carries it as its not-indexed reason |
| `NO_EMBEDDING_PROVIDER` | vector search and file indexing |
| `SEGMENTATION_NO_PROVIDER` | object tracking targets |
| `NO_IMAGE_PROVIDER` | image generation |

Safety paths keep a platform view: content moderation, its transcription, the platform docs index and rerank,
CSAM scanning, and the guardrail and input screeners. They return a verdict only, never text a customer can read, so
they are no free general-purpose model. Avatar builds and deferred upload transcripts run in the project's
organization scope and refuse by name like any other customer path; an avatar build whose organization cannot be read fails closed with `AVATAR_BUILD_ORGANIZATION_MISSING` and never runs under system scope. Default (`true`) behaves exactly as before.

## Wording

With `OPEN_BETA_ENABLED=true` the product stops telling people a run "uses credits". Wire values (the cost class strings, ids,
filter keys) never change; only what a person reads does, at one place per surface. With the switch off every string is
byte-identical to before.

| Surface | Off | On |
|---|---|---|
| Web cost badge (`costBadgeFor(costClass, openBeta)`, keys `apps.cost.openBeta.*`): the words exist; the badge follows the billing summary `mode` of `openBeta` once the components pass it | Uses credits | Uses your AI keys, "... and a voice", "... and AI shots", "Uses no AI keys" |
| Marketplace recipe cost note (`RecipeCostNote`) | Running this recipe uses credits. | Running this recipe uses your AI keys. |
| Assistant approval cards: cost line (`ApprovalCostLine`) | Cost when run: Uses credits. | Cost when run: Uses your AI keys, estimated and not charged. |
| Assistant approval cards: every figure in credits, and the balance line | About 12 credits; You don't have enough credits | About 12 credit-equivalents (estimated, not charged); the balance line is dropped |
| Assistant `GetStepCatalog` card cost class | Uses credits | Uses your AI keys |
| Assistant and MCP tool descriptions, including the collapsed Propose/Apply pairs and the timeline tools (`OpenBetaToolDescription`) | credit phrases | the same phrases in open-beta words |
| Avatar recipe descriptions (template listings) | Uses credits | Uses your AI keys |
| Assistant system prompt | unchanged | a block appended at run time: nothing is charged, usage is an estimate, connect missing AI keys under AI providers |

Not reworded: the public API `costClass` values, the generated step-card docs, retrieval filter keys, the credit balance tool.

## Readiness and the sample project

- `ProjectReadinessFacts` counts only the organization's own provider rows when the provider switch says the
  organization cannot use platform providers, and then also reports `chat` (agent and room steps),
  `transcription` and `vision` (VideoAnalyze) as missing, each with the action `connect-provider`, before a run.
  With the switch at its default the snapshot and the needs are exactly as before.
- `POST /api/v1/projects/sample-project` (edit access, verified email) creates the organization's sample project
  only while `OPEN_BETA_ENABLED=true` (otherwise 404 `SAMPLE_PROJECT_UNAVAILABLE`). It holds the bundled sample clip
  and a prepared `Sample results.md` with their summaries already marked done, `AnalyzeOnUpload` off, and no
  summarization, indexing or model call queued: zero platform spend. It is idempotent (200 with the same project
  after the first 201) and answers `{ projectId, created }`. The sample is identified by its prepared
  `Sample results.md` file carrying the server-only source kind `sample_project` in the caller's organization (both files carry it, so renaming or deleting one changes nothing), never by
  the project description, which a member can edit; creation is serialised per organization with a
  `pg_advisory_xact_lock`, so concurrent first calls create one project. The plan storage quota is checked before anything is stored
  (413 `STORAGE_QUOTA_EXCEEDED`), and blobs already uploaded are deleted if a later step fails. No schema change.
- Not enforced: the sample project is an ordinary project that its members can edit or delete, because a
  read-only flag needs a schema change. The prepared results are a text file, not a rendered video output.
