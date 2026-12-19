# reelbolt

A command-line client for the ReelBolt public API.

## Commands

```bash
reelbolt version
reelbolt doctor [--json]
reelbolt auth login [--no-browser | --device | --api-key [--token-stdin]] [--scope s ...]
reelbolt auth status
reelbolt auth logout
reelbolt api list
reelbolt api describe <operation>
reelbolt api call <operation> [--param name=value ...] [--query name=value ...]
                  [--body json | --file path | --stdin] [--idempotency-key key]
reelbolt schema <operation>
reelbolt search <query>
reelbolt docs <title>
```

`search`, `docs`, `schema` and `api list/describe` read the published index and the live OpenAPI
description of the server; they need no sign-in and never touch the stored credential.

### Sign-in

- `auth login` opens the browser (loopback authorization code with PKCE on `127.0.0.1`, path
  `/callback`) and always prints the authorize address, so a browser that fails to open still
  leaves the address on screen. `--no-browser` additionally accepts the pasted callback address.
- `auth login --device` prints a verification address and a code, for machines without a browser.
- `auth login --api-key` prompts for a key without echo, or reads one line with `--token-stdin`.
  Keys are never accepted in arguments. `REELBOLT_API_KEY` always wins when set.
- `--scope` replaces the default scope list.
- `auth status` shows the identity, scopes and expiry from `GET /api/public/v1/me`, never a token.
- `auth logout` revokes the grant on the server and removes the local record. If the server cannot
  be reached the local record is still removed and the message says the grant may remain; this is
  also printed on stderr under `--quiet`.

### Credential storage

The refresh token and access token live in the OS keyring, keyed by server origin and client id.
Without a keyring they go to `credentials.json` in the config directory (`0600`, directory `0700`,
owner checked, symbolic links refused, replaced atomically), as a map keyed by server origin, so two
servers never share a record. `REELBOLT_NO_KEYRING=1` forces the file. `REELBOLT_CONFIG_DIR` moves
the config directory. Refresh is single-use and runs under a cross-process lock.

### Calling operations

Path parameters are percent-escaped; empty values, `.`, `..` and anything that decodes to a slash
are refused. Mutations carry an `Idempotency-Key` derived from the request; `--idempotency-key`
overrides it (printable ASCII, at most 255 characters). Only `--body` expands `@path` file fields;
`--file` and `--stdin` bodies are sent verbatim. Local files must stay inside `--payload-root`
(required for file bodies), and credential stores are refused. `--dry-run`
prints the request with secrets redacted and the body as a size and SHA-256 digest only.

`--quiet` prints the `id` or `ids` of the result, one per line. A non-JSON success body is printed
as it came. Without `--json`, extra members of an API error (for example `requiredScopes`) are printed
on stderr. `--verbose` prints method, path and status of each request, never headers or tokens.

## Configuration

| Setting | Flag | Environment |
|---|---|---|
| Server | `--server` | `REELBOLT_URL` (default `https://reelbolt.ai`) |
| API key | `auth login --api-key` | `REELBOLT_API_KEY` (read, never printed) |
| Credential store | none | `REELBOLT_NO_KEYRING=1`, `REELBOLT_CONFIG_DIR` |
| Extra CA bundle | `--ca-cert` | `REELBOLT_CA_CERT` |
| Proxy | `--proxy`, `--no-proxy` | `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY` |

The server must use https; plain http is accepted only for `localhost`, `127.0.0.1` and `[::1]`.
There is no switch to skip certificate checks. `SSL_CERT_FILE` and `SSL_CERT_DIR` are honoured.

Global flags: `--json` (envelope `{"ok","operation","result"}`), `--quiet`, `--dry-run`
(prints the request with secrets redacted, sends nothing), `--verbose`, `--payload-root`.

## Exit codes

| Exit | Meaning |
|---|---|
| 0 | success |
| 1 | unexpected local failure |
| 2 | usage or configuration |
| 3 | sign-in missing, expired, refused, or scope not held (403 only for scope and key codes) |
| 4 | the API refused by name |
| 5 | network, proxy, timeout, or an HTTP 5xx answer (`server_error`) |
| 6 | the selected target cannot serve the request (`NOT_AVAILABLE_LOCALLY`, `ENGINE_NOT_STARTED`, `ENGINE_NOT_FOUND`) |

## Targets

`~/.config/reelbolt/config.toml` (`$XDG_CONFIG_HOME`, `%APPDATA%\reelbolt` on Windows) names where the CLI
talks to. `reelbolt target list|add|use|remove` edits it. The target is chosen by `--target`, then
`REELBOLT_TARGET`, then the file's `default`; with no file and no target the CLI behaves as before.
For a hosted target the server is `--server`, then an explicit target's server, then `REELBOLT_URL`,
then the default target's server, then `https://reelbolt.ai`.

The CLI refuses to read the file (`config_insecure`, exit 2) when it is not owned by you or is writable by group or
others. Fix it with `chmod 600 <path>`, and `chown $USER <path>` if it is not yours. Windows has no such check.

```toml
default = "cloud"

[targets.cloud]
kind = "hosted"
server = "https://reelbolt.ai"

[targets.laptop]
kind = "local"
root = "~/ReelBolt"
```

### Local engine

A `local` target runs the verbs against `reelbolt-engine` on this machine. The CLI reads
`<root>/.reelbolt/engine.json`, starts `reelbolt-engine serve --root <root>` detached when it is not running,
and sends the engine token only to the loopback url in that file. Before any credential is sent it proves the engine's identity with a provisional challenge: the CLI sends
`GET /api/public/v1/openapi.json` without credentials and a fresh header `X-ReelBolt-Challenge` (32 random bytes,
base64url, new on every check), and accepts the engine only if `X-ReelBolt-Engine` equals the lowercase hex
HMAC-SHA256 of the nonce exactly as sent, keyed with the handshake token, compared in constant time
(`ENGINE_IDENTITY_UNCONFIRMED` otherwise, and nothing is sent). A fixed marker, a plain hash of the token and a
replayed answer are all refused. The engine may add `X-ReelBolt-Engine-Version`, which `doctor` shows.
After an autostart the
handshake pid must be the pid of the process that was started. The handshake url must use an IP loopback address.
On a local target `auth login` and `auth logout` refuse (`auth_not_applicable_locally`), and no command reads
`REELBOLT_API_KEY` or the stored sign-in; the engine token is the only credential.
The `.reelbolt` directory must be a real directory owned by you with mode 700, and `engine.json` and
`engine.log` regular files owned by you with no group or other access (`ENGINE_STATE_INSECURE`,
`ENGINE_HANDSHAKE_INSECURE`). On Windows no owner or ACL check exists; only link and loopback checks apply.
The set of served verbs is read from the engine's API description on each call; it is not cached on disk.

## Build

```bash
go build -ldflags "-X github.com/ReelBolt/reelbolt/cli/internal/version.Version=0.6.0" ./cmd/reelbolt
```

## Entity verbs

Every public operation is also a command: `reelbolt <entity> <verb> [flags]`, for example
`reelbolt projects list` or `reelbolt files import --project <id> --file body.json`. The table is
generated from `docs/public-api/openapi-v1.json` into `internal/verbs/verbs_gen.go` with
`go run ./tools/genverbs`; a test fails when the committed file is stale. Path parameters are
required flags (`--project`, `--timeline`; `--project-id` also works), query parameters are typed
flags, and the body comes from `--file`, `--stdin` or `--body`, exactly as in `api call`.

Three commands are written by hand over named operations: `files upload <path> --project <id>`,
`runs watch <run> --project <id>` and `renders watch <execution> --project <id> --timeline <id>`.
`reelbolt doctor` reports `compatible` only when you are signed in, the live API matches the
description the verbs were generated from, and every operation listed in
`internal/verbs/required_operations.txt` exists; a missing one exits 2 with `cli_openapi_outdated`.

Operation names that carry several parts become one hyphenated action (`timelines.ops.apply` is
`reelbolt timelines ops-apply`); a name used by an earlier release stays as an alias.
`timelines ops-apply` refuses a body without `baseRevision`, and a stale revision or a media
analysis that is not ready come back as named refusals (exit 4), never retried or polled.
