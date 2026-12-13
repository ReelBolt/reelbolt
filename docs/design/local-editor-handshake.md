# Local editor handshake and cookie design

How the desktop window learns the engine's address and credentials, and how the editor page
authenticates to the local engine without ever holding the public-API token.

This note **refines section 4 of `docs/design/local-editor-contract.md`** (what the page sends) and
**does not replace `docs/local-engine.md`**: the handshake line, the `engine.json` file, the bearer
token for `/api/public/v1/**` and the identity challenge stay exactly as that document has them.
Source of truth: what the engine does is defined by `docs/local-engine.md` ("Serving the editor"); this note describes the shell's side and the reasons. Where they differ, `docs/local-engine.md` wins and this note is corrected. Section 4 of the contract describes what the page sends and is superseded by this note only where the two differ in the cookie's value or who sets it.

## Parties

- **Engine**: the local process (`serve`) serving the static editor build and the local API on loopback.
- **Shell**: the desktop window (a webview) that starts or attaches to the engine and loads the editor.
- **Editor page**: the static build running in the shell webview. It never sees the public-API token.

## Handshake

1. The shell starts the engine with a loopback listener and `--port 0`, so the system picks a free port.
2. The engine prints one line on standard output and writes the same JSON to
   `<root>/.reelbolt/engine.json`, as `docs/local-engine.md` specifies:
   `{"url":"http://127.0.0.1:PORT","token":"...","pid":1234}`.
3. The file is created with mode 600 (an ACL for the current user only on Windows) inside a mode 700
   `.reelbolt` folder and is removed on a clean shutdown. The token is new on every start and is never
   logged. Whoever can read that file or the engine's stdout pipe can use the public API, so the shell
   reads the stdout line from its own child pipe, and no other reader is granted access.
4. The shell derives the **UI token** from the handshake token, sets the cookie on the webview for the
   engine origin and then loads `url` + `/app/editor/local/?project=<id>&timeline=<id>` (the folder
   `/app/` itself answers a redirect, not a page). The page sends no `Authorization` header.

## UI token

The cookie value is a UI-only token, separate from the public-API token:

```
ui_token = base64url, without padding, of HMAC-SHA256(key = token, message = "ui-cookie")
```

Both strings are UTF-8 bytes. The encoding is the one `reelbolt-engine serve --ui` ships (see the "Serving the editor" section of `docs/local-engine.md`): the 32-byte digest in URL-safe base64 with `-` and `_` and no `=` padding. The shell computes it; the engine computes the same value to check the
cookie. It is never persisted and changes with every engine start because the token does.

**The label must stay outside the identity-challenge nonce domain.** The challenge in
`docs/local-engine.md` makes the engine answer `X-ReelBolt-Engine` with the lowercase hex
HMAC-SHA256 of a caller-supplied nonce keyed with the same token. A nonce is only `A-Za-z0-9_-`, 22 to
128 characters. If the label were a valid nonce, anyone could send it as `X-ReelBolt-Challenge` to the
unauthenticated `openapi.json` route and read the UI token back. `ui-cookie` is 9 characters, below the
22-character minimum, so no accepted nonce can equal it. Any label change must keep it outside that
domain (shorter than 22 characters or containing a character outside `A-Za-z0-9_-`).

Where each token is accepted:

| Surface | Public-API token (bearer header) | UI token (cookie) |
| --- | --- | --- |
| `/api/public/v1/**` | yes | no |
| `/api/v1/**` and `/app/**` | no | yes |

## Cookie

| Attribute | Value | Reason |
| --- | --- | --- |
| Name | `reelbolt_engine_token` | the name the contract and its stub use |
| Value | the UI token | UI-only credential |
| Set by | the shell, on the webview, before the editor loads | the engine never issues it |
| `HttpOnly` | set | page script cannot read it |
| `Secure` | not set (loopback HTTP) | `127.0.0.1` over HTTP |
| `SameSite` | `Strict` | no cross-site sends |
| `Path` | `/` | whole local surface |
| `Domain` | omitted (host-only) | not shared with subdomains |
| `Expires` / `Max-Age` | omitted (session cookie) | no persistence across engine restarts |

`SameSite=Strict` does **not** separate localhost ports: cookies are not scoped by port, and origins on
`127.0.0.1` with different ports are the same site. Another local web server can therefore make the
browser send this cookie. The checks below do not rely on `SameSite`.

## Checks on every request

1. **Bind**: loopback only (`127.0.0.1`). Never `0.0.0.0`, never a LAN address.
2. **Host header**: must be `127.0.0.1:PORT` or `localhost:PORT`. Otherwise `421` with code
   `misdirected_request`. This blocks DNS rebinding.
3. **Authentication**: a valid UI-token cookie on `/api/v1/**` and `/app/**`, compared in constant time;
   the bearer token on `/api/public/v1/**`. Missing or wrong: `401` with code `unauthorized`.
4. **Cross-origin writes**: a cookie-authenticated `POST`, `PUT`, `PATCH` or `DELETE` gets `403` with code
   `forbidden_origin` unless `Origin` is the engine origin (or `Sec-Fetch-Site` is `same-origin`) **and**
   `Content-Type` is `application/json`. A form post or a simple cross-site request cannot meet both,
   which covers CSRF against `PATCH`. Reads are not affected.
5. **Responses** carry a hash-based Content-Security-Policy: `default-src 'self'`; `script-src` with
   `'sha256-...'` hashes of the inline scripts in the build and no `unsafe-inline`;
   `frame-ancestors 'none'`; `object-src 'none'`; `base-uri 'none'`; `form-action 'self'`;
   `connect-src 'self'`.

## One-shot bootstrap

Instead of deriving the UI token and setting the cookie itself, the shell may call the mint with the bearer token and navigate the webview to the redeem URL. `POST /api/public/v1/ui/bootstrap-code` mints a one-shot code and exists only with `--ui` (without it the namespace's standard unserved `404 not_available_locally` answers; it is not listed in `openapi.json`). It is authenticated by the bearer token only, like the rest of `/api/public/v1` (a cookie opens nothing there), and answers `{"code":"<43-char base64url of 32 random bytes>","expiresInSeconds":10}` with `Cache-Control: no-store`. Codes live in memory only as SHA-256 hashes, live 10 seconds (configurable down, never up), are single use, and at most 4 are outstanding (the oldest is dropped; a new code does not invalidate an older unexpired one). `GET /app/bootstrap?code=<code>&next=<path>` (only with `--ui`, otherwise `404`; no cookie needed) redeems it: a navigation whose `Sec-Fetch-Site` is `cross-site` or `same-site` is `403 {code:"forbidden_origin"}` (shell loads send none, absent or `same-origin`); `next` is optional (default `/app/editor/local/`) and must be a relative path starting with `/app/` with no scheme or authority, no `//`, no backslash, no control or non-ASCII character, no `..` segment after decoding and at most 512 characters, else `400 {code:"invalid_request"}` and the code is not consumed; the hash is compared in constant time and consumed atomically, and a second use, an expired, a wrong, a missing, a malformed or an over-128-character code all answer the same `401 {code:"invalid_bootstrap_code", message}` with no cookie and no redirect. On success the engine sets `reelbolt_engine_token=<ui-token>; Path=/; HttpOnly; SameSite=Strict` (no `Domain`, no `Secure` on http loopback) and answers `302` to the validated `next` with `Cache-Control: no-store`, `Referrer-Policy: no-referrer` and the usual CSP and `nosniff`. The code is checked first, so a matching code always redeems, even during a lockout; non-matching attempts are limited to 10 per minute across the engine (the window is exactly one minute, the failure record holds at most 10 entries), then `429 {code:"rate_limited"}` with `Retry-After` (only failed redemptions count, minting is never limited and failed attempts never invalidate a live code). A `Sec-Fetch-Site` that is anything other than exactly one `same-origin` or `none` value (a repeated header, a comma-joined list, another token), or an `Origin` that is not the engine's own, is `403 forbidden_origin`. The mint route's answers (200, 401, 404) carry `Cache-Control: no-store`, `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer`. The code never appears in any log, stderr line, error body, redirect or `engine.json`; the engine does not log request query strings.

## Shell navigation

The shell webview refuses navigation to any origin other than the engine origin. External links open in
the system browser. A cookie-bearing webview that could be steered elsewhere would be a phishing and
token-exfiltration surface. A `401` ends the editor session; the shell reloads with a fresh cookie.

## Second app instance

The shell takes a per-user single-instance lock. A second launch does not start another engine; it asks
the first instance to focus its window and exits. If the first instance is gone, the lock is released and
a new engine (new token, new UI token) is started. A second engine never reuses the first one's port or
token.

## Threats and mitigations

| Threat | Mitigation |
| --- | --- |
| Another local website or process makes the browser send the cookie (ports are not a cookie boundary) | Origin / `Sec-Fetch-Site` check and JSON content type on writes; `SameSite` is defence in depth only |
| CSRF with `PATCH`, `PUT`, `DELETE` | Same checks; anything else gets `403 forbidden_origin` |
| DNS rebinding | Host check with `421 misdirected_request`; loopback-only bind |
| Network access to the engine | Loopback-only binding |
| Page script steals the token (XSS) | `HttpOnly` cookie, hash-based CSP, `object-src 'none'`, `base-uri 'none'`; the cookie holds the UI token only, never the public-API token |
| UI token used against the public API | Separate tokens; each surface rejects the other's token |
| UI token read back through the identity challenge | HMAC label `ui-cookie` is outside the nonce domain (shorter than 22 characters) |
| Other local processes read the handshake | `engine.json` is mode 600 (current-user ACL on Windows) in a mode 700 folder, removed on clean shutdown; the stdout line goes to the parent's pipe only; a same-user process that can read the file is out of scope |
| Stale cookie after restart | Session cookie; the token, and so the UI token, changes on every engine start |
| Clickjacking / embedding | `frame-ancestors 'none'` |
| Webview steered to a hostile origin | Shell refuses navigation outside the engine origin |
| Form-based submissions to the engine | `form-action 'self'`, JSON-only writes |
| Second instance races or leaks | Single-instance lock; no shared token or port |
