# ReelBolt CLI 0.6.0 — a client of the public API

**Status:** design for 0.6.0. **Date:** 2026-12-05. **Owner:** Platform.
**Scope:** this document designs the `reelbolt` command-line client and the plugin change that
uses it. It ships no code. Where a number cannot be measured without building, it is labelled as
an estimate and the assumption is stated.
**How to read it:** §1, §2.2, §2.6, §3.1 and §4.3 are the decisions and the numbers (about ten
minutes). §5 is the distribution detail, §6–§8 the plugin and drift work, §9 the risk register.

## 1. The decision

`reelbolt` is a client of **`/api/public/v1`**, not a tunnel through MCP.

The public API is the durable contract we already publish: API keys, scopes, `Idempotency-Key`,
per-key rate limits, webhooks, plain HTTPS with HTTP/2 by default. A CLI for people and agents
wants that, not the assistant's session-shaped tool surface. So:

- **Transport: the public API only.** The CLI never calls `POST /api/v1/assistant/tool-call`; the
  public API is being expanded to parity under a test-enforced mapping (§2.2/§2.7). HTTP/2 by
  default; nothing needs streaming, long-polling or SSE. HTTP/3 is a footnote, not a driver.
- **Sign-in: OAuth 2.1, the GitHub CLI pattern.** Foreground: authorization code with PKCE and a
  loopback redirect. Headless, SSH and containers: the device authorization grant (RFC 8628).
  Unattended: an **API key** (`rbk_…`). The token is kept in the OS keyring, else a `0600` file
  (§3.1).
- **Surface:** every public capability today, plus the public routes this release adds for the core
  session (§2.2). Where a capability has no public route, the CLI says so; the plugin uses MCP.
- **What MCP remains for:** chat clients that cannot run a binary (Claude Desktop, ChatGPT
  connectors), the in-app assistant, and the plugin's fallback for the not-yet-public capabilities.
  The MCP server is unchanged; the CLI is not its client.

Three layers, the first a completeness guarantee:

1. **A generic path over the public OpenAPI** — `reelbolt api list | describe | call`. The live
   OpenAPI at `GET /api/public/v1/openapi.json` is the catalogue; every public operation is reachable
   on day one, and a route added later needs no CLI change.
2. **Discovery** — `search`, `schema`, `docs` — so an agent can ask *what exists* and *what this
   takes* without loading a catalogue (§2.6).
3. **A small generated set of verbs** for the work people actually do; every verb maps to one
   public operation and the table is generated from the OpenAPI and CI-checked.

What it is **not**: a second implementation, a second authority model (same services, scopes and
refusals), or a new permission model. Every public route calls the same service the editor and the
assistant call.

## 2. The surface

### 2.1 What the public API covers today

From the committed OpenAPI (`docs/public-api/openapi-v1.json`, 2026-12-05):

| Area | Routes under `/api/public/v1` |
|---|---|
| Identity | `GET /me` |
| Projects | `GET`/`POST /projects`, `GET /projects/{p}` |
| Files | `GET /projects/{p}/files`, `POST …/files/import`, `POST …/files/uploads`, `POST …/files/uploads/{id}/complete`, `GET`/`DELETE …/files/{id}`, `GET …/files/{id}/download-link` |
| Timelines | `POST /projects/{p}/timelines`, `GET`/`PATCH …/timelines/{id}`, `POST …/timelines/{id}/render`, `GET …/renders/{executionId}`, `POST …/renders/{executionId}/output/link` |
| Workflows | `GET`/`POST /projects/{p}/workflows`, `GET`/`DELETE …/workflows/{id}`, `POST …/workflows/{id}/estimate`, `POST …/workflows/{id}/runs` |
| Runs | `GET …/runs`, `GET …/runs/{id}`, `GET …/runs/{id}/outputs`, `POST …/runs/{id}/resume`, `POST …/runs/{id}/retry`, `POST …/runs/{id}/stop` |
| Run requests | `GET …/run-requests`, `GET …/run-requests/{id}`, `POST …/run-requests/{id}/cancel` |
| Outputs | `POST /projects/{p}/outputs/{stepResultId}/link` |
| Templates | `GET /templates` |
| Webhooks | `GET`/`POST /webhooks`, `GET`/`PATCH`/`DELETE /webhooks/{id}`, deliveries, redeliver, rotate, test |

Authentication is the `JwtOrApiKey` policy scheme: `Authorization: Bearer rbk_…` is an API key,
anything else is a JWT. The policy scheme already routes a JWT to `JwtBearer`, but the public guard
today refuses a principal without an `ApiKeyId` (`401 api_key_required`), so the scoped-JWT branch
is a §2.2 addition, not an existing capability. The scope guard is shared with MCP OAuth tokens and
is fail-closed: a public endpoint declares the scope it needs, and a scoped principal that does not
hold it is refused. The scopes are a closed set: `projects.read`/`.write`, `files.read`/`.write`,
`workflows.read`/`.write`, `runs.read`/`runs.execute`, `outputs.read`, `timelines.read`/`.write`,
`webhooks.manage`, `media.egress`; `docs.read` is appended for the search route. The committed
OpenAPI lists only the `ApiKey` scheme; 0.6.0 adds the OAuth2 bearer to it so the schema, `doctor`
and the generated docs reflect what is accepted. Writes are rate-limited (60/min per key;
300/min overall) and `Idempotency-Key` is honoured for 24 hours.

### 2.2 What 0.6.0 adds to the public API

**The full mapping is not this document's to guess.** A separate parity effort is producing a
test-enforced mapping of every assistant tool to a public entity operation or a named exclusion; it
will be published as `docs/design/public-api-parity.md`. Until that document lands, the coverage in
§2.7 is provisional: it lists what this design verified in today's OpenAPI and what the core session
needs, not a promise about the rest.

Five additions, each reusing an existing service:

| Addition | Why | Reuses |
|---|---|---|
| Scoped-JWT branch in the public guard | Today `PublicApiGuardFilter` refuses any principal without an `ApiKeyId` (`401 api_key_required`), so the OAuth login would be refused. Accept an API key with the declared scope **or** a JWT whose `scope` claim holds the declared public scope; an unscoped session JWT stays `401`, and `assistant.*`/`runs.watch` tokens are refused on public routes. The JWT path needs its own rate, audit and budget identity because it has no `ApiKeyId`. | `PublicApiGuardFilter`, `McpScopeGuard`, the public scope check |
| `POST /projects/{p}/timelines/{id}/ops` | The existing `PATCH` needs a **full replacement `document`**; a 9-track document is tens of kilobytes, so the model would write it to apply 20 ops. The new route takes `{baseRevision, ops}` and runs the same applier as `ApplyTimelineOps`. | `EditTimelineCommit` and the shared op applier |
| `PUT /projects/{p}/workflows/{id}` | `POST /workflows` creates only from a `templateKey`; saving arbitrary steps has no public route. | The internal save and `StepConfigSaveValidator` |
| `GET /search?q=` (scope `docs.read`) | One public entry point for the docs and the generated tool/operation index. | `PlatformDocsIndexingService` / Qdrant |
| Device authorization grant on `POST /oauth/device_authorization` and `POST /oauth/token` | A sign-in that works over SSH and in a container, with no loopback listener. The authorization-code/PKCE flow already exists. | The OAuth server, consent screen and refresh tokens |

The grant issues a ReelBolt JWT with a **public-scope profile**: the OAuth service gains a public
scope list (including `docs.read`) and does not add `assistant.tools`; the two scope families stay
disjoint unless the user consents to both. The resource-server side is the scoped-JWT branch above.
Project update and delete are not in 0.6.0 (§8.2), not silently implied.

### 2.3 The commands

```bash
reelbolt auth login                     # authorization code + PKCE, loopback redirect
reelbolt auth login --no-browser        # print the URL instead of opening a browser
reelbolt auth login --device            # device grant: prints a URL and a code
reelbolt auth login --api-key           # paste an rbk_ key (or set REELBOLT_API_KEY)
reelbolt auth status | logout
reelbolt api list                       # every public operation, one line each
reelbolt api describe <operation>       # one operation's method, path, params, body
reelbolt api call <operation> --file args.json
reelbolt search "<task>"                # tools plus docs, short ranked hits
reelbolt schema <operation>             # the live request schema, exactly one
reelbolt docs "<topic>"                 # the platform docs index, short answers
reelbolt doctor [--json]
```

| Verb | Public operation |
|---|---|
| `project ls` / `get` / `create` | `GET /projects`, `GET /projects/{p}`, `POST /projects` |
| `file ls` / `get` / `upload` / `import` / `delete` / `download` | the file routes in §2.1 |
| `timeline get` / `ops` / `render` / `render-get` | `GET …/timelines/{id}`, the new ops route, render and poll |
| `workflow get` / `save` / `run` / `estimate` | `GET`, the new `PUT`, `POST …/runs`, `POST …/estimate` |
| `run status` / `watch` / `resume` / `retry` / `stop` | the run routes; `watch` is a local poll loop over `GET /runs/{id}` |
| `output link` | `POST …/outputs/{stepResultId}/link` |
| `template ls` | `GET /templates` |
| `webhook ls` / `create` / `delete` / `test` | the webhook routes |

The verb table is generated from the OpenAPI into `internal/verbs_gen.go`; CI regenerates it and
fails on any difference. A verb whose operation is missing from the live spec is a compatibility
failure, not a silent fallback.

### 2.4 Files and uploads

`reelbolt file upload <path> --project <id>` performs the public API's standard sequence in one
command: `POST …/files/uploads` (begin), `PUT` the bytes to the presigned URL, then
`POST …/uploads/{id}/complete`. The API sees the normal two calls, the same limits and the same
quota check.

This is **CLI behaviour over public API routes**, not a divergent tool. It is documented as such:
the CLI hides a two-call protocol; it does not invent a direct-upload contract. If the API later
adds a single-request upload, the verb maps to it without changing the command.

The same rule covers `@path` on any `api call` body and a local `--file`: the CLI reads the file and
sends the JSON the public route already accepts. The read is confined to an explicit payload root
with symlink and credential-path refusal (Appendix B); a file is a payload, not a permission.

### 2.5 Output and exit codes

- **stdout** is the response body and nothing else. JSON when the API answers JSON; text when the
  operation returns text. `--json` wraps it as `{"ok": true, "operation": ..., "result": ...}`.
- **stderr** is for people: diagnostics, the API's error code, and `--verbose` detail.
- `--quiet` prints only the ids a caller needs; `--dry-run` prints the request (secrets redacted)
  and sends nothing.
- The API's error shape is passed through: `{"error": {"code": "...", "message": "...", ...}}`.
  A stale timeline revision is the public `409` with `error.currentRevision`; the CLI does not
  rewrite it into a different vocabulary.

| Exit | Meaning |
|---|---|
| `0` | success; the body is on stdout |
| `1` | unexpected local failure |
| `2` | usage or configuration |
| `3` | sign-in missing, expired, or a scope the token does not hold |
| `4` | the API refused by name (plan, credits, stale revision, idempotency conflict, not found) |
| `5` | network, proxy or timeout before an answer |

An aborted destructive command never exits `0`: unlike a CLI that treats "Aborted." as success, a
refusal carries a non-zero exit and a named code, because an agent must be able to branch on it.

### 2.6 Discovery: asking what exists

An agent that does not know the surface should not have to load it.

```bash
reelbolt search "apply an effect to a clip"   # short ranked hits: operation, one line, next command
reelbolt schema ApplyRegionEffect             # the live request schema, exactly one
reelbolt docs "region effects"                # the docs index, short answers
```

`search` prints at most five tool/operation hits and three doc hits; no hits is exit `0` with an
empty list. A hit is one line: the name, a one-line summary, and the exact next command
(`reelbolt schema <operation>`). It never prints a schema or a full description. `--json` returns
`{tools: [{name, summary, next}], docs: [{title, summary, next}]}`.

`search` reads **one index**: the docs index, extended with a generated tool/operation page built
from the public OpenAPI and the assistant tool catalog. The index **finds**; it never defines. The
assistant portion is filtered by the caller: an admin-gated tool is never returned to a caller whose
admin tools are off, and a `docs.read` token sees only public operations and public docs.
`schema <operation>` fetches the authoritative request schema live from
`GET /api/public/v1/openapi.json` and prints the method, path, parameters and body for that one
operation. A compiled schema is never the contract. The OpenAPI may be cached in memory for the
session, keyed by deployment origin and the credential's tenant and invalidated by `info.version`
(or its digest); it is never written to a shared file. From the CLI's network the query goes only to
the deployment's `GET /search`; the deployment's own index may use an embedding provider (the
assistant's docs search already does), which is the deployment's data handling, not a CLI egress.
The docs search is free, not a credit-charged operation. If the search route or the OpenAPI is
unreachable, the command exits non-zero (§2.5) and says why; there is no embedded catalogue fallback.

`docs <topic>` calls the same `GET /search` route in its docs facet and prints the short answer or
snippets — the same index the assistant uses, not a second documentation store. For a capability
that is assistant-only, the index says so, and the CLI says `not in the CLI yet` rather than
pretending.

**What we take from `cf`, and what we do not.** The pattern is Cloudflare's: `cf cli search` finds a
command, `cf schema` shows exactly what it takes, `cf <command> --help` is short by design, results
are JSON on stdout with errors on stderr, and `--dry-run` previews a request. We take all of it:
every command has `--json` (`search`, `schema` and `docs` default to it when stdout is not a TTY);
`--help` lists one command's flags and one example; `--dry-run` sends nothing; `auth login` prints a
URL when it cannot open a browser.

Two deliberate differences. **`cf cli search` is local and needs no credentials; `reelbolt search`
cannot be.** Cloudflare's command set is the same for every account and is generated into the
binary; the ReelBolt surface is tenant-specific (a key's project list and scopes narrow it), so
`search` and `schema` are online. **An aborted destructive command does not exit 0.** A
non-interactive `cf` command that needs `--force` prints `Aborted.` and exits `0`; ReelBolt keeps a
non-zero exit and a named code.

The rule that binds the rest of the note applies here: `search` and `schema` read the API's own
contract, never a copy compiled into the binary. A test changes a stub OpenAPI document and asserts
that the search and schema output change with it.

### 2.7 The gap list (provisional)

The public API covers the core work; the editor's newer surfaces do not yet have public routes. The
CLI does not tunnel them through the assistant. The plugin uses MCP for them.

**This table is provisional until the parity contract lands.** It is what this design verified in
today's OpenAPI plus the routes §2.2 adds for the core session. The authoritative, test-enforced
mapping — every assistant tool to a public entity operation or a named exclusion — is being produced
as `docs/design/public-api-parity.md`. This table is the subset the CLI needs on day one, not a guess
at the rest.

| Capability | Public route today | 0.6.0 |
|---|---|---|
| Projects, files, timelines (read/edit/render), workflows (read/create-from-template/run), runs, outputs, templates, webhooks | yes | **in the CLI** |
| Timeline op batch (20 ops) | no (the public PATCH needs the full document) | **public route added** (§2.2) |
| Workflow save (arbitrary steps) | no (create is template-only) | **public route added** (§2.2) |
| Docs and tool search | no | **public route added** (§2.2) |
| Project update and delete | no | **not in the CLI yet**: no public route; add it when a public `PATCH`/`DELETE` exists |
| Picture editor (documents, layers, mattes, cut-outs, exports, batch operations and the structural check) | no | **public routes added and in the CLI**: `reelbolt picture-documents <verb>` (aliases `picture`, `pictures`), generated from the spec |
| Design system and brand library, avatars (people, objects, clips), voices and cloning, sound library, marketplace, social publishing, change requests, composition revisions, project history | no | **not in the CLI yet**: these are editor-only or consent-gated surfaces with no public contract; the plugin uses the MCP tools. Each needs its own public route and scope before it belongs here |

The reason for each "not yet" is a missing durable contract, not an unwillingness to write a route:
a picture-layer operation is a large JSON document with an approval-shaped editor flow; an avatar
needs the in-app consent and retention rules; a voice clone needs a consent statement. Those are
not things to bolt onto a CLI before their public route exists.

### 2.8 What MCP remains for

MCP is not deprecated. It remains:

- the surface for **chat clients that cannot shell out** (Claude Desktop, ChatGPT connectors, the
  in-app assistant);
- the **plugin's fallback** for the gap list in §2.7;
- the place where the editor's chat approvals, Propose/Apply cards and staged change sets live.

The CLI is the surface for a terminal, a script and an agent that can run a binary.

## 3. Authentication and authority

### 3.1 Sign-in, two flows

**Foreground: authorization code with PKCE and a loopback redirect.** `reelbolt auth login` opens the
system browser at the authorization URL, listens on `127.0.0.1` for the callback, verifies `state`
and the PKCE verifier, and exchanges the code at `POST /oauth/token`. The verifier and state live in
memory only; the authorization URL is one-time and is never logged or written to disk.
`--no-browser` prints the URL instead of opening it, for a shell that cannot launch a browser on
this machine; the user completes it locally or pastes the callback URL, and the device flow is the
clean path when the loopback port is unreachable. The URL carries the client id, redirect, state and
PKCE challenge — no bearer token — and is treated as sensitive because anyone who holds it can
complete the flow.

**Headless: the device authorization grant (RFC 8628).** `reelbolt auth login --device` posts
`/oauth/device_authorization`, prints `verification_uri` and `user_code`, and polls `/oauth/token`
with `grant_type=urn:ietf:params:oauth:grant-type:device_code`. Pending is
`authorization_pending`, too fast `slow_down`, refusal `access_denied`, expiry `expired_token`. No
listener and no SSH tunnel. The grant is single-use and short-lived: device codes are stored hashed,
expire at `expires_in`, and are deleted on approval or expiry; a per-client and per-IP rate limit
applies to authorization and token polls; the user code has enough entropy to resist guessing and is
rate-limited by attempt; and approval happens on the signed-in consent screen, which names the
scopes and is the only place the grant is created. A `slow_down` raises the poll interval; a poll
before the interval is refused.

Both flows request the **public-scope profile** for the capabilities in §2.1: `projects.read`/`.write`,
`files.read`/`.write`, `workflows.read`/`.write`, `runs.read`/`runs.execute`, `outputs.read`,
`timelines.read`/`.write`, `docs.read`. `webhooks.manage` and `media.egress` are opt-in at consent,
exactly as for an API key; `assistant.tools` is not part of this profile. `doctor` prints the granted
scopes.

**Storage.** The token pair goes to the OS keyring first — macOS Keychain, Windows Credential
Manager, Linux Secret Service — keyed by deployment origin and client id, so two deployments never
share an entry. If no keyring is available (a bare container, a headless server, a locked session),
the CLI falls back to `<config>/credentials.json`, a per-origin keyed map (origin → client id →
record) with the watcher's rules: `0700` directory, `0600` file, owner check, no symlink, atomic
replace, and a lock for refresh. Each record is validated against the configured origin on read, so
a second deployment cannot overwrite the first. `REELBOLT_NO_KEYRING=1` forces the file. The first
run prints the server, the method, the granted scopes and **where** the credential was stored —
never the token.

**Replace and revoke.** A login over an existing credential takes the lock, revokes the old refresh
token, and only then replaces the record; a failed revoke is reported and the old record is kept
until the new flow succeeds. `logout` takes the lock, calls the revocation endpoint with the refresh
token, and reports a non-2xx result; the local record is removed either way, and the message says
whether the server grant may remain valid until expiry. A failed revoke is never silent. Refresh
follows the watcher's existing rule for both flows: rotate on use, and a reused refresh token revokes
the grant.

The access token is a normal ReelBolt JWT with a `scope` claim. `JwtOrApiKey` routes a non-`rbk_`
bearer to `JwtBearer`, but the public guard today refuses a principal without an `ApiKeyId`; the
scoped-JWT branch in §2.2 is the addition. With it, a public route accepts a JWT only when its
`scope` claim holds the declared public scope, an unscoped session JWT stays `401 api_key_required`,
and `assistant.*`/`runs.watch` tokens are refused on public routes.

### 3.2 The unattended path

An API key (`rbk_…`) is the unattended credential: `REELBOLT_API_KEY`, or `auth login --api-key`
reading from a prompt or `--token-stdin`. Keys are created by an Owner or Admin in the app, have
immutable scopes, and are capped per key. The CLI never creates a key, never widens one, and never
prints it. A stored device token is the other unattended option for an agent that can complete the
device flow once. The public API refuses an unscoped session JWT (`api_key_required`), so a full
dashboard session is not a credential the CLI accepts.

### 3.3 Authority

The CLI does not add authority:

- every public route calls the same service the editor and the assistant call;
- the scope guard is the same closed set, fail-closed;
- the project restriction in `ProjectAccessService` is the same (a key with a project list gets
  `404` for other projects);
- plan, credit, run-rate, moderation and ownership gates are the route's, not the CLI's;
- every refusal keeps the API's name (`INSUFFICIENT_CREDITS`, `PLAN_NOT_ENTITLED`,
  `scope_not_declared`, a stale revision's `409` with `currentRevision`, and so on).

The public API's per-key rate limits (300/min, 60/min writes) and `Idempotency-Key` are used: every
mutation sends a key derived from the operation and a hash of the body, so a network retry replays
instead of duplicating; `--idempotency-key` overrides it. The API's 409 in-flight and 422
different-body answers are surfaced as their codes.

A scoped JWT has no `ApiKeyId`, so the per-key limit, audit row and `api_key_spend` cap do not
apply to it. The JWT path gets its own identity: a per-token fixed-window limit at the same
300/min and 60/min writes, an audit row keyed by `sub` + client id + a hash of the scope set (never
the token), and the user's plan and credit budget instead of a per-key spend cap. API keys keep the
per-key controls.

The one new local secret is the credential. It is stored as in §3.1, revocable from the app, and
sent only to the deployment that issued it.

## 4. Where the tokens go

### 4.1 The four costs

A session pays for **describing the surface**, **finding the tool**, **carrying the document**, and
**reading the answer**. The public CLI removes the first two from the model's context: the OpenAPI
catalogue is read by the CLI process (or not at all when a verb is known), and a schema is fetched
only for the operation about to be used. The document is written once. The answer is the API's.

MCP today pays all four; with tool search it defers the schemas but still loads names and
instructions and a schema per tool used, and a mutation's document is written twice.

### 4.2 The core session

A 9-track timeline, about 20 editor ops, one workflow save, two reads.

Measured bytes (from the repository, 2026-12-05):

| Input | Bytes | How measured |
|---|---:|---|
| 20 ordinary editor ops | ~2,800 | extrapolated at ~141 B/op from the largest two-op arrays committed in the contract corpus; no committed 20-op array exists |
| 20 large primitives | 18,586 | 20 `primitive` objects sampled from `web/lib/editing/__fixtures__/contract/*.json`, compact JSON (some carry keyframes or plate quads) |
| one workflow save | 5,000–20,000 (estimate) | built-in templates are 11 steps with per-step config JSON; no full-workflow fixture exists |
| the two read answers (timeline and run) | 2,000–4,000 each, so 4,000–8,000 for the two (estimate) | bounded reads by design |

The table uses the ordinary ops. With the 20 large primitives plus a 5–20 kB workflow, one copy is
23.6–38.6 kB (~5.9–9.6k tokens), so the twice-written document column below becomes ~12–19k; the
saving from one copy grows with it.

**The full-document trap.** The existing public `PATCH` takes `baseRevision` + a **full replacement
`document`** + `ops`. A 9-track document is tens of kilobytes. If the CLI used that route for 20
ops, the model would write the whole document — roughly 10–25k tokens — instead of 2.8 KB of ops.
That is why §2.2 adds the ops route, which runs the same server-side applier the assistant uses and
takes only `{baseRevision, ops}`. Without it, the CLI cannot do the timeline half of this session,
and the plugin would have to use MCP for it.

### 4.3 The comparison

Assumptions: the skill body (1–2k) loads on invoke for every CLI row; the core session knows its
verbs and pays no discovery; the discovery session does five calls with `search` + `schema` each;
the mixed row is the **plugin** using the CLI for two calls and the MCP tools for three (the CLI
itself never calls the assistant endpoint); each document is written twice under MCP today and once
under a file payload; six to eight MCP tools load schemas under tool search.

| Path | Surface | Discovery / schema | Document | Answers | Skill/help | Session |
|---|---:|---:|---:|---:|---:|---:|
| Public CLI, core session | 0 | 0 | ~2–6k (once) | ~4–8k | ~1–2k | **~7–16k** |
| Public CLI, five calls with search + schema | 0 | ~1–3k | 0 | ~1–2k | ~1–2k | **~3–7k** |
| File-based MCP (one copy) | ~0.8k | ~2–4k | ~2–6k (once) | ~4–8k | 0 | **~9–19k** |
| Plugin mixed: 2 public + 3 assistant-only (MCP) | ~0.8k | ~2–4k | ~2–6k or more | ~2–4k | ~1–2k | **~8–17k** |
| MCP today, tool search | ~0.8k | ~2–4k | ~4–12k (twice) | ~4–8k | 0 | **~11–25k** |
| MCP today, no tool search | ~43–45k | included | ~4–12k | ~4–8k | 0 | **~51–65k** |

All token figures are estimates; only the byte inputs in §4.2 are measured.

The public CLI's core session is roughly **1.5–1.6x** better than MCP today in Claude Code (7–16k
against 11–25k), about **1.2x** better than the file-based MCP row (9–19k) because the file payload
already removes the second copy, and roughly **4–7x** better where the catalogue is loaded eagerly
(51–65k against 7–16k). It carries no catalogue and no schema when the verb is known.

Discovery is a wash against Claude Code's tool search, and the note says so: five calls with
`search` + `schema` cost ~3–7k including the skill body and the answers, while tool search costs
~3–6k for the same five (names, five schemas, five searches, the answers). The discovery layer is a
~40k win where the catalogue is eager, and it is the same mechanism in every client, with the docs
index in the same command.

The **gap is real**: a plugin session that falls back for three of five calls lands ~8–17k on the
mixed row's smaller answer budget; on the core session's answer budget the same mix is ~10–21k,
against 7–16k all-public — more if an assistant call carries a large picture-layer document. That
is the honest number for an editor-shaped session until the public API covers the picture, design
and avatar surfaces. It is also why §2.2 closes the timeline and workflow gaps now: they are the
core work, not the editor's edge.

At Sonnet 4.6 list prices ($3/M input, $15/M output, read 2026-12-05), the core session's ~2–6k
saved output is ~$0.03–0.09 and ~2–4k input ~$0.01. Output is 4–5x input, so the split matters, and
newer tokenizers produce ~30% more tokens than a 4-bytes-per-token estimate assumes.

### 4.4 How to measure it exactly

Serialise the public OpenAPI and the assistant catalogue in the existing test harness and report
`wc -c` plus a tokenizer count; run `claude plugin details reelbolt` and `/context all`; and record
one core session through the CLI and through MCP, and one mixed plugin session, comparing
`usage.input_tokens` and `usage.output_tokens`. Until then, the table is a bounded estimate with its
assumptions stated.

## 5. Distribution

The rule: **maintain one channel per platform, and point at the rest.**

### 5.1 Windows: winget

A package is YAML in [`microsoft/winget-pkgs`](https://github.com/microsoft/winget-pkgs), under
`manifests/<first letter>/<Publisher>/<Package>/<Version>/`, in the multi-file form (a `version`, an
`installer` and one or more `locale` files) at schema **1.12.0**
([manifest documentation](https://learn.microsoft.com/en-us/windows/package-manager/package/manifest),
page date 2026-09-14). For `reelbolt`: `InstallerType: portable`, `Architecture: x64`,
`InstallerUrl` = the asset on the project's own GitHub release (not a mirror), `InstallerSha256`,
`PortableCommandAlias: reelbolt`, `PackageIdentifier: ReelBolt.reelbolt`, `Publisher: ReelBolt`,
`UpgradeBehavior: install`. The SHA-256 is integrity, not identity.

Submission is one pull request per release (`wingetcreate` automates it). The automatic validation
described by Microsoft checks the schema and folder path, the HTTPS URL and its domain, the hash,
installation in several environments, and scans with multiple antivirus engines
([repository documentation](https://learn.microsoft.com/en-us/windows/package-manager/package/repository),
updated 2026-07-14). No flags means automatic approval; a failed test, a binary or antivirus flag, a
content-policy trigger or a community comment sends it to a human moderator. There is **no
published turnaround SLA**; the only hard clock is a 10-day close when author feedback is needed.
The identifier namespace is first-come and moderated, not a verified-publisher registry, so we claim
`ReelBolt.reelbolt` with the first release and say "submitted" until the PR is merged.

**Signing.** The published documentation has **no rule** that winget requires Authenticode, and
**no rule** binding `Publisher` to the executable's signer; its trust checks are URL/domain,
installation behaviour and malware scanning. That is a statement about the pages read, not a
promise, because review is human. Signing is still what the user feels, because SmartScreen does
not care about winget: unsigned shows *"Windows protected your PC"*; OV or EV still warns on first
download until reputation accumulates; reputation is per file hash, takes weeks and hundreds of
installs, and an unsigned file restarts from zero every release
([SmartScreen](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation),
page date 2026-05-04).

| Signing option | Published price | Notes |
|---|---:|---|
| Azure Artifact Signing (formerly Trusted Signing), Basic | **$9.99/month** | 5,000 signatures; $0.005 each after |
| Azure Artifact Signing, Premium | **$99.99/month** | 100,000 signatures |
| DigiCert OV | **$696/year** | annual subscription |
| DigiCert EV | **$972/year** | EV no longer helps SmartScreen |

Prices read 2026-12-05. Azure needs a paid subscription (free and trial rejected), an accepted
geography, and identity validation of **1–30 business days**; individuals are accepted only in the
US and Canada ([Azure FAQ](https://learn.microsoft.com/en-us/azure/trusted-signing/faq), page date
2026-11-17). Its prices come from the Retail Prices API, because the public page rendered
placeholders.

**Decision for 0.6.0:** ship Windows **unsigned**, with the SHA-256 in the manifest and an honest
note ("Windows may show a SmartScreen warning on first run"). Start Azure identity validation in
parallel; sign and publish signed hashes when it succeeds. If the publisher is not eligible in
time, the fallback is a DigiCert OV certificate. Code signing is **not claimed as solved**.

**Upgrades.** `winget upgrade` is manifest-driven and cannot be told the app updated itself, so a
self-updater and winget would disagree. On Windows, winget owns upgrades: when `reelbolt update`
ships (later), it prints `winget upgrade ReelBolt.reelbolt` instead of replacing the binary. On
Linux and macOS it will check GitHub Releases, verify the checksum, and replace only with `--yes`.

### 5.2 Linux: one channel maintained, the rest pointed at

**Maintained: GitHub Releases.** Each tag carries `linux/amd64`, `linux/arm64` and `windows/amd64`
archives, `SHA256SUMS`, and a cosign keyless signature over the checksum file; GoReleaser builds
them in CI, and GitHub allows 1,000 assets per release and 2 GiB per asset
([about releases](https://docs.github.com/en/repositories/releasing-projects-on-github/about-releases),
[GoReleaser checksums](https://goreleaser.com/customization/checksum/),
[signing](https://goreleaser.com/customization/sign/)). The install script takes a **pinned
version** and **requires cosign**: it verifies the keyless bundle over `SHA256SUMS` and refuses to
install if the bundle is missing or does not match. If `cosign` is not installed, it prints the
digest and the exact verification command and stops — a checksum served beside the archive is not
publisher identity. It prints what it will do and installs to `~/.local/bin`. `curl | sh` is never
the documented first step.

**Pointed at:** `go install github.com/ReelBolt/reelbolt/cli/cmd/reelbolt@v0.6.0` for Go users;
`ghcr.io/reelbolt/cli` for CI only (a container is a poor primary install for a CLI that reads
local files); `.deb`/`.rpm` built with `nfpm` and attached to the release; a Homebrew tap only if
users ask.

**Not maintained: an apt or yum repository.** It is GPG key custody and rotation, per-distribution
metadata, and index regeneration on every release. Hosted options do not remove that work —
Cloudsmith's free tier is 500 MB storage and 1 GB delivery (Pro $149/month), Packagecloud's is 2 GB
and 10 GB (Starter $89/month) ([Cloudsmith](https://cloudsmith.com/pricing),
[Packagecloud](https://packagecloud.io/pricing)). We revisit it if Linux users ask. macOS is not
promised in 0.6.0; unsigned darwin builds are cheap to attach.

### 5.3 What a corporate network sees

- **One host.** HTTPS/443 to the deployment the user configured, plus the same host in a browser for
  sign-in approval. No telemetry, no update check unless `reelbolt update --check` is run. A
  network team allowlists one name.
- **Proxies.** Go's defaults: `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY` (lowercase variants take
  precedence), with `CONNECT` for HTTPS
  ([ProxyFromEnvironment](https://pkg.go.dev/net/http#ProxyFromEnvironment)); plus `--proxy` and
  `--no-proxy`. The CLI uses the default transport, not a hand-built client that silently ignores
  the proxy. HTTP/2 is used when the server offers it; there is no streaming to configure.
- **TLS interception.** `SSL_CERT_FILE` and `SSL_CERT_DIR` are honoured
  ([SystemCertPool](https://pkg.go.dev/crypto/x509#SystemCertPool)); the CLI adds `--ca-cert` and
  `REELBOLT_CA_CERT`, has no `--insecure`, and words an unknown-authority error differently from a
  timeout.
- **PAC.** Go's standard library does not read PAC files. A PAC-only network needs a local
  PAC-resolving proxy or `HTTPS_PROXY` pointing at one; we document that rather than pretend.
- **Headless.** `REELBOLT_API_KEY` or a stored device token; never `argv`, never a log.

### 5.4 Supply chain

Reproducible builds (`-trimpath`, pinned toolchain), a signed checksum file, and a release workflow
that is the only writer of release assets. The Windows manifest pins the same hash. Until
Authenticode exists, checksum plus transparency log is the Windows integrity story — honest, and
weaker than a signature, which is why signing is first in §8.2.

## 6. How the plugin chooses

### 6.1 What the plugin system actually allows

Three facts from the Claude Code plugin documentation (read 2026-12-05):

- There is **no documented conditional MCP server**: a plugin cannot enable or disable a server
  entry at runtime from a file, an environment variable or a `userConfig` boolean. Declaring two
  servers attempts both; a failed one is shown as failed. A zero-tool server connects cleanly and is
  flagged with a `0` count.
- `bin/` is placed on the Bash tool's `PATH`; a skill can grant `Bash(reelbolt *)`, and skill
  descriptions are always in context while bodies load on invocation.
- `SessionStart` hooks run on startup, resume, clear and compact and can add context
  (`additionalContext`, up to 10,000 characters), including different text per outcome.

### 6.2 The mechanism

1. The plugin keeps its **HTTP MCP server as the fallback**; it is always connected. With tool
   search on, its always-on cost is names and instructions (~0.8k tokens), not the catalogue.
2. It adds a skill, `reelbolt-cli`, with `allowed-tools: Bash(reelbolt *)`, a compact capability
   map, and the rule: use the CLI for the public capabilities in §2.1; use the MCP tools for the
   gap in §2.7.
3. A `SessionStart` hook runs `reelbolt-probe` from the plugin's `bin/`, which calls
   `reelbolt doctor --json` with a two-second timeout. The wrapper always exits `0` (a missing
   binary is not a hook error) and emits one line:
   - **compatible:** "The `reelbolt` CLI (version, path) is signed in and compatible. Use it for
     projects, files, timelines, workflows, runs, outputs and webhooks; use the MCP tools for the
     picture editor, design system, avatars, voices, sound, marketplace and social."
   - **absent or incompatible:** "Use the ReelBolt MCP tools; the CLI is not installed or is older
     than this API."
   The line is assembled only from fixed text plus `version` and `path`, each accepted only if it
   matches a safe character set and length; the scopes, `reason`, `server`, `proxy` and any other
   server-supplied value are not interpolated (they stay in `doctor`), and the line is capped at 500
   characters. The hook never prints a token.
4. The check is real: the binary runs; `doctor` reaches the API and its token/output holds the
   scopes the skill needs; the live OpenAPI digest is the one the verbs were generated against;
   every operation a verb names exists.
5. Reporting: the hook line says which path this session uses; `doctor --json` returns
   `{"compatible":true|false,"version":...,"path":...,"server":...,"openapiVersion":...,"scopes":[...],"proxy":...}`;
   the hook, not `doctor`, decides the transport. `claude --debug` records the hook output.
6. No observable behaviour difference: for an overlapping capability, the public route and the
   assistant tool call the same service, so the outcome is the same. The envelopes differ — the
   public API returns `409 {"error":{"code":...,"currentRevision":...}}` where the assistant returns
   a text `STALE_REVISION` — so the skill knows both, and the conformance corpus asserts the same
   status and outcome, not the same wrapper. The plugin never hides a refusal.

### 6.3 When the two disagree in version

The CLI's verbs are generated from a specific public OpenAPI document. `doctor` compares the live
`GET /api/public/v1/openapi.json`'s `info.version` (or a digest) with the one it was generated
against, and checks that every operation the skill names exists.

- **An operation the skill uses is missing:** `doctor` exits `2` with `cli_openapi_outdated` and
  names it; the hook tells the skill to use MCP for that capability and says why.
- **A newer operation the CLI does not know:** harmless; the generic `api call` reaches it.
- **No API answer:** the hook selects MCP; the session still works.

### 6.4 Older Claude Code, or a client without hooks

If the hook does not run, the skill's first instruction is `reelbolt doctor --json`, and the model
decides from its answer. Without a compatible CLI it uses the MCP tools. That degrades to one extra
cheap command, never to a wrong result.

## 7. Keeping one behaviour

Two fronts over one service is how a product grows two behaviours. This design avoids that
structurally, then tests the seam.

### 7.1 One service, two fronts

Every public route and its assistant tool call the **same** service: the timeline PATCH and
`ApplyTimelineOps` share `EditTimelineCommit`; the new public ops route runs the same applier; the
workflow save and `SaveWorkflow` share `StepConfigSaveValidator`; runs, files and outputs are the
same services. The CLI has no tool logic, no business rule and no retry semantics of its own.

### 7.2 The OpenAPI is the CLI's catalogue

The verb table is generated from `docs/public-api/openapi-v1.json` into `internal/verbs_gen.go`;
CI regenerates and diffs it. A new public operation appears in `api list` and `api call`
automatically. A removed or renamed operation breaks the build or the compatibility check, not a
user's session. The tool index that `search` reads is generated from the same OpenAPI plus the
assistant catalog; it is a **finding aid**, never a schema copy.

### 7.3 A conformance corpus both fronts must pass

A small corpus (`cli/testdata/conformance/*.json`) covers the overlapping capabilities:

- a timeline read and a 20-op edit, through the public ops route and the assistant `ApplyTimelineOps`;
- a workflow get and save, through the public routes and `GetWorkflow`/`SaveWorkflow`;
- a run status and an output link;
- a stale revision (the public `409` with `currentRevision`; the assistant `STALE_REVISION`);
- a scope refusal (a token without the declared scope);
- an idempotent repeat (same `Idempotency-Key`, same answer).

The test normalises the envelope and transport-only fields, and asserts the same status, ids,
revision and outcome. It is one CI job of a minute or two; the C# suite remains the source of truth
for the services.

### 7.4 What can still drift, and the tripwire

- **A public route and its assistant tool using different validators.** The conformance corpus
  catches it; the code should share the service, and a review checks that it does.
- **A verb pointing at an operation that was renamed.** The regeneration diff and the compatibility
  check catch it.
- **The tool index describing a capability that is not public.** The index says "not in the CLI
  yet"; a test asserts that every entry marked public resolves to a live OpenAPI operation.

The maintenance cost is one generated file, one generated index page, one CI job and the shared
services. That is the price of not having a second behaviour.

## 8. What 0.6.0 ships

### 8.1 First release (smallest useful)

- **Public API additions:** the scoped-JWT public guard, the timeline ops route, the workflow save
  route, `GET /search` with `docs.read`, and the OAuth device grant (the authorization-code/PKCE
  flow already exists). These ship with the CLI release; without them the core session is not a
  public-API session.
- **Coverage:** the §2.7 table is provisional until `docs/design/public-api-parity.md` lands. The
  first release ships the verified core (projects, files, timelines, workflows, runs, outputs,
  templates, webhooks) and says `not in the CLI yet` for the rest.
- **Binary:** `cli/` Go module; `linux/amd64`, `linux/arm64`, `windows/amd64`.
- **Commands:** `auth login|status|logout` (authorization code + PKCE + loopback with
  `--no-browser`; `--device`; `--api-key`); `api list|describe|call`; `search`, `schema`, `docs`;
  the verbs in §2.3; `doctor`.
- **Files:** `file upload` (begin → PUT → complete), `@path`, `--file`, `--stdin`, `--dry-run`,
  `--json`, `--quiet`; all payload reads confined as in Appendix B.
- **Network:** `HTTPS_PROXY`/`HTTP_PROXY`/`NO_PROXY`, `SSL_CERT_FILE`/`SSL_CERT_DIR`, `--ca-cert`;
  no insecure switch, no telemetry, no update check.
- **Build constraint:** the generic `api` path ships complete on day one — every public operation
  is reachable with no per-operation code. The verb table is generated from the OpenAPI and
  CI-checked; a hand-written verb table, or a verb whose operation is missing, is a build failure.
- **Plugin:** the `reelbolt-cli` skill with the public/gap map, the `SessionStart` hook, the MCP
  server as the fallback, and the compatibility check. No downloader, no auto-install.
- **Distribution:** GitHub Releases with `SHA256SUMS` and a verifying installer; a winget manifest
  submitted to `microsoft/winget-pkgs` (accepted only when the review says so); a Linux tarball and
  `go install` documented.
- **CI:** cross-compile, `go vet`, the conformance corpus, the OpenAPI verb regeneration diff, the
  discovery test (a stub OpenAPI/schema change must change `search` and `schema` output), the
  payload-conflict matrix (absolute, traversal, symlink, credential path, non-regular, oversized),
  and one smoke test per OS.

### 8.2 Later

- **Signing:** Authenticode with a certificate the company can actually obtain; then a signed
  winget submission and no SmartScreen warning.
- **Public API coverage of the editor:** picture documents and layers, design system, avatars,
  voices, sound, media analysis, change requests and revisions, each with its own route and scope;
  then the CLI verbs and the plugin's fallback shrink.
- **Project update and delete** on the public API, then in the CLI.
- **Platforms:** macOS builds; `.deb`/`.rpm` attached to releases; a Homebrew tap; a container image
  for CI.
- **Convenience:** shell completion; `reelbolt update --check`; a `bin/` wrapper that finds the
  binary (still no download).
- **Auth:** service-account keys with narrower scopes; per-scope grant presets in the app.
- **Surface:** more generated verbs; a generated client SDK from the same OpenAPI.
- **Quality:** a recorded-session token benchmark (the measurement in §4.4) as a release gate.

### 8.3 Non-goals for 0.6.0

- A tunnel of the assistant tool-call surface as the CLI's protocol. The CLI is public-API only.
- A second implementation of any operation, or a second authority model.
- A compiled catalogue or schema fallback in the binary; the live OpenAPI and the docs index are
  the only sources.
- An automatic binary download by the plugin.
- A silent fallback. Every switch of path is reported by `doctor` and by the hook.

## 9. Risks and what would falsify this plan

| Risk | Mitigation | What would falsify it |
|---|---|---|
| The OAuth additions are larger than expected | reuse the existing OAuth server, consent and refresh; authorization-code and device-flow tests | either flow needs a second consent surface |
| The public ops route diverges from the assistant applier | both call the same service; conformance corpus | a conformance fixture passes on one front and fails on the other |
| The gap list is larger than the core work | close timeline and workflow first; name each missing capability and why | an editor capability is required by the first real session |
| Winget review or SmartScreen blocks adoption | checksums, a documented warning, signing later | the package is rejected, or SmartScreen blocks a material share of downloads |
| Corporate TLS interception | documented CA bundle, proxy env vars, `doctor` output | a self-hoster cannot reach their own deployment through their proxy |
| The token win is smaller than expected | measured, not assumed (§4); both sessions and both MCP modes | a recorded session shows no saving outside the document |
| The file rule becomes a secret-exfiltration primitive under `Bash(reelbolt *)` | base-root confinement, all-symlink refusal, credential-path denylist, regular-file and size checks, `@` only on document-typed fields; the matrix in §8.1 | a path outside the root, a symlink, or a credential file is accepted |
| The parity contract is late or narrower than expected | ship only the verified core; the plugin uses MCP for the rest; cite the contract in §2.7 | a day-one capability has neither a public route nor an MCP fallback |
| A file is used as a permission | it is only a payload; authority stays server-side; tests pin it | a call succeeds through a file that a route would refuse inline |

## Appendix A — measurement commands

```bash
# 20-op payload size used in §4
python3 - <<'PY'
import json, glob
ops = [json.load(open(f))['primitive']
       for f in sorted(glob.glob('web/lib/editing/__fixtures__/contract/*.json'))
       if 'primitive' in json.load(open(f))][:20]
print(len(json.dumps(ops, separators=(',', ':'))))
PY

# Public API surface
python3 - <<'PY'
import json
d=json.load(open('docs/public-api/openapi-v1.json'))
for p,ops in sorted(d['paths'].items()):
    print(','.join(m.upper() for m in ops if m in ('get','post','put','patch','delete')), p)
PY

# MCP names and the plugin's always-on cost
wc -c mcp/test-fixtures/assistant-tool-names.json
claude plugin details reelbolt      # /context all inside a session

# Exact catalogue bytes: serialise the public OpenAPI and the assistant catalogue
# in the existing test harness and `wc -c` each file.
```

## Appendix B — the file rule and its confinement

```text
--file PATH     the whole request body is the JSON in PATH
@PATH           the value of a document-typed field is the JSON in PATH
@@TEXT          a literal string beginning with @
--stdin         the whole request body is standard input
```

A path is local, read once, and never echoed back. No URL, no glob, no device and no FIFO.

**Confinement.** `@PATH` and `--file` are allowed only inside an explicit **payload root**: the
plugin passes the project directory (the hook's `CLAUDE_PROJECT_DIR`), and a human passes
`--payload-root <dir>` or sets it in the config. The root must be inside the repository that
contains the invocation (the nearest `.git` ancestor); a root outside it is refused. The CLI
resolves the root and the target with realpath and requires the target to be inside the root. It
refuses, by name:

- an absolute path (`PAYLOAD_PATH_ABSOLUTE_REFUSED`);
- any `..` component, or a resolved path outside the root (`PAYLOAD_PATH_OUTSIDE_ROOT`);
- a root outside the repository (`PAYLOAD_ROOT_OUTSIDE_REPO`);
- any symlink, junction or reparse point in any component (`PAYLOAD_SYMLINK_REFUSED`). On Linux and
  macOS the CLI uses an `openat` chain, or `openat2` with `RESOLVE_BENEATH|RESOLVE_NO_SYMLINKS`,
  and verifies the opened descriptor with `fstat` (no check-then-open race). On Windows it opens
  with `FILE_FLAG_OPEN_REPARSE_POINT`, rejects reparse points, and compares the final path to the
  root after case-folding and 8.3-name normalisation;
- the credential directory, the plugin data directory, and the usual credential stores (`.ssh`,
  `.aws`, `.config/gcloud`, `.kube`, `.docker`, `.netrc`, `.npmrc`) by canonical path
  (`PAYLOAD_CREDENTIAL_PATH_REFUSED`);
- a non-regular file, a device, a FIFO or a socket (`PAYLOAD_NOT_REGULAR_FILE`);
- a file over the route's limit or a hard 8 MiB cap (`PAYLOAD_TOO_LARGE`).

`@PATH` is accepted only for a field whose OpenAPI schema is an object or array; a scalar field must
be written inline, so a secret cannot be stuffed into a `name` or `message` argument. `@` is a
command-line substitution only: a JSON body supplied by `--file` or `--stdin` is sent verbatim and
its strings are never expanded, so the rule does not recurse. An object or array payload can still
carry a repo-local secret; the bound is the repository root, the credential denylist and never
printing contents, and the plugin's payload root is a dedicated `.reelbolt/payloads` directory, so
such a payload has to be written there deliberately.

This is a bound, not a sandbox. `Bash(reelbolt *)` is a file-read grant, so the CLI confines reads
to the project, refuses the credential stores and never prints file contents; a model that can read
another file with its own tools can still do so, and a hard boundary needs a container or a
different user. The design is explicit about which guarantee it gives.
